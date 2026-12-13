using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Handover;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Tasks;

namespace Vereinsmeier.Tests;

/// <summary>UC-M-05: ending a membership because of arrears and expulsion. Today is 2026-12-12.</summary>
[Trait("Category", "Integration")]
public class EndingTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private const string Ground = "Hat das Vereinsgerät mehrfach beschädigt";

    private sealed record Ctx(OnboardingApp App, List<Member> Board, Member Anna, Meeting Meeting)
    {
        public Task<HttpResponseMessage> Exit(string reason, Guid? resolutionId, string? ground = Ground, Guid? member = null, string date = "2026-12-12") =>
            App.SendAsync(HttpMethod.Post, $"/api/members/{member ?? Anna.Id}/exit", P, new { reason, date, resolutionId, ground });

        public async Task<JsonElement> ResolveAsync(string kind, int yes, int no = 0, int abstain = 0, Guid? member = null, bool? chair = null) => await App.JsonAsync(HttpMethod.Post,
            $"/api/meetings/{Meeting.Id}/resolutions", P, new { title = kind, text = "", yes, no, abstain, chairVotedYes = chair, requiresAllPraesidium = false, kind, memberIds = new[] { member ?? Anna.Id } });
    }

    /// <summary>Four people in the Präsidium, three of them present; Anna owes since <paramref name="due"/>.</summary>
    private async Task<Ctx> SetupAsync(OnboardingApp app, DateOnly? due = null, int present = 3)
    {
        var anna = OnboardingApp.Member(11, "Anna", "Musterfrau", "anna@example.org");
        return await app.InScopeAsync(async (_, db) =>
        {
            var board = await Officers.AddAsync(db, ("petra", "Präsident"), ("viktor", "Vizepräsident"), ("vera", "Vizepräsident"), ("volker", "Vizepräsident"));
            var meeting = new Meeting
            {
                Body = ResolutionBody.Praesidium, StartsAt = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero), Agenda = ["Mitglieder"], InvitationSentAt = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero),
                InvitedMemberIds = board.Select(b => b.Id).ToList(), PresentMemberIds = board.Take(present).Select(b => b.Id).ToList(),
            };
            db.Members.Add(anna);
            db.Meetings.Add(meeting);
            if (due is { } d)
            {
                var claim = new FeeClaim { MemberId = anna.Id, Year = 2026, Category = "single", Amount = 30m, DueDate = d, NotifiedOn = d.AddDays(-30), DunningLevel = 1, LastDunningOn = d.AddMonths(1), Reference = "MV-2026-0011" };
                db.FeeClaims.Add(claim);
                db.FeeReminders.Add(new FeeReminder { ClaimId = claim.Id, Level = 1, Label = "Zahlungserinnerung", SentOn = d.AddMonths(1), RecordedAt = app.Clock.Now, RecordedBy = "system" });
            }
            await db.SaveChangesAsync();
            return new Ctx(app, board, anna, meeting);
        });
    }

    private static Guid Id(JsonElement r) => r.GetProperty("id").GetGuid();

    [Fact]
    public async Task An_expulsion_is_unanimous_among_those_present_and_has_no_casting_vote()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app);
        Task<string> OutcomeAsync(JsonElement r) => app.InScopeAsync(async (_, db) => (await db.Resolutions.SingleAsync(x => x.Id == Id(r))) is var x ? $"{x.Outcome} {x.CastingVoteUsed}" : "");
        Assert.Equal("Rejected False", await OutcomeAsync(await c.ResolveAsync("Expulsion", 2, 0, 1)));
        Assert.Equal("Rejected False", await OutcomeAsync(await c.ResolveAsync("Expulsion", 2)));
        Assert.Equal("Rejected False", await OutcomeAsync(await c.ResolveAsync("Expulsion", 1, 1, 1, chair: true)));
        var adopted = await c.ResolveAsync("Expulsion", 3);
        Assert.Equal("Adopted False", await OutcomeAsync(adopted));

        var wrongLinks = await app.SendAsync(HttpMethod.Put, $"/api/resolutions/{Id(adopted)}/links", P, new { memberIds = new[] { c.Board[0].Id }, cashEntryIds = Array.Empty<Guid>() });
        Assert.Contains("steht seit der Sitzung fest", await OnboardingApp.ErrorAsync(wrongLinks));
        Assert.Contains("Begründung fehlt", await OnboardingApp.ErrorAsync(await c.Exit("Expelled", Id(adopted), " ")));
        (await c.Exit("Expelled", Id(adopted))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_member_of_the_Praesidium_does_not_vote_on_the_own_expulsion()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app, present: 4);
        var volker = c.Board[3].Id;
        // Four are present, but only three may vote.
        var r = await c.ResolveAsync("Expulsion", 3, member: volker);
        await app.InScopeAsync(async (_, db) =>
        {
            var stored = await db.Resolutions.SingleAsync(x => x.Id == Id(r));
            Assert.Equal((ResolutionOutcome.Adopted, volker), (stored.Outcome, Assert.Single(stored.ConflictedMemberIds)));
        });
        (await c.Exit("Expelled", Id(r), member: volker)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Only_a_resolution_of_a_meeting_that_names_the_member_is_accepted()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app, new(2026, 9, 30));
        Resolution New(int number, string title, Action<Resolution> change)
        {
            var r = new Resolution { Number = number, Date = new(2026, 12, 12), Title = title, Yes = 3, Outcome = ResolutionOutcome.Adopted, MeetingId = c.Meeting.Id, MemberIds = [c.Anna.Id] };
            change(r);
            return r;
        }
        var circular = New(101, "Umlauf", r => (r.MeetingId, r.CircularId) = (null, Guid.NewGuid()));
        var without = New(102, "Ohne Sitzung", r => (r.MeetingId, r.WithoutMeetingReason) = (null, "telefonisch"));
        var nobody = New(103, "Niemand", r => r.MemberIds = []);
        var expulsion = New(104, "Ausschluss", r => r.Kind = ResolutionKind.Expulsion);
        var rejected = New(105, "Abgelehnt", r => r.Outcome = ResolutionOutcome.Rejected);
        var assembly = New(106, "GV", r => r.Body = ResolutionBody.GeneralAssembly);
        var ordinary = New(107, "Vor der Einführung", _ => { });
        await app.InScopeAsync(async (_, db) =>
        {
            db.Resolutions.AddRange(circular, without, nobody, expulsion, rejected, assembly, ordinary);
            await db.SaveChangesAsync();
        });
        foreach (var reason in new[] { "Arrears", "Expelled" })
        {
            Assert.Contains("ist ein Umlaufbeschluss", await OnboardingApp.ErrorAsync(await c.Exit(reason, circular.Id)));
            Assert.Contains("ohne Sitzung erfasst", await OnboardingApp.ErrorAsync(await c.Exit(reason, without.Id)));
            Assert.Contains("nennt dieses Mitglied nicht", await OnboardingApp.ErrorAsync(await c.Exit(reason, nobody.Id)));
            Assert.Contains("braucht einen Beschluss", await OnboardingApp.ErrorAsync(await c.Exit(reason, null)));
            await OnboardingApp.ErrorAsync(await c.Exit(reason, rejected.Id));
            await OnboardingApp.ErrorAsync(await c.Exit(reason, assembly.Id));
        }
        Assert.Contains("ist ein Beschluss über einen Ausschluss", await OnboardingApp.ErrorAsync(await c.Exit("Arrears", expulsion.Id)));
        Assert.Contains("ist ein Beschluss über eine Beendigung", await OnboardingApp.ErrorAsync(await c.Exit("Expelled", Id(await c.ResolveAsync("ArrearsEnding", 3)))));
        Assert.Equal(MemberStatus.Active, await app.InScopeAsync(async (_, db) => (await db.Members.SingleAsync(m => m.Id == c.Anna.Id)).Status));
        Assert.Equal(0, await app.InScopeAsync((_, db) => db.EndingReasons.CountAsync()));
        (await c.Exit("Arrears", ordinary.Id)).EnsureSuccessStatusCode();
        // Neither kind exists outside of a meeting.
        Assert.False((await app.SendAsync(HttpMethod.Post, "/api/resolutions", P, new { body = "Praesidium", title = "x", text = "", yes = 3, no = 0, abstain = 0, reason = "eilig", kind = "Expulsion", memberIds = new[] { c.Anna.Id } })).IsSuccessStatusCode
            && await app.InScopeAsync((_, db) => db.Resolutions.AnyAsync(r => r.Title == "x" && r.Kind == ResolutionKind.Expulsion)));
    }

    [Fact]
    public async Task Arrears_end_a_membership_only_from_the_day_the_statutes_allow()
    {
        await using var app = new OnboardingApp(pg);
        // Due on 12 October: two full months are over on 12 December, so 13 December is the first day.
        var c = await SetupAsync(app, new(2026, 10, 12));
        var r = Id(await c.ResolveAsync("ArrearsEnding", 2, 1));
        Assert.Contains("hier ab 13.12.2026", await OnboardingApp.ErrorAsync(await c.Exit("Arrears", r)));
        Assert.Contains("hier ab 13.12.2026", await OnboardingApp.ErrorAsync(await c.Exit("Arrears", r, date: "2026-12-13")));

        app.Clock.Now = app.Clock.Now.AddDays(1);
        var facts = await app.JsonAsync(HttpMethod.Get, $"/api/members/{c.Anna.Id}/arrears-facts", P);
        Assert.Equal("Mitgliedsbeitrag 2026: 30,00 € offen, fällig am 12.10.2026. Erinnerungen: Zahlungserinnerung am 12.11.2026.", facts.GetProperty("facts").GetString());
        Assert.True(facts.GetProperty("possible").GetBoolean());

        await app.InScopeAsync((_, db) => db.FeeClaims.ExecuteUpdateAsync(s => s.SetProperty(x => x.PaidAmount, 30m).SetProperty(x => x.Status, ClaimStatus.Paid)));
        Assert.Contains("keinen offenen Beitrag", await OnboardingApp.ErrorAsync(await c.Exit("Arrears", r, date: "2026-12-13")));
        await app.InScopeAsync((_, db) => db.FeeClaims.ExecuteUpdateAsync(s => s.SetProperty(x => x.PaidAmount, 0m).SetProperty(x => x.Status, ClaimStatus.Open)));

        // What is left to do afterwards is listed; nothing changes by itself.
        await app.InScopeAsync(async (_, db) =>
        {
            var item = new InventoryItem { Number = 1, Name = "Funkgerät" };
            db.InventoryItems.Add(item);
            db.Loans.Add(new Loan { ItemId = item.Id, MemberId = c.Anna.Id, LentOn = new(2026, 11, 1), DueOn = new(2026, 12, 30) });
            db.AccountLinks.Add(new AccountLink { Subject = "anna", Username = "anna", Email = c.Anna.Email, MemberId = c.Anna.Id, Status = LinkStatus.Confirmed });
            db.Tasks.Add(new ClubTask { Title = "Saal reservieren", ResponsibleId = c.Anna.Id, DueOn = new(2026, 12, 31) });
            db.Tasks.Add(new ClubTask { Title = "Schon erledigt", ResponsibleId = c.Anna.Id, DueOn = new(2026, 12, 1), Status = ClubTaskStatus.Done, ClosedOn = new(2026, 12, 2) });
            db.EntrustedEntries.Add(new EntrustedEntry { Name = "Vereinsschlüssel", HolderIds = [c.Anna.Id] });
            await db.SaveChangesAsync();
        });
        (await c.Exit("Arrears", r, facts.GetProperty("facts").GetString(), date: "2026-12-13")).EnsureSuccessStatusCode();
        var after = await app.JsonAsync(HttpMethod.Get, $"/api/members/{c.Anna.Id}/lifecycle", P);
        Assert.Single(after.GetProperty("openClaims").EnumerateArray());
        var left = after.GetProperty("afterExit").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Equal(4, left.Count);
        Assert.StartsWith("Ausleihe offen: Funkgerät", left[0]);
        Assert.Equal("Aufgabe „Saal reservieren“: neue Person festlegen", left[1]);
        Assert.Equal("Anvertraut: „Vereinsschlüssel“, siehe Übergabe", left[2]);
        Assert.StartsWith("Login „anna“", left[3]);
        app.Clock.Now = app.Clock.Now.AddMonths(2);
        await app.InScopeAsync(async (sp, db) =>
        {
            await sp.GetRequiredService<FeeNotifier>().DailyAsync(); // reminds of the loan, not of the fee
            Assert.Equal(1, await db.FeeReminders.CountAsync());
        });
        // For arrears the letter is an offer, so nothing is open.
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/members/endings/attention", P)).GetProperty("notices").EnumerateArray());
    }

    [Fact]
    public async Task The_reason_is_only_for_the_Praesidium_and_the_member_and_goes_with_the_anonymisation()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app);
        (await c.Exit("Expelled", Id(await c.ResolveAsync("Expulsion", 3)))).EnsureSuccessStatusCode();
        var url = $"/api/members/{c.Anna.Id}/ending";
        app.Clock.Now = app.Clock.Now.AddMinutes(5);
        (await app.SendAsync(HttpMethod.Post, url + "/reason", P, new { text = "Zweite Fassung der Gründe" })).EnsureSuccessStatusCode();

        var ending = await app.JsonAsync(HttpMethod.Get, url, P);
        Assert.Equal(["Zweite Fassung der Gründe", Ground], ending.GetProperty("reasons").EnumerateArray().Select(r => r.GetProperty("text").GetString()));
        Assert.Equal("2026-12-12", ending.GetProperty("meetingOn").GetString());
        foreach (var role in new[] { "kassier", "rechnungspruefer", "mitglied" })
            foreach (var path in new[] { url, "/api/resolutions/search", $"/api/members/{c.Anna.Id}/arrears-facts" })
                Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, path, role)).StatusCode);
        Assert.Contains("Zweite Fassung", (await app.JsonAsync(HttpMethod.Get, "/api/resolutions/search", P)).GetRawText());
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(await (await app.SendAsync(HttpMethod.Get, "/api/resolutions/export.pdf", P)).Content.ReadAsByteArrayAsync()))
            Assert.DoesNotContain("Fassung", string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)));

        await app.InScopeAsync(async (sp, db) =>
        {
            var member = await db.Members.SingleAsync(m => m.Id == c.Anna.Id);
            var export = JsonSerializer.Serialize(await sp.GetRequiredService<SelfService>().ExportAsync(member), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            Assert.Contains(Ground, export);
            Assert.Contains("Zweite Fassung", export);
            Assert.Equal(2, await db.AuditEntries.CountAsync(a => a.Entity == nameof(EndingReason)));
            member.ExitDate = new(2020, 1, 1);
            await db.SaveChangesAsync();
            await sp.GetRequiredService<RetentionService>().RunAsync();
            Assert.Equal(0, await db.EndingReasons.CountAsync());
            Assert.Equal(1, await db.MembershipEndings.CountAsync());
            foreach (var a in await db.AuditEntries.ToListAsync())
            {
                Assert.DoesNotContain("Vereinsgerät", a.Changes);
                Assert.DoesNotContain("Zweite Fassung", a.Changes);
            }
        });
    }

    [Fact]
    public async Task An_expulsion_stays_open_until_the_written_information_is_recorded()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app);
        (await c.Exit("Expelled", Id(await c.ResolveAsync("Expulsion", 3)))).EnsureSuccessStatusCode();
        var url = $"/api/members/{c.Anna.Id}/ending";
        async Task<int> OpenAsync() => (await app.JsonAsync(HttpMethod.Get, "/api/members/endings/attention", P)).GetProperty("notices").GetArrayLength();
        Assert.Equal(1, await OpenAsync());

        // The preview sends nothing and the mail itself does not contain the reason; the letter does.
        var preview = await app.JsonAsync(HttpMethod.Get, url + "/mail", P);
        Assert.DoesNotContain("Vereinsgerät", preview.GetProperty("body").GetString());
        Assert.Equal(0, await app.InScopeAsync((_, db) => db.OutboxMails.CountAsync(m => m.Kind == MembershipEndings.MailKind)));
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(await (await app.SendAsync(HttpMethod.Get, $"/api/members/{c.Anna.Id}/termination-letter.pdf", P)).Content.ReadAsByteArrayAsync()))
        {
            var text = string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)).Replace(" ", "");
            Assert.Contains("AusschlussausdemVerein", text);
            Assert.Contains(Ground.Replace(" ", ""), text);
            Assert.Contains("Schlichtungseinrichtung", text);
            Assert.Contains("12.12.2026", text);
            Assert.DoesNotContain("§", text); // no clause configured: no wrong number
        }

        (await app.SendAsync(HttpMethod.Post, url + "/mail", P)).EnsureSuccessStatusCode();
        Assert.Equal(0, await OpenAsync());
        await app.InScopeAsync(async (_, db) =>
        {
            var mail = await db.OutboxMails.Include(m => m.Attachments).SingleAsync(m => m.Kind == MembershipEndings.MailKind);
            Assert.Equal(("anna@example.org", 1), (mail.To, mail.Attachments.Count));
            (await db.SentMails.SingleAsync(s => s.Kind == MembershipEndings.MailKind)).Error = "550 unknown";
            await db.SaveChangesAsync();
        });
        Assert.Equal(1, await OpenAsync()); // the mail never arrived

        Task<HttpResponseMessage> Informed(string on) => app.SendAsync(HttpMethod.Post, url + "/informed", P, new { on, by = "Letter" });
        Assert.Contains("Zukunft", await OnboardingApp.ErrorAsync(await Informed("2026-12-13")));
        Assert.Contains("vor dem Beschluss", await OnboardingApp.ErrorAsync(await Informed("2026-12-11")));
        (await Informed("2026-12-12")).EnsureSuccessStatusCode();
        Assert.Equal(0, await OpenAsync());
        Assert.Equal("Letter", (await app.JsonAsync(HttpMethod.Get, url, P)).GetProperty("informedBy").GetString());
    }

    [Fact]
    public async Task An_expulsion_stays_valid_when_somebody_leaves_the_room_for_a_later_item()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app);
        var adopted = await c.ResolveAsync("Expulsion", 3);
        (await app.SendAsync(HttpMethod.Put, $"/api/meetings/{c.Meeting.Id}/attendance", P, new[] { c.Board[0].Id })).EnsureSuccessStatusCode();
        (await c.Exit("Expelled", Id(adopted))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_vote_that_was_not_unanimous_does_not_become_so_by_a_shorter_list()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app);
        // An ordinary resolution: adopted, but one of three did not vote.
        var r = await c.ResolveAsync("Ordinary", 2);
        (await app.SendAsync(HttpMethod.Put, $"/api/meetings/{c.Meeting.Id}/attendance", P, new[] { c.Board[0].Id, c.Board[1].Id })).EnsureSuccessStatusCode();
        Assert.Contains("stimmberechtigt anwesend: 3", await OnboardingApp.ErrorAsync(await c.Exit("Expelled", Id(r))));
    }

    [Fact]
    public async Task A_quorum_missed_only_because_of_conflicts_is_accepted_with_a_hint()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app, present: 3);
        Task<HttpResponseMessage> Resolve(string title, params Member[] conflicted) => app.SendAsync(HttpMethod.Post, $"/api/meetings/{c.Meeting.Id}/resolutions", P,
            new { title, text = "", yes = 1, no = 0, abstain = 0, requiresAllPraesidium = false, conflictedMemberIds = conflicted.Select(m => m.Id) });
        async Task<string?> NoteAsync(string title) => await app.InScopeAsync(async (_, db) => (await db.Resolutions.SingleAsync(r => r.Title == title)).QuorumNote);
        // Three are present, two of them with a conflict: they count for the presence.
        (await Resolve("Anwesend", c.Board[1], c.Board[2])).EnsureSuccessStatusCode();
        Assert.Null(await NoteAsync("Anwesend"));

        await app.InScopeAsync((_, db) => db.Meetings.ExecuteUpdateAsync(s => s.SetProperty(m => m.PresentMemberIds, new List<Guid> { c.Board[0].Id, c.Board[1].Id })));
        Assert.Contains("mindestens 3 von 4", await OnboardingApp.ErrorAsync(await Resolve("Zu wenige")));
        Assert.Contains("mindestens 3 von 4", await OnboardingApp.ErrorAsync(await Resolve("Auch andere fehlen", c.Board[2])));
        (await Resolve("Verlassen", c.Board[2], c.Board[3])).EnsureSuccessStatusCode();
        Assert.Equal("Anwesend waren 2 von 4 Mitgliedern des Präsidiums, nötig sind 3. Es fehlten nur Befangene. Die Statuten regeln diesen Fall nicht.", await NoteAsync("Verlassen"));
        var id = await app.InScopeAsync(async (_, db) => (await db.Resolutions.SingleAsync(r => r.Title == "Verlassen")).Id);
        foreach (var url in new[] { $"/api/meetings/{c.Meeting.Id}/minutes.pdf", $"/api/resolutions/{id}/pdf", "/api/resolutions/export.pdf" })
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(await (await app.SendAsync(HttpMethod.Get, url, P)).Content.ReadAsByteArrayAsync());
            Assert.Contains("DieStatutenregelndiesenFallnicht", string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)).Replace(" ", ""));
        }
    }

    [Fact]
    public async Task Without_an_invitation_for_everybody_there_is_no_quorum()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app);
        var meeting = c.Meeting.Id;
        await app.InScopeAsync(async (_, db) =>
        {
            (await db.Members.SingleAsync(m => m.Id == c.Board[3].Id)).Email = "";
            var m = await db.Meetings.SingleAsync();
            (m.InvitationSentAt, m.InvitedMemberIds) = (null, null);
            m.StartsAt = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
            await db.SaveChangesAsync();
        });
        (await app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/invite", P)).EnsureSuccessStatusCode();
        Assert.Equal(c.Board[3].Id, Assert.Single((await app.JsonAsync(HttpMethod.Get, $"/api/meetings/{meeting}/detail", P)).GetProperty("notInvited").EnumerateArray()).GetProperty("id").GetGuid());

        app.Clock.Now = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        object body = new { title = "Ankauf", text = "", yes = 3, no = 0, abstain = 0, requiresAllPraesidium = false };
        Assert.Contains("ist keine Einladung vermerkt", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/resolutions", P, body)));
        Assert.Contains("schon vermerkt", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/invited", P, new { memberIds = new[] { c.Board[0].Id } })));
        (await app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/invited", P, new { memberIds = new[] { c.Board[3].Id } })).EnsureSuccessStatusCode();
        // A mail that failed finally is no invitation either, until a person records another way.
        await app.InScopeAsync((_, db) => db.SentMails.Where(s => s.To == c.Board[1].Email).ExecuteUpdateAsync(s => s.SetProperty(x => x.Error, "550 unknown")));
        Assert.Contains("viktor Muster", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/resolutions", P, body)));
        (await app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/invited", P, new { memberIds = new[] { c.Board[1].Id } })).EnsureSuccessStatusCode();
        (await app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/resolutions", P, body)).EnsureSuccessStatusCode();
    }
}
