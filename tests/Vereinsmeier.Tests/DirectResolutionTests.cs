using System.Net;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Governance;

namespace Vereinsmeier.Tests;

/// <summary>UC-B-02: a resolution without a meeting needs a reason, is marked, and is not for the general assembly.</summary>
[Trait("Category", "Integration")]
public class DirectResolutionTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static Task<HttpResponseMessage> PostAsync(OnboardingApp app, string? reason, string body = "Praesidium", string roles = "praesident") =>
        app.SendAsync(HttpMethod.Post, "/api/resolutions", roles, new { body, title = "Ankauf Kabel", text = "", yes = 3, no = 0, abstain = 0, reason });

    [Fact]
    public async Task It_needs_a_reason_and_is_marked_in_register_and_pdf()
    {
        await using var app = new OnboardingApp(pg);
        // One from before the rule stays without a mark.
        await app.InScopeAsync((_, db) =>
        {
            db.Resolutions.Add(new Resolution { Number = 1, Date = new(2026, 12, 1), Title = "Alt", Outcome = ResolutionOutcome.Adopted });
            return db.SaveChangesAsync();
        });
        Assert.Contains("Begründung", await OnboardingApp.ErrorAsync(await PostAsync(app, null)));
        Assert.Contains("Begründung", await OnboardingApp.ErrorAsync(await PostAsync(app, "  ")));
        Assert.Contains("nur in einer Sitzung", await OnboardingApp.ErrorAsync(await PostAsync(app, "eilig", "GeneralAssembly")));
        Assert.Equal(1, await app.InScopeAsync((_, db) => db.Resolutions.CountAsync()));

        (await PostAsync(app, "Dringender Ersatz")).EnsureSuccessStatusCode();
        var list = (await app.JsonAsync(HttpMethod.Get, "/api/resolutions/search", "praesident")).EnumerateArray()
            .ToDictionary(r => r.GetProperty("title").GetString()!, r => (Id: r.GetProperty("id").GetGuid(), Date: r.GetProperty("date").GetString(), Reason: r.GetProperty("withoutMeetingReason").GetString()));
        Assert.Null(list["Alt"].Reason);
        Assert.Equal(("2026-12-12", "Dringender Ersatz"), (list["Ankauf Kabel"].Date, list["Ankauf Kabel"].Reason));
        foreach (var url in new[] { $"/api/resolutions/{list["Ankauf Kabel"].Id}/pdf", "/api/resolutions/export.pdf" })
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(await (await app.SendAsync(HttpMethod.Get, url, "praesident")).Content.ReadAsByteArrayAsync());
            Assert.Contains("ohneSitzungerfasst", string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)).Replace(" ", ""));
        }
    }

    [Theory]
    [InlineData("kassier")]
    [InlineData("mitglied")]
    public async Task Only_the_Praesidium_may_enter_it(string role)
    {
        await using var app = new OnboardingApp(pg);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(app, "eilig", roles: role)).StatusCode);
    }
}
