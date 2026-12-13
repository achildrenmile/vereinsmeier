using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using UglyToad.PdfPig;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>UC-B-04: who is really invited to the general assembly. Today is 2026-12-12, the assembly on 2027-01-20, the last day of the notice period 2027-01-06.</summary>
[Trait("Category", "Integration")]
public class AssemblyInvitationTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";

    private sealed record Ctx(OnboardingApp App, string Url, Guid Id, Member Anna, Member Otto, Member Hans, Member Hanna)
    {
        public Task<JsonElement> LettersAsync() => App.JsonAsync(HttpMethod.Get, Url + "/letters", P);
        public Task<HttpResponseMessage> DeliverAsync(string? day, params Guid[] members) => App.SendAsync(HttpMethod.Post, Url + "/letters/delivered", P, new { memberIds = members, deliveredOn = day });
        public async Task<JsonElement> InListAsync() => (await App.JsonAsync(HttpMethod.Get, "/api/meetings", P)).EnumerateArray().Single();

        public Task FailAsync(Member m) => App.InScopeAsync(async (_, db) =>
        {
            var row = await db.AssemblyInvitations.SingleAsync(r => r.MemberId == m.Id);
            await db.SentMails.Where(s => s.Id == row.SentMailId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Error, "550 unknown"));
        });
    }

    /// <summary>Otto has no address, Hans and Hanna share one.</summary>
    private static async Task<Ctx> SetupAsync(OnboardingApp app, bool invite = true)
    {
        var (anna, otto) = (OnboardingApp.Member(1, "Anna", "Musterfrau", "anna@example.org"), OnboardingApp.Member(2, "Otto", "Ohnemail", ""));
        var (hans, hanna) = (OnboardingApp.Member(3, "Hans", "Haushalt", "haushalt@example.org"), OnboardingApp.Member(4, "Hanna", "Haushalt", "haushalt@example.org"));
        anna.Type = hans.Type = MemberType.Ordinary;
        (otto.Street, otto.PostalCode, otto.City) = ("Musterweg 1", "9999", "Musterort");
        await app.InScopeAsync((_, db) => { db.Members.AddRange(anna, otto, hans, hanna); return db.SaveChangesAsync(); });
        var m = await app.JsonAsync(HttpMethod.Post, "/api/meetings", P, new { body = "GeneralAssembly", startsAt = "2027-01-20T17:00:00Z", location = "Vereinsheim", agenda = new[] { "Bericht", "Wahl" } });
        var c = new Ctx(app, $"/api/meetings/{m.GetProperty("id").GetGuid()}", m.GetProperty("id").GetGuid(), anna, otto, hans, hanna);
        if (invite) (await app.SendAsync(HttpMethod.Post, c.Url + "/invite", P)).EnsureSuccessStatusCode();
        return c;
    }

    private static List<(string, string)> Open(JsonElement d) =>
        d.GetProperty("letters").EnumerateArray().Where(l => l.GetProperty("deliveredOn").ValueKind == JsonValueKind.Null).Select(l => (l.GetProperty("name").GetString()!, l.GetProperty("reason").GetString()!)).ToList();

    private static int Int(JsonElement e, string name) => e.GetProperty(name).GetInt32();

    [Fact]
    public async Task Without_an_address_a_member_is_not_invited_until_the_letter_is_delivered()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app);
        var d = await c.LettersAsync();
        Assert.Equal((3, 0, 1, "2027-01-06", 25), (Int(d, "invited"), Int(d, "byLetter"), Int(d, "open"), d.GetProperty("lastDay").GetString(), Int(d, "daysLeft")));
        Assert.Equal([("Otto Ohnemail", "NoAddress")], Open(d));
        var m = await c.InListAsync();
        Assert.Equal((3, 1), (Int(m, "invitedCount"), Int(m, "notInvitedCount")));
        var warning = (await app.JsonAsync(HttpMethod.Get, "/api/meetings/assembly-letters", P)).EnumerateArray().Single();
        Assert.Equal((1, 25), (Int(warning, "open"), Int(warning, "daysLeft")));

        var res = await app.SendAsync(HttpMethod.Get, c.Url + "/letters.pdf", P);
        using (var pdf = PdfDocument.Open(await res.Content.ReadAsByteArrayAsync()))
        {
            Assert.Equal(1, pdf.NumberOfPages);
            var text = string.Concat(pdf.GetPage(1).Letters.Select(l => l.Value)).Replace(" ", "");
            foreach (var part in new[] { "OttoOhnemail", "Musterweg1", "9999Musterort", "Liebe/rOtto", "EinladungzurGeneralversammlung", "2.Wahl", "Vereinsheim" }) Assert.Contains(part, text);
        }

        Assert.Contains("Tag der Zustellung angeben", await OnboardingApp.ErrorAsync(await c.DeliverAsync(null, c.Otto.Id)));
        Assert.Contains("nicht in der Zukunft", await OnboardingApp.ErrorAsync(await c.DeliverAsync("2026-12-13", c.Otto.Id)));
        Assert.Contains("nicht vor der Einladung", await OnboardingApp.ErrorAsync(await c.DeliverAsync("2026-12-11", c.Otto.Id)));
        Assert.Contains("mindestens ein Mitglied", await OnboardingApp.ErrorAsync(await c.DeliverAsync("2026-12-12")));
        Assert.Contains("Anna Musterfrau ist bereits eingeladen", await OnboardingApp.ErrorAsync(await c.DeliverAsync("2026-12-12", c.Otto.Id, c.Anna.Id)));
        Assert.Equal(1, Int(await c.LettersAsync(), "open")); // all or nothing

        app.Clock.Now = app.Clock.Now.AddDays(4);
        (await c.DeliverAsync("2026-12-15", c.Otto.Id)).EnsureSuccessStatusCode();
        d = await c.LettersAsync();
        Assert.Equal((4, 1, 0), (Int(d, "invited"), Int(d, "byLetter"), Int(d, "open")));
        Assert.False(d.GetProperty("letters")[0].GetProperty("late").GetBoolean());
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/meetings/assembly-letters", P)).EnumerateArray());
        Assert.Contains("bereits eingeladen", await OnboardingApp.ErrorAsync(await c.DeliverAsync("2026-12-15", c.Otto.Id)));
        Assert.Contains("kein Brief nötig", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Get, c.Url + "/letters.pdf", P)));
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Get, $"{c.Url}/letters.pdf?memberId={c.Otto.Id}", P)).StatusCode);
        await app.InScopeAsync(async (_, db) =>
        {
            var row = await db.AssemblyInvitations.SingleAsync(r => r.MemberId == c.Otto.Id);
            Assert.Equal((new DateOnly(2026, 12, 15), app.Clock.Now), (row.DeliveredOn!.Value, row.RecordedAt!.Value));
            Assert.Equal(2, await db.AuditEntries.CountAsync(a => a.Entity == nameof(AssemblyInvitation) && a.EntityId == row.Id));
        });

        d = await app.JsonAsync(HttpMethod.Delete, $"{c.Url}/letters/{c.Otto.Id}", P);
        Assert.Equal([("Otto Ohnemail", "NoAddress")], Open(d));
        Assert.Contains("keine Zustellung vermerkt", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Delete, $"{c.Url}/letters/{c.Otto.Id}", P)));
    }

    [Fact]
    public async Task A_finally_failed_mail_puts_only_that_person_back_on_the_list()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app);
        await c.FailAsync(c.Hanna);
        Assert.Equal([("Otto Ohnemail", "NoAddress"), ("Hanna Haushalt", "MailFailed")], Open(await c.LettersAsync()));
        Assert.Equal(2, Int(await c.InListAsync(), "invitedCount"));
        // A corrected address is no invitation, and changing the address of somebody invited takes nothing away.
        await app.InScopeAsync(async (_, db) =>
        {
            await db.Members.Where(m => m.Id == c.Hanna.Id || m.Id == c.Anna.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Email, m => "new-" + m.Email));
            db.Members.Add(OnboardingApp.Member(9, "Nina", "Neu", "nina@example.org"));
            await db.SaveChangesAsync();
        });
        Assert.Equal([("Otto Ohnemail", "NoAddress"), ("Hanna Haushalt", "MailFailed"), ("Nina Neu", "NoMail")], Open(await c.LettersAsync()));
        // Sending the mail again from the outbox clears the error.
        await app.InScopeAsync((_, db) => db.SentMails.ExecuteUpdateAsync(s => s.SetProperty(m => m.Error, (string?)null)));
        Assert.DoesNotContain(("Hanna Haushalt", "MailFailed"), Open(await c.LettersAsync()));
        // Who has left needs no letter.
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.LastName == "Neu" || m.LastName == "Ohnemail").ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MemberStatus.Left)));
        Assert.Empty(Open(await c.LettersAsync()));
    }

    [Fact]
    public async Task Late_or_missing_invitations_are_shown_and_never_block_the_assembly()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app);
        await c.FailAsync(c.Hans);
        app.Clock.Now = new(2027, 1, 10, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(-4, Int((await app.JsonAsync(HttpMethod.Get, "/api/meetings/assembly-letters", P)).EnumerateArray().Single(), "daysLeft"));
        (await c.DeliverAsync("2027-01-08", c.Otto.Id)).EnsureSuccessStatusCode();
        var letter = (await c.LettersAsync()).GetProperty("letters").EnumerateArray().Single(l => l.GetProperty("memberId").GetGuid() == c.Otto.Id);
        Assert.True(letter.GetProperty("late").GetBoolean());

        app.Clock.Now = new(2027, 1, 20, 18, 0, 0, TimeSpan.Zero);
        (await app.SendAsync(HttpMethod.Put, c.Url + "/attendance", P, new[] { c.Anna.Id, c.Hans.Id })).EnsureSuccessStatusCode();
        await app.JsonAsync(HttpMethod.Post, c.Url + "/resolutions", P, new { title = "Entlastung", text = "", yes = 2, no = 0, abstain = 0, requiresAllPraesidium = false });
        (await app.SendAsync(HttpMethod.Post, c.Url + "/close", P, new { minutes = "Text" })).EnsureSuccessStatusCode();
        // Closed minutes keep the numbers, whoever leaves later.
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == c.Hans.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MemberStatus.Left)));
        var m = await c.InListAsync();
        Assert.Equal((3, 1), (Int(m, "invitedCount"), Int(m, "notInvitedCount")));
        using var pdf = PdfDocument.Open(await (await app.SendAsync(HttpMethod.Get, c.Url + "/minutes.pdf", P)).Content.ReadAsByteArrayAsync());
        Assert.Contains("an3Personen;ohnevermerkteEinladung:1", string.Concat(pdf.GetPage(1).Letters.Select(l => l.Value)).Replace(" ", ""));
        Assert.Contains("abgeschlossen", await OnboardingApp.ErrorAsync(await c.DeliverAsync("2027-01-08", c.Hans.Id)));
        Assert.Contains("abgeschlossen", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Delete, $"{c.Url}/letters/{c.Otto.Id}", P)));
    }

    [Fact]
    public async Task Invitations_from_before_are_known_by_address_only()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app);
        await app.InScopeAsync((_, db) => db.AssemblyInvitations.ExecuteDeleteAsync());
        Assert.Equal([("Otto Ohnemail", "NoAddress")], Open(await c.LettersAsync()));
        await app.InScopeAsync(async (_, db) =>
        {
            var one = await db.SentMails.Where(s => s.To == "haushalt@example.org").Select(s => s.Id).FirstAsync();
            await db.SentMails.Where(s => s.Id == one).ExecuteUpdateAsync(s => s.SetProperty(x => x.Error, "550"));
        });
        Assert.Equal([("Otto Ohnemail", "NoAddress"), ("Hans Haushalt", "MailFailed"), ("Hanna Haushalt", "MailFailed")], Open(await c.LettersAsync()));
        (await c.DeliverAsync("2026-12-12", c.Hanna.Id)).EnsureSuccessStatusCode();
        Assert.Equal([("Otto Ohnemail", "NoAddress"), ("Hans Haushalt", "MailFailed")], Open(await c.LettersAsync()));
    }

    [Fact]
    public async Task Only_invited_assemblies_have_letters_and_only_the_Praesidium_sees_them()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app, invite: false);
        Assert.Contains("noch nicht verschickt", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Get, c.Url + "/letters", P)));
        Assert.Contains("noch nicht verschickt", await OnboardingApp.ErrorAsync(await c.DeliverAsync("2026-12-12", c.Otto.Id)));
        var board = await app.JsonAsync(HttpMethod.Post, "/api/meetings", P, new { body = "Praesidium", startsAt = "2027-01-20T17:00:00Z", location = "Vereinsheim", agenda = new[] { "Bericht" } });
        Assert.Contains("nur zur Generalversammlung", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Get, $"/api/meetings/{board.GetProperty("id").GetGuid()}/letters", P)));
        foreach (var role in new[] { "kassier", "rechnungspruefer", "mitglied" })
        {
            foreach (var url in new[] { c.Url + "/letters", c.Url + "/letters.pdf", "/api/meetings/assembly-letters" })
                Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, url, role)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Post, c.Url + "/letters/delivered", role, new { memberIds = new[] { c.Otto.Id }, deliveredOn = "2026-12-12" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Delete, $"{c.Url}/letters/{c.Otto.Id}", role)).StatusCode);
        }
    }

    [Fact]
    public async Task The_export_names_the_own_invitation_and_the_audit_log_holds_no_name()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app);
        (await c.DeliverAsync("2026-12-12", c.Otto.Id)).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (_, db) =>
        {
            var json = JsonSerializer.Serialize(await Vereinsmeier.Api.Privacy.PersonalData.ForMemberAsync(db, await db.Members.SingleAsync(m => m.Id == c.Otto.Id), false, default));
            Assert.Contains("\"letterDeliveredOn\":\"2026-12-12\"", json);
            foreach (var entry in await db.AuditEntries.Where(a => a.Entity == nameof(AssemblyInvitation)).ToListAsync())
                Assert.DoesNotContain("Otto", JsonSerializer.Serialize(entry));
        });
    }
}
