using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.CircularMails;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>
/// UC-M-01, UC-N-01: a link in a mail may be opened by a mail scanner, a preview or the wrong person. Opening it only
/// reads; only the click on the page changes something. All persons are invented.
/// </summary>
[Trait("Category", "Integration")]
public class MailLinkTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static async Task<HttpStatusCode> OpenAsync(HttpClient http, string url, string token)
    {
        using var r = await http.PostAsJsonAsync(url, new { token });
        return r.StatusCode;
    }

    [Fact]
    public async Task Opening_a_link_from_a_mail_writes_nothing()
    {
        var log = new SqlWriteLog();
        await using var app = new OnboardingApp(pg);
        await using var f = app.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.ConfigureDbContext<VereinsDb>(o => o.AddInterceptors(log))));
        var http = f.CreateClient();
        var (applicant, guardian, stop) = ("antrag-" + Guid.NewGuid().ToString("N"), "vormund-" + Guid.NewGuid().ToString("N"), "");
        await using (var scope = f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            var club = scope.ServiceProvider.GetRequiredService<IOptions<ClubOptions>>().Value;
            var now = app.Clock.GetUtcNow();
            var adult = ApplicationRules.Validate(ApplicationForms.Adult(), club, ClubTime.Today(app.Clock), now, paper: false).Application;
            adult.ConfirmTokenHash = ApplicationIntake.Hash(applicant);
            // A minor whose own link was used: the guardian's link is open.
            var minor = ApplicationRules.Validate(ApplicationForms.Minor(), club, ClubTime.Today(app.Clock), now, paper: false).Application;
            (minor.ConfirmTokenHash, minor.ConfirmedAt, minor.GuardianTokenHash) = (ApplicationIntake.Hash("used-" + applicant), now, ApplicationIntake.Hash(guardian));
            var member = OnboardingApp.Member(1, "Anna", "Muster", "anna@example.org");
            db.AddRange(adult, minor, member);
            await db.SaveChangesAsync();
            stop = scope.ServiceProvider.GetRequiredService<MailPreferenceLinks>().Create(CircularMailKind.Information, [member.Id]);
        }
        Assert.NotEmpty(log.Take()); // the log sees the records saved above

        foreach (var (url, token) in new[]
        {
            ("/api/applications/confirmation", applicant), ("/api/applications/confirmation", guardian), ("/api/mail-preferences/link", stop),
        })
        {
            for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.OK, await OpenAsync(http, url, token));
            // A wrong or shortened link is refused without a trace as well.
            Assert.Equal(HttpStatusCode.UnprocessableEntity, await OpenAsync(http, url, token[..^3]));
            var writes = log.Take();
            Assert.True(writes.Count == 0, $"{url} writes:\n" + string.Join("\n", writes));
        }

        // The click is what changes something.
        Assert.Equal(HttpStatusCode.OK, await OpenAsync(http, "/api/applications/confirm", applicant));
        Assert.Equal(HttpStatusCode.OK, await OpenAsync(http, "/api/mail-preferences/stop", stop));
        Assert.NotEmpty(log.Take());
    }
}
