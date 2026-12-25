using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>Conflicts of interest, circular resolutions, register search and PDFs (UC-B-01..04).</summary>
[Trait("Category", "Integration")]
public class GovernanceFeatureTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private sealed record Ctx(VereinsDb Db, FixedClock Clock, FakeMail Mail, GovernanceService Gov, ResolutionService Res, List<Member> P, List<Member> Supporters, ClubOptions Club);

    // 2026-12-07 10:00 UTC = 11:00 Vienna
    private async Task<Ctx> SetupAsync(ClubOptions? options = null)
    {
        var club = options ?? new ClubOptions { Name = "Musterverein", Iban = "AT611904300234573201" };
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var connection = pg.NewDatabase("gf");
        var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(connection).UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(new SystemActor(), clock)).Options);

        string[] functions = ["Präsident", "1. Vizepräsident", "2. Vizepräsident", "Kassier"];
        var p = functions.Select((f, i) => new Member
        {
            Number = i + 1, FirstName = "P" + i, LastName = "Test", Email = $"p{i}@example.org",
            Status = MemberStatus.Active, Type = MemberType.Ordinary, PraesidiumFunction = f,
        }).ToList();
        var supporters = Enumerable.Range(0, 2).Select(i => new Member
        {
            Number = 10 + i, FirstName = "F" + i, LastName = "Test", Email = $"f{i}@example.org", Status = MemberStatus.Active, Type = MemberType.Supporting,
        }).ToList();
        db.Members.AddRange(p);
        db.Members.AddRange(supporters);
        await db.SaveChangesAsync();

        var opts = Options.Create(club);
        var mail = new FakeMail();
        return new Ctx(db, clock, mail, new GovernanceService(db, clock, opts, mail, NullLogger<GovernanceService>.Instance),
            new ResolutionService(db, clock, opts), p, supporters, club);
    }

    private static async Task<Meeting> InvitedPraesidiumMeetingAsync(Ctx c, params Member[] present)
    {
        var m = await c.Gov.CreateAsync(new(ResolutionBody.Praesidium, c.Clock.Now.AddDays(3), "Klubheim", null, ["Beschlüsse"]));
        await c.Gov.InviteAsync(m.Id);
        c.Clock.Now = m.StartsAt;
        await c.Gov.SetAttendanceAsync(m.Id, present.Select(x => x.Id).ToList());
        return m;
    }

    [Fact]
    public async Task Meeting_tie_is_decided_by_the_Praesident()
    {
        var c = await SetupAsync();
        var m = await InvitedPraesidiumMeetingAsync(c, [.. c.P]);
        var r = await c.Gov.ResolveAsync(m.Id, new("Anschaffung Antenne", "", 2, 2, 0, true, false), c.Res);
        Assert.Equal(ResolutionOutcome.Adopted, r.Outcome);
        Assert.True(r.CastingVoteUsed);
    }

    [Fact]
    public async Task Conflicted_members_have_no_vote_but_count_as_present()
    {
        var c = await SetupAsync();
        var m = await InvitedPraesidiumMeetingAsync(c, [.. c.P]);
        var kassier = c.P[3];

        // Four present, one conflicted: at most three votes.
        await Assert.ThrowsAsync<DomainException>(() =>
            c.Gov.ResolveAsync(m.Id, new("Vertrag Kassier", "", 4, 0, 0, null, false, [kassier.Id]), c.Res));
        var r = await c.Gov.ResolveAsync(m.Id, new("Vertrag Kassier", "", 2, 1, 0, null, false, [kassier.Id], [kassier.Id]), c.Res);
        Assert.Equal(ResolutionOutcome.Adopted, r.Outcome);
        Assert.Equal([kassier.Id], r.ConflictedMemberIds);
        Assert.Equal([kassier.Id], r.MemberIds);

        // Quorum 3 of 4: the member with the conflict counts while present.
        await c.Gov.SetAttendanceAsync(m.Id, [c.P[0].Id, c.P[1].Id, kassier.Id]);
        Assert.Null((await c.Gov.ResolveAsync(m.Id, new("Vertrag Kassier", "", 2, 0, 0, null, false, [kassier.Id]), c.Res)).QuorumNote);
        // Absent, and somebody without a conflict is missing as well: no quorum.
        await c.Gov.SetAttendanceAsync(m.Id, [c.P[0].Id, c.P[1].Id]);
        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            c.Gov.ResolveAsync(m.Id, new("Vertrag Kassier", "", 2, 0, 0, null, false, [kassier.Id]), c.Res));
        Assert.Contains("mindestens 3 von 4", ex.Message);

        // Only Präsidium members can be conflicted.
        await Assert.ThrowsAsync<DomainException>(() =>
            c.Gov.ResolveAsync(m.Id, new("X", "", 1, 0, 0, null, false, [c.Supporters[0].Id]), c.Res));
    }

    [Fact]
    public async Task Conflicted_Praesident_has_no_casting_vote()
    {
        var c = await SetupAsync();
        var m = await InvitedPraesidiumMeetingAsync(c, [.. c.P]);
        var praesident = c.P[0];
        var ex = await Assert.ThrowsAsync<DomainException>(() => c.Gov.ResolveAsync(m.Id, new("Ehrung Präsident", "", 1, 1, 1, true, false, [praesident.Id]), c.Res));
        Assert.Contains("ist befangen", ex.Message);
        var r = await c.Gov.ResolveAsync(m.Id, new("Ehrung Präsident", "", 1, 1, 1, null, false, [praesident.Id]), c.Res);
        Assert.Equal(ResolutionOutcome.Rejected, r.Outcome);
        Assert.False(r.CastingVoteUsed);
    }

    [Fact]
    public async Task Business_under_15_3_needs_all_members_without_conflict()
    {
        var c = await SetupAsync();
        var m = await InvitedPraesidiumMeetingAsync(c, [.. c.P]);
        var kassier = c.P[3];
        await Assert.ThrowsAsync<DomainException>(() =>
            c.Gov.ResolveAsync(m.Id, new("Kaufvertrag mit Kassier", "", 2, 0, 1, null, true, [kassier.Id]), c.Res));
        var r = await c.Gov.ResolveAsync(m.Id, new("Kaufvertrag mit Kassier", "", 3, 0, 0, null, true, [kassier.Id]), c.Res);
        Assert.Equal(ResolutionOutcome.Adopted, r.Outcome);
        Assert.True(r.RequiresAllPraesidium);
    }

    [Fact]
    public async Task Circular_resolution_passes_when_everybody_voted_and_is_dated_on_the_decision_day()
    {
        var c = await SetupAsync();
        var circular = await c.Gov.StartCircularAsync(
            new("Ankauf Funkgerät", "Das Präsidium beschließt den Ankauf eines Funkgeräts um EUR 450.", c.Clock.Now.AddDays(5)), c.P[1].Id, "p1", c.Res);
        Assert.Equal(4, c.Mail.Sent.Count);
        Assert.All(c.Mail.Sent, m => Assert.Contains("Ankauf Funkgerät", m.Subject));
        Assert.Contains("Frist: Samstag, 12.12.2026, 11:00 Uhr", c.Mail.Sent[0].Body);

        await c.Gov.VoteCircularAsync(circular.Id, c.P[0].Id, VoteChoice.Yes, "p0", c.Res);
        await Assert.ThrowsAsync<DomainException>(() => c.Gov.VoteCircularAsync(circular.Id, c.P[0].Id, VoteChoice.No, "p0", c.Res)); // only once
        await Assert.ThrowsAsync<DomainException>(() => c.Gov.VoteCircularAsync(circular.Id, c.Supporters[0].Id, VoteChoice.Yes, "f0", c.Res));
        c.Clock.Now = c.Clock.Now.AddDays(1);
        await c.Gov.VoteCircularAsync(circular.Id, c.P[1].Id, VoteChoice.Yes, "p1", c.Res);
        await c.Gov.VoteCircularAsync(circular.Id, c.P[2].Id, VoteChoice.No, "p2", c.Res);
        Assert.Equal(CircularStatus.Open, circular.Status);

        c.Clock.Now = c.Clock.Now.AddDays(1); // 2026-12-09
        await c.Gov.VoteCircularAsync(circular.Id, c.P[3].Id, VoteChoice.Abstain, "p3", c.Res);
        Assert.Equal(CircularStatus.Decided, circular.Status);

        var r = await c.Db.Resolutions.SingleAsync(x => x.Id == circular.ResolutionId);
        Assert.Equal(new DateOnly(2026, 12, 9), r.Date);
        Assert.Equal("P-2026-001", r.Label);
        Assert.Equal((2, 1, 1, ResolutionOutcome.Adopted), (r.Yes, r.No, r.Abstain, r.Outcome));
        Assert.Equal(circular.Id, r.CircularId);

        var votes = await c.Db.CircularVotes.Where(v => v.CircularId == circular.Id).OrderBy(v => v.At).ToListAsync();
        Assert.Equal(["p0", "p1", "p2", "p3"], votes.Select(v => v.Actor));
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero), votes[0].At);
        Assert.Equal(4, c.Mail.Sent.Count(m => m.Subject.StartsWith("Ergebnis")));
        Assert.Contains("angenommen (P-2026-001", c.Mail.Sent.Last().Body);
        Assert.True(await c.Db.AuditEntries.AnyAsync(a => a.Entity == nameof(CircularVote)));

        await Assert.ThrowsAsync<DomainException>(() => c.Gov.VoteCircularAsync(circular.Id, c.P[3].Id, VoteChoice.Yes, "p3", c.Res));
    }

    [Fact]
    public async Task Circular_fails_without_full_participation_by_the_deadline()
    {
        var c = await SetupAsync();
        await Assert.ThrowsAsync<DomainException>(() =>
            c.Gov.StartCircularAsync(new("Zu spät", "…", c.Clock.Now.AddMinutes(-1)), c.P[0].Id, "p0", c.Res));
        await Assert.ThrowsAsync<DomainException>(() =>
            c.Gov.StartCircularAsync(new("Kein Präsidium", "…", c.Clock.Now.AddDays(1)), c.Supporters[0].Id, "f0", c.Res));

        var circular = await c.Gov.StartCircularAsync(new("Sommerfest", "Ausrichtung eines Sommerfests.", c.Clock.Now.AddDays(2)), c.P[0].Id, "p0", c.Res);
        foreach (var p in c.P.Take(3)) await c.Gov.VoteCircularAsync(circular.Id, p.Id, VoteChoice.Yes, p.FirstName, c.Res);
        Assert.Equal(0, await c.Gov.CloseExpiredCircularsAsync(c.Res));

        c.Clock.Now = c.Clock.Now.AddDays(2).AddMinutes(1);
        var ex = await Assert.ThrowsAsync<DomainException>(() => c.Gov.VoteCircularAsync(circular.Id, c.P[3].Id, VoteChoice.Yes, "p3", c.Res));
        Assert.Contains("Frist", ex.Message);
        var stored = await c.Db.CircularResolutions.AsNoTracking().SingleAsync(x => x.Id == circular.Id);
        Assert.Equal(CircularStatus.Failed, stored.Status);
        Assert.Contains("3 von 4", stored.FailureReason);
        Assert.Null(stored.ResolutionId);
        Assert.Equal(0, await c.Db.Resolutions.CountAsync());
        Assert.Contains("nicht zustande gekommen", c.Mail.Sent.Last().Body);
    }

    [Fact]
    public async Task Circular_with_quorum_rule_is_decided_at_the_deadline()
    {
        var c = await SetupAsync(new ClubOptions { Name = "Musterverein", CircularResolution = new() { RequireAllToTakePart = false } });
        var circular = await c.Gov.StartCircularAsync(new("Beitrag", "…", c.Clock.Now.AddDays(1)), c.P[0].Id, "p0", c.Res);
        await c.Gov.VoteCircularAsync(circular.Id, c.P[0].Id, VoteChoice.Yes, "p0", c.Res);
        await c.Gov.VoteCircularAsync(circular.Id, c.P[1].Id, VoteChoice.Yes, "p1", c.Res);
        await c.Gov.VoteCircularAsync(circular.Id, c.P[2].Id, VoteChoice.No, "p2", c.Res);

        c.Clock.Now = c.Clock.Now.AddDays(1).AddHours(1);
        Assert.Equal(1, await c.Gov.CloseExpiredCircularsAsync(c.Res));
        var r = await c.Db.Resolutions.SingleAsync();
        Assert.Equal(ResolutionOutcome.Adopted, r.Outcome);
        Assert.Equal(new DateOnly(2026, 12, 8), r.Date);
    }

    [Fact]
    public async Task Circular_with_conflicted_Praesident_tie_is_rejected()
    {
        var c = await SetupAsync();
        var circular = await c.Gov.StartCircularAsync(new("Ehrenmitgliedschaft Präsident", "…", c.Clock.Now.AddDays(3), false, [c.P[0].Id], [c.P[0].Id]),
            c.P[1].Id, "p1", c.Res);
        Assert.Contains("befangen", c.Mail.Sent.Single(m => m.To == "p0@example.org").Body);
        await Assert.ThrowsAsync<DomainException>(() => c.Gov.VoteCircularAsync(circular.Id, c.P[0].Id, VoteChoice.Yes, "p0", c.Res));

        await c.Gov.VoteCircularAsync(circular.Id, c.P[1].Id, VoteChoice.Yes, "p1", c.Res);
        await c.Gov.VoteCircularAsync(circular.Id, c.P[2].Id, VoteChoice.No, "p2", c.Res);
        await c.Gov.VoteCircularAsync(circular.Id, c.P[3].Id, VoteChoice.Abstain, "p3", c.Res);
        Assert.Equal(CircularStatus.Decided, circular.Status);
        var r = await c.Db.Resolutions.SingleAsync();
        Assert.Equal((ResolutionOutcome.Rejected, false), (r.Outcome, r.CastingVoteUsed));
        Assert.Equal([c.P[0].Id], r.ConflictedMemberIds);
        Assert.Equal([c.P[0].Id], r.MemberIds);
    }

    [Fact]
    public async Task Register_search_and_pdfs()
    {
        var c = await SetupAsync();
        var account = new CashAccount { Name = "Bank", Kind = AccountKind.Bank, OpeningDate = new DateOnly(2026, 1, 1) };
        var entry = new CashEntry { AccountId = account.Id, Date = new DateOnly(2026, 11, 3), Amount = -450m, Category = "Ausrüstung", Text = "Funkgerät" };
        c.Db.CashAccounts.Add(account);
        c.Db.CashEntries.Add(entry);
        await c.Db.SaveChangesAsync();

        var buy = await c.Res.RecordAsync(new(ResolutionBody.Praesidium, "Ankauf Funkgerät", "Kauf eines Handfunkgeräts 100% genehmigt", 3, 0, 0, null,
            CashEntryIds: [entry.Id]));
        var admit = await c.Res.RecordAsync(new(ResolutionBody.Praesidium, "Aufnahme", "", 3, 0, 0, null));
        c.Supporters[0].AdmissionResolutionId = admit.Id;
        await c.Db.SaveChangesAsync();
        c.Clock.Now = new DateTimeOffset(2027, 3, 1, 10, 0, 0, TimeSpan.Zero);
        var ga = await c.Res.RecordAsync(new(ResolutionBody.GeneralAssembly, "Entlastung", "Das Präsidium wird entlastet.", 20, 0, 2, null,
            MemberIds: [c.P[0].Id]));
        await Assert.ThrowsAsync<DomainException>(() => c.Res.RecordAsync(new(ResolutionBody.Praesidium, "X", "", 1, 0, 0, null, MemberIds: [Guid.NewGuid()])));

        async Task<List<string>> Find(ResolutionQuery q) => (await ResolutionRegister.SearchAsync(c.Db, q)).Select(r => r.Label).ToList();
        Assert.Equal([buy.Label], await Find(new("funkgerät")));
        Assert.Equal([buy.Label], await Find(new("100%"))); // wildcards are escaped
        Assert.Empty(await Find(new("_")));
        Assert.Equal([admit.Label], await Find(new("p-2026-002")));
        Assert.Equal([ga.Label], await Find(new(Year: 2027)));
        Assert.Equal(2, (await Find(new(Year: 2026, Body: ResolutionBody.Praesidium))).Count);
        Assert.Equal([ga.Label], await Find(new(Body: ResolutionBody.GeneralAssembly)));
        Assert.Equal([admit.Label], await Find(new(MemberId: c.Supporters[0].Id)));
        Assert.Equal([ga.Label], await Find(new(MemberId: c.P[0].Id)));
        Assert.Equal([buy.Label], await Find(new(CashEntryId: entry.Id)));
        Assert.Equal(3, (await Find(new())).Count);

        await c.Res.LinkAsync(admit.Id, [c.Supporters[1].Id], [entry.Id]);
        Assert.Equal(2, (await Find(new(CashEntryId: entry.Id))).Count);

        var all = await ResolutionRegister.SearchAsync(c.Db, new());
        var register = ResolutionPdf.RenderRegister(c.Club, all, await ResolutionRegister.DescribeAsync(c.Db, new(Year: 2026)), new DateOnly(2027, 3, 1));
        AssertPdf(register);
        var names = new Dictionary<Guid, string> { [c.P[0].Id] = "P0 Test" };
        var labels = new Dictionary<Guid, string> { [entry.Id] = "03.11.2026 -450,00 € Funkgerät" };
        AssertPdf(ResolutionPdf.RenderSingle(c.Club, buy, new ResolutionContext(names, labels,
            [("P0 Test", VoteChoice.Yes, c.Clock.Now)], "Umlaufbeschluss (schriftlich)"), new DateOnly(2027, 3, 1)));
    }

    [Fact]
    public async Task Minutes_can_be_drafted_printed_and_are_locked_after_closing()
    {
        var c = await SetupAsync();
        var ga = await c.Gov.CreateAsync(new(ResolutionBody.GeneralAssembly, c.Clock.Now.AddDays(30), "Klubheim", null, ["Berichte", "Wahlen"]));
        await c.Gov.InviteAsync(ga.Id);
        await c.Gov.SubmitMotionAsync(ga.Id, c.Supporters[0].Id, "Mehr Fieldday", "Bitte zwei Fielddays pro Jahr.");
        c.Clock.Now = ga.StartsAt;
        await c.Gov.SetAttendanceAsync(ga.Id, [.. c.P.Select(p => p.Id), c.Supporters[0].Id]);
        await c.Gov.ResolveAsync(ga.Id, new("Wahl", "Wahl der Rechnungsprüfer", 4, 0, 0, null, false), c.Res);
        await c.Gov.SaveMinutesAsync(ga.Id, "Entwurf");

        async Task<List<MinutesPerson>> PresentAsync() => await MinutesPeople.PresentAsync(c.Db, ga, await MinutesPeople.KeptAsync(c.Db, ga.Id, default), default);
        var motions = await c.Db.Motions.Where(x => x.MeetingId == ga.Id).ToListAsync();
        var resolutions = await c.Db.Resolutions.Where(x => x.MeetingId == ga.Id).ToListAsync();
        AssertPdf(MinutesPdf.Render(c.Club, ga, await PresentAsync(), motions, resolutions, new DateOnly(2026, 12, 7)));

        await c.Gov.CloseAsync(ga.Id, "Protokoll der Generalversammlung …");
        await Assert.ThrowsAsync<DomainException>(() => c.Gov.SaveMinutesAsync(ga.Id, "nachträglich"));
        AssertPdf(MinutesPdf.Render(c.Club, ga, await PresentAsync(), motions, resolutions, new DateOnly(2026, 12, 7)));
    }

    private static void AssertPdf(byte[] pdf)
    {
        Assert.True(pdf.Length > 1000);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
    }
}
