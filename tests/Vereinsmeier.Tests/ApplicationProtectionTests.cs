using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class ClientIpTests
{
    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::/64")]
    public void IPv6_clients_count_by_network(string address, string key)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(address);
        Assert.Equal(key, RateLimits.ClientIp(ctx));
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Request.Headers["CF-Connecting-IP"] = address;
        Assert.Equal(key, RateLimits.ClientIp(ctx));
    }
}

/// <summary>Failures, replacement of unconfirmed applications and limits against abuse.</summary>
public partial class ApplicationIntakeTests
{
    /// <summary>Writes a part of the file and then fails, like a full disk or a client that disconnects.</summary>
    private sealed class FailingStore(IFileStore inner, Exception failure) : IFileStore
    {
        public bool Wrote { get; private set; }

        public async Task SaveAsync(string key, Stream content, CancellationToken ct = default)
        {
            await inner.SaveAsync(key, new MemoryStream([1, 2, 3]), ct);
            Wrote = await inner.OpenAsync(key, ct) is { } s;
            throw failure;
        }

        public Task<Stream?> OpenAsync(string key, CancellationToken ct = default) => inner.OpenAsync(key, ct);
        public Task MoveAsync(string fromKey, string toKey, CancellationToken ct = default) => inner.MoveAsync(fromKey, toKey, ct);
        public Task DeleteAsync(string key, CancellationToken ct = default) => inner.DeleteAsync(key, ct);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Failed_proof_leaves_no_mail_no_row_and_no_file(bool disconnected, bool paper)
    {
        var root = Directory.CreateTempSubdirectory("vm-failing").FullName;
        var store = new FailingStore(new LocalFileStore(root), disconnected ? new OperationCanceledException() : new IOException("disk full"));
        await using var app = new App(pg, false, [], s => s.AddSingleton<IFileStore>(store));
        await app.AddPraesidiumAsync();
        var r = paper
            ? await app.AsAsync("praesident", HttpMethod.Post, "/api/membership-applications", ApplicationForms.Student())
            : await app.SubmitAsync(ApplicationForms.Student());

        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        Assert.True(store.Wrote);
        Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        Assert.Equal((0, 0, 0), await app.DbAsync(async db =>
            (await db.MembershipApplications.CountAsync(), await db.OutboxMails.CountAsync(), await db.SentMails.CountAsync())));
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task A_new_submission_replaces_the_unconfirmed_application()
    {
        await using var app = new App(pg);
        // The guardian's address was mistyped and the applicant has already confirmed.
        var wrong = ApplicationForms.Minor() with { FeeCategory = "student", Proof = ApplicationForms.Proof(ApplicationForms.Pdf), GuardianEmail = "verra@example.org" };
        var first = await app.SubmitAsync(wrong);
        var oldToken = await app.TokenAsync("kind@example.org");
        await app.ConfirmAsync(oldToken);
        var oldGuardian = await app.TokenAsync("verra@example.org");
        var (old, oldFile) = (await app.SingleAsync(), Assert.Single(app.ProofFiles()));

        var second = await app.SubmitAsync(wrong with { GuardianEmail = "vera@example.org" });
        Assert.Equal(first.StatusCode, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(first.Headers.ToString(), second.Headers.ToString());

        var a = await app.SingleAsync();
        Assert.NotEqual(old.Id, a.Id);
        Assert.Equal((ApplicationStatus.Unconfirmed, "vera@example.org", null), (a.Status, a.GuardianEmail, a.ConfirmedAt));
        Assert.NotEqual(oldFile, Assert.Single(app.ProofFiles()));
        Assert.Equal(2, await app.DbAsync(db => db.Declarations.CountAsync()));
        Assert.Empty(await app.MailsAsync("verra@example.org"));
        Assert.Single(await app.MailsAsync("kind@example.org"));
        Assert.Equal(0, await app.DbAsync(db => db.SentMails.CountAsync(m => m.RelatedId == old.Id)));
        foreach (var token in new[] { oldToken, oldGuardian }) await AssertErrorAsync(await app.ConfirmAsync(token), "ungültig oder abgelaufen");

        await app.ConfirmAsync(await app.TokenAsync("kind@example.org"));
        Assert.Equal("Applied", (await JsonAsync(await app.ConfirmAsync(await app.TokenAsync("vera@example.org")))).GetProperty("status").GetString());
        Assert.Null(await app.DbAsync(db => AuditChain.FirstBrokenAsync(db)));
    }

    [Fact]
    public async Task A_paper_application_replaces_the_unconfirmed_one()
    {
        await using var app = new App(pg);
        await app.SubmitAsync(ApplicationForms.Adult());
        await JsonAsync(await app.AsAsync("praesident", HttpMethod.Post, "/api/membership-applications", ApplicationForms.Adult()), HttpStatusCode.Created);
        var a = await app.SingleAsync();
        Assert.Equal((ApplicationStatus.Applied, true), (a.Status, a.Paper));
    }

    [Fact]
    public async Task Above_the_mail_limit_the_existing_application_stays()
    {
        await using var app = new App(pg);
        for (var i = 1; i <= 3; i++) await app.SubmitAsync(ApplicationForms.Adult() with { City = "Ort " + "ABC"[i - 1] });
        var token = await app.TokenAsync("mia@example.org");
        var fourth = await app.SubmitAsync(ApplicationForms.Adult() with { City = "Ort D" });
        Assert.Equal("{}", (await JsonAsync(fourth, HttpStatusCode.Created)).GetRawText());
        Assert.Equal("Ort C", (await app.SingleAsync()).City);
        Assert.Equal(token, await app.TokenAsync("mia@example.org"));
        Assert.Single(await app.MailsAsync("mia@example.org"));

        // Other addresses are not affected, and after 24 hours the address can be used again.
        await app.SubmitAsync(ApplicationForms.Adult("andere@example.org"));
        Assert.Single(await app.MailsAsync("andere@example.org"));
        app.Clock.Now = Start.AddHours(24);
        await app.SubmitAsync(ApplicationForms.Adult() with { City = "Ort E" });
        Assert.Equal(1, await app.DbAsync(db => db.MembershipApplications.CountAsync(a => a.City == "Ort E")));
        await JsonAsync(await app.ConfirmAsync(await app.TokenAsync("mia@example.org")));
    }

    [Fact]
    public async Task Mails_to_one_guardian_are_limited_and_the_applicant_is_told()
    {
        await using var app = new App(pg, ("Application:GuardianMailsPerDay", "1"));
        foreach (var email in new[] { "kind@example.org", "zwei@example.org" }) await app.SubmitAsync(ApplicationForms.Minor() with { Email = email });
        await JsonAsync(await app.ConfirmAsync(await app.TokenAsync("kind@example.org")));
        var token = await app.TokenAsync("zwei@example.org");

        var blocked = await JsonAsync(await app.ConfirmAsync(token), HttpStatusCode.TooManyRequests);
        Assert.Contains("erziehungsberechtigten Person", blocked.GetProperty("error").GetString());
        Assert.Contains("noch nicht bestätigt", blocked.GetProperty("error").GetString());
        Assert.Single(await app.MailsAsync("vera@example.org"));
        Assert.Null(await app.DbAsync(db => db.MembershipApplications.Where(a => a.Email == "zwei@example.org").Select(a => a.ConfirmedAt).SingleAsync()));

        // The same link works again later.
        app.Clock.Now = Start.AddHours(24);
        Assert.True((await JsonAsync(await app.ConfirmAsync(token))).GetProperty("waitingForGuardian").GetBoolean());
        Assert.Equal(2, (await app.MailsAsync("vera@example.org")).Count);
    }

    [Fact]
    public async Task Too_many_unconfirmed_applications_close_the_form_for_everyone_alike()
    {
        await using var app = new App(pg, ("Application:MaxUnconfirmed", "2"));
        await app.AddPraesidiumAsync();
        await app.SubmitAsync(ApplicationForms.Adult("eins@example.org"));
        await app.SubmitAsync(ApplicationForms.Adult("zwei@example.org"));
        // New, unconfirmed and member addresses get the same answer.
        foreach (var email in new[] { "drei@example.org", "zwei@example.org", "kassier@example.org" })
            Assert.Contains("ein paar Stunden", (await JsonAsync(await app.SubmitAsync(ApplicationForms.Adult(email)), HttpStatusCode.ServiceUnavailable)).GetProperty("error").GetString());
        Assert.Empty(await app.MailsAsync("kassier@example.org"));
        await JsonAsync(await app.AsAsync("praesident", HttpMethod.Post, "/api/membership-applications", ApplicationForms.Adult("papier@example.org")), HttpStatusCode.Created);

        // A confirmation makes room, and so do expired applications before the job ran.
        await app.ConfirmAsync(await app.TokenAsync("eins@example.org"));
        Assert.Equal(HttpStatusCode.Created, (await app.SubmitAsync(ApplicationForms.Adult("drei@example.org"))).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.SubmitAsync(ApplicationForms.Adult("vier@example.org"))).StatusCode);
        app.Clock.Now = Start.AddDays(7);
        Assert.Equal(HttpStatusCode.Created, (await app.SubmitAsync(ApplicationForms.Adult("vier@example.org"))).StatusCode);
    }

    [Fact]
    public async Task Link_shows_the_entered_data_until_it_is_confirmed()
    {
        await using var app = new App(pg, ("Club:Course:Name", "Testkurs"));
        await app.SubmitAsync(ApplicationForms.Family() with
        {
            BirthDate = new DateOnly(2012, 3, 4), GuardianName = "Vera Vormund", GuardianEmail = "vera@example.org", Course = true,
        });
        async Task<string[]> DetailsAsync(string token) =>
            (await JsonAsync(await app.Http.PostAsJsonAsync("/api/applications/confirmation", new { token }))).GetProperty("details").EnumerateArray()
                .Select(d => $"{d.GetProperty("label").GetString()}: {d.GetProperty("value").GetString()}").ToArray();

        string[] common = ["Name: Mia Probemann", "Adresse: Testgasse 7, 9999 Musterdorf", "Geburtsdatum: 04.03.2012", "Telefon: +43 660 1234567", "Rufzeichen: OE8XYZ",
            "Beitragskategorie: Familie", "Kurs: Testkurs", "Weitere Personen: Tom Probemann, Eva Beispiel"];
        var applicant = await app.TokenAsync("familie@example.org");
        string[] own = [.. common, "Erziehungsberechtigte Person: Vera Vormund, vera@example.org"];
        Assert.Equal(own, await DetailsAsync(applicant));
        await app.ConfirmAsync(applicant);
        Assert.Empty(await DetailsAsync(applicant));
        var guardian = await app.TokenAsync("vera@example.org");
        Assert.Equal(common, await DetailsAsync(guardian));
        await app.ConfirmAsync(guardian);
        Assert.Empty(await DetailsAsync(guardian));
    }

    [Fact]
    public async Task Invalid_Praesidium_addresses_are_skipped_everywhere()
    {
        await using var app = new App(pg, ("Club:ApplicationNotificationEmails:0", "kaputt@@"), ("Club:ApplicationNotificationEmails:1", "ohne-domain"),
            ("Club:ApplicationNotificationEmails:2", "Antragsteam <team@example.org>"), ("Club:ApplicationNotificationEmails:3", "TEAM@example.org"));
        await app.AddPraesidiumAsync();
        await app.DbAsync(async db =>
        {
            (await db.Members.SingleAsync(m => m.Number == 3)).Email = "kaputt@@";
            return await db.SaveChangesAsync();
        });
        await using var scope = app.Factory.Services.CreateAsyncScope();
        var mail = scope.ServiceProvider.GetRequiredService<PraesidiumMail>();
        Assert.Equal(new[] { "team@example.org" }, (await mail.DecidersAsync()).ToArray());
        Assert.Equal(new[] { "praesidentin@example.org", "vize@example.org" }, (await mail.AllAsync()).ToArray());

        await app.SubmitAsync(ApplicationForms.Adult());
        await JsonAsync(await app.ConfirmAsync(await app.TokenAsync("mia@example.org")));
        var notice = Assert.Single(await app.MailsAsync("team@example.org"));
        Assert.Equal((await app.SingleAsync()).Id, notice.RelatedId);

        // Checklist and reminder: the address of the deciding person is wrong as well.
        var id = await app.DbAsync(async db =>
        {
            var m = new Member { Number = 4, FirstName = "Neu", LastName = "Test", Email = "neu@example.org", Status = MemberStatus.Active };
            db.Members.Add(m);
            var a = await db.MembershipApplications.SingleAsync();
            (a.Status, a.MemberId, a.DecidedByEmail) = (ApplicationStatus.Completed, m.Id, "kaputt@@");
            await db.SaveChangesAsync();
            return m.Id;
        });
        var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
        var application = await db.MembershipApplications.SingleAsync();
        var member = await db.Members.SingleAsync(m => m.Id == id);
        foreach (var f in scope.ServiceProvider.GetServices<IAdmissionFollowUp>()) await f.AdmittedAsync(application, [member]);
        await db.SaveChangesAsync();
        Assert.Equal(2, (await app.MailsAsync("team@example.org")).Count);
        app.Clock.Now = Start.AddDays(4);
        Assert.Equal(1, await scope.ServiceProvider.GetServices<IDailyMemberJob>().OfType<OnboardingReminderJob>().Single().RunAsync());
        Assert.Equal(3, (await app.MailsAsync("team@example.org")).Count);
    }
}
