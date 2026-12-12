using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public sealed class FakeMail : IMailSender
{
    public List<(string To, string Subject, string Body)> Sent { get; } = [];
    public Task SendAsync(string to, string subject, string body, IEnumerable<(string Name, byte[] Content, string ContentType)>? attachments = null,
        string? inReplyTo = null, CancellationToken ct = default)
    {
        Sent.Add((to, subject, body));
        return Task.CompletedTask;
    }
}

[Trait("Category", "Integration")]
public class GovernanceTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly ClubOptions Club = new() { Name = "Musterverein", Iban = "AT611904300234573201" };

    private sealed record Ctx(VereinsDb Db, FixedClock Clock, FakeMail Mail, GovernanceService Gov, ResolutionService Res, List<Member> Praesidium, List<Member> Supporters);

    private async Task<Ctx> SetupAsync()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "g" + Guid.NewGuid().ToString("N") };
        var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(csb.ConnectionString).UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(new SystemActor(), clock)).Options);
        await db.Database.EnsureCreatedAsync();

        string[] functions = ["Präsident", "1. Vizepräsident", "2. Vizepräsident", "3. Vizepräsident"];
        var praesidium = functions.Select((f, i) => new Member
        {
            Number = i + 1, FirstName = "P" + i, LastName = "Test", Email = $"p{i}@example.org",
            Status = MemberStatus.Active, Type = MemberType.Ordinary, PraesidiumFunction = f,
        }).ToList();
        var supporters = Enumerable.Range(0, 3).Select(i => new Member
        {
            Number = 10 + i, FirstName = "F" + i, LastName = "Test", Email = $"f{i}@example.org",
            Status = MemberStatus.Active, Type = MemberType.Supporting,
        }).ToList();
        db.Members.AddRange(praesidium);
        db.Members.AddRange(supporters);
        db.Members.Add(new Member { FirstName = "Ex", LastName = "Test", Email = "ex@example.org", Status = MemberStatus.Left });
        await db.SaveChangesAsync();

        var mail = new FakeMail();
        var gov = new GovernanceService(db, clock, Options.Create(Club), mail, NullLogger<GovernanceService>.Instance);
        return new Ctx(db, clock, mail, gov, new ResolutionService(db, clock), praesidium, supporters);
    }

    [Fact]
    public async Task General_assembly_invites_everyone_active_with_notice_period_and_motion_deadline()
    {
        var c = await SetupAsync();
        var tooSoon = await c.Gov.CreateAsync(new(ResolutionBody.GeneralAssembly, new DateTimeOffset(2026, 12, 20, 18, 0, 0, TimeSpan.Zero), "Klubheim", null, ["Bericht"]));
        await Assert.ThrowsAsync<DomainException>(() => c.Gov.InviteAsync(tooSoon.Id));

        // 2027-01-22 19:00 Vienna = 18:00 UTC
        var ga = await c.Gov.CreateAsync(new(ResolutionBody.GeneralAssembly, new DateTimeOffset(2027, 1, 22, 18, 0, 0, TimeSpan.Zero), null, "https://meet.example/ga",
            ["Bericht des Präsidiums", "Wahl der Rechnungsprüfer"]));
        await c.Gov.InviteAsync(ga.Id);

        Assert.Equal(7, c.Mail.Sent.Count);
        Assert.DoesNotContain(c.Mail.Sent, m => m.To == "ex@example.org");
        var body = c.Mail.Sent[0].Body;
        Assert.Contains("Freitag, 22.01.2027, 19:00 Uhr", body);
        Assert.Contains("2. Wahl der Rechnungsprüfer", body);
        Assert.Contains("bis spätestens 19.01.2027", body);
        Assert.Equal(7, await c.Db.SentMails.CountAsync());
        await Assert.ThrowsAsync<DomainException>(() => c.Gov.InviteAsync(ga.Id));

        c.Clock.Now = new DateTimeOffset(2027, 1, 19, 22, 30, 0, TimeSpan.Zero); // 23:30 Vienna, still the 19th
        await c.Gov.SubmitMotionAsync(ga.Id, c.Supporters[0].Id, "Familienbeitrag senken", "…");
        c.Clock.Now = new DateTimeOffset(2027, 1, 19, 23, 30, 0, TimeSpan.Zero); // 00:30 on the 20th
        await Assert.ThrowsAsync<DomainException>(() => c.Gov.SubmitMotionAsync(ga.Id, null, "Zu spät", ""));
    }

    [Fact]
    public async Task Praesidium_needs_invitation_and_quorum_and_unanimity_for_own_business()
    {
        var c = await SetupAsync();
        var m = await c.Gov.CreateAsync(new(ResolutionBody.Praesidium, new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero), "Klubheim", null, ["Aufnahmen"]));
        var three = c.Praesidium.Take(3).Select(p => p.Id).ToList();
        c.Clock.Now = m.StartsAt;
        await c.Gov.SetAttendanceAsync(m.Id, three);
        var input = new MeetingResolutionInput("Aufnahme Fördermitglieder", "", 3, 0, 0, null, false);

        await Assert.ThrowsAsync<DomainException>(() => c.Gov.ResolveAsync(m.Id, input, c.Res)); // not invited yet
        await c.Gov.InviteAsync(m.Id);
        Assert.Equal(4, c.Mail.Sent.Count);

        var r = await c.Gov.ResolveAsync(m.Id, input, c.Res);
        Assert.Equal(ResolutionOutcome.Adopted, r.Outcome);
        Assert.Equal(m.Id, r.MeetingId);

        await Assert.ThrowsAsync<DomainException>(() => c.Gov.ResolveAsync(m.Id, input with { Yes = 4 }, c.Res)); // more votes than present
        await Assert.ThrowsAsync<DomainException>(() =>
            c.Gov.ResolveAsync(m.Id, input with { Title = "Vertrag mit Präsidiumsmitglied", RequiresAllPraesidium = true }, c.Res));

        await c.Gov.SetAttendanceAsync(m.Id, three.Take(2).ToList());
        await Assert.ThrowsAsync<DomainException>(() => c.Gov.ResolveAsync(m.Id, input with { Yes = 2 }, c.Res)); // no quorum
        await Assert.ThrowsAsync<DomainException>(() => c.Gov.SetAttendanceAsync(m.Id, [c.Supporters[0].Id])); // not invited

        await c.Gov.CloseAsync(m.Id, "Protokoll …");
        await Assert.ThrowsAsync<DomainException>(() => c.Gov.ResolveAsync(m.Id, input, c.Res));
    }

    [Fact]
    public async Task Only_ordinary_members_vote_in_the_general_assembly()
    {
        var c = await SetupAsync();
        var ga = await c.Gov.CreateAsync(new(ResolutionBody.GeneralAssembly, new DateTimeOffset(2027, 2, 1, 18, 0, 0, TimeSpan.Zero), "Klubheim", null, ["Wahl"]));
        await c.Gov.InviteAsync(ga.Id);
        c.Clock.Now = ga.StartsAt;
        await c.Gov.SetAttendanceAsync(ga.Id, [.. c.Praesidium.Select(p => p.Id), .. c.Supporters.Select(s => s.Id)]);
        await Assert.ThrowsAsync<DomainException>(() => c.Gov.ResolveAsync(ga.Id, new("Wahl", "", 5, 0, 0, null, false), c.Res));
        var r = await c.Gov.ResolveAsync(ga.Id, new("Wahl Rechnungsprüfer", "", 4, 0, 0, null, false), c.Res);
        Assert.StartsWith("GV-2027-", r.Label);
    }
}
