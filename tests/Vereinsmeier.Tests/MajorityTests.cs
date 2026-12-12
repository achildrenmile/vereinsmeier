using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class MajorityRuleTests
{
    [Theory]
    [InlineData(2, 1, true)] // exactly two thirds
    [InlineData(20, 10, true)]
    [InlineData(19, 10, false)]
    [InlineData(1, 1, false)]
    [InlineData(1, 0, true)]
    [InlineData(0, 0, false)] // only abstentions
    public void Two_thirds_of_the_valid_votes(int yes, int no, bool adopted) => Assert.Equal(adopted, Majorities.IsQualified(yes, no, 2, 3));

    [Fact]
    public void The_share_is_configurable_and_checked()
    {
        var club = new ClubOptions { Majorities = new() { QualifiedYesParts = 3, QualifiedOfParts = 4 } };
        Resolution New(int yes, int no) => new() { Body = ResolutionBody.GeneralAssembly, Yes = yes, No = no, Outcome = ResolutionOutcome.Adopted };
        var r = New(2, 1);
        Majorities.Apply(r, ResolutionKind.StatuteChange, club);
        Assert.Equal((ResolutionOutcome.Rejected, "3/4"), (r.Outcome, r.RequiredMajority));
        club.Majorities.QualifiedOfParts = 0;
        Assert.Throws<DomainException>(() => Majorities.Apply(New(2, 1), ResolutionKind.StatuteChange, club));
    }
}

/// <summary>ADR 0006: unanimous expulsion, two thirds for statutes and dissolution.</summary>
[Trait("Category", "Integration")]
public class MajorityTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";

    private static Member Officer(int number, string function)
    {
        var m = OnboardingApp.Member(number, "Person", $"Nummer{number}", $"p{number}@example.org");
        m.PraesidiumFunction = function;
        return m;
    }

    private static Resolution Decided(int number, int yes, int no, int abstain, Guid? circular = null) => new()
    {
        Number = number, Date = new(2026, 12, 12), Title = "Ausschluss", Yes = yes, No = no, Abstain = abstain, Outcome = ResolutionOutcome.Adopted, CircularId = circular,
    };

    [Fact]
    public async Task An_expulsion_needs_a_unanimous_resolution_but_arrears_do_not()
    {
        await using var app = new OnboardingApp(pg);
        var (anna, bert) = (OnboardingApp.Member(11, "Anna", "Musterfrau", "anna@example.org"), OnboardingApp.Member(12, "Bert", "Beispiel", "bert@example.org"));
        Member[] officers = [Officer(1, "Präsident"), Officer(2, "Vizepräsident"), Officer(3, "Vizepräsident"), Officer(4, "Vizepräsident")];
        var (against, abstained, tooFew, unanimous) = (Decided(1, 3, 1, 0), Decided(2, 3, 0, 1), Decided(3, 2, 0, 0), Decided(4, 3, 0, 0));
        // Two of four have a conflict: both others are enough.
        var conflicted = Decided(5, 2, 0, 0);
        conflicted.ConflictedMemberIds = [officers[2].Id, officers[3].Id];
        await app.InScopeAsync((_, db) =>
        {
            db.Members.AddRange([anna, bert, .. officers]);
            db.Resolutions.AddRange(against, abstained, tooFew, unanimous, conflicted);
            return db.SaveChangesAsync();
        });
        Task<HttpResponseMessage> Exit(Member m, string reason, Resolution r) => app.SendAsync(HttpMethod.Post, $"/api/members/{m.Id}/exit", P, new { reason, date = "2026-12-12", resolutionId = r.Id });

        Assert.Contains("Ja 3, Nein 1, Enthaltung 0", await OnboardingApp.ErrorAsync(await Exit(anna, "Expelled", against)));
        Assert.Contains("Ja 3, Nein 0, Enthaltung 1", await OnboardingApp.ErrorAsync(await Exit(anna, "Expelled", abstained)));
        Assert.Contains("mindestens 3 Stimmen", await OnboardingApp.ErrorAsync(await Exit(anna, "Expelled", tooFew)));
        Assert.Equal(MemberStatus.Active, await app.InScopeAsync(async (_, db) => (await db.Members.SingleAsync(m => m.Id == anna.Id)).Status));

        (await Exit(anna, "Expelled", unanimous)).EnsureSuccessStatusCode();
        (await Exit(bert, "Arrears", against)).EnsureSuccessStatusCode();
        (await Exit(officers[3], "Expelled", conflicted)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task The_general_assembly_changes_the_statutes_with_two_thirds()
    {
        await using var app = new OnboardingApp(pg);
        var members = Enumerable.Range(1, 8).Select(i => OnboardingApp.Member(i, "Person", $"Nummer{i}", $"p{i}@example.org")).ToList();
        Meeting New(ResolutionBody body) => new()
        {
            Body = body, StartsAt = new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero), Agenda = ["Statuten"], InvitationSentAt = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero), PresentMemberIds = members.Select(m => m.Id).ToList(),
        };
        var (ga, board) = (New(ResolutionBody.GeneralAssembly), New(ResolutionBody.Praesidium));
        members.ForEach(m => m.Type = MemberType.Ordinary);
        members.Take(3).ToList().ForEach(m => m.PraesidiumFunction = "Vizepräsident");
        await app.InScopeAsync((_, db) =>
        {
            db.Members.AddRange(members);
            db.Meetings.AddRange(ga, board);
            return db.SaveChangesAsync();
        });
        Task<HttpResponseMessage> Resolve(Meeting m, string kind, int yes, int no, int abstain, bool? chair = null) => app.SendAsync(HttpMethod.Post, $"/api/meetings/{m.Id}/resolutions", P,
            new { title = $"{kind} {yes}:{no}", text = "", yes, no, abstain, chairVotedYes = chair, requiresAllPraesidium = false, kind });
        async Task<string> OutcomeAsync(string kind, int yes, int no, int abstain, bool? chair = null)
        {
            (await Resolve(ga, kind, yes, no, abstain, chair)).EnsureSuccessStatusCode();
            return await app.InScopeAsync(async (_, db) => (await db.Resolutions.OrderByDescending(r => r.Number).FirstAsync()) is var r ? $"{r.Outcome} {r.CastingVoteUsed} {r.RequiredMajority}" : "");
        }
        Assert.Equal("Adopted False 2/3", await OutcomeAsync("StatuteChange", 4, 2, 2));
        Assert.Equal("Rejected False 2/3", await OutcomeAsync("StatuteChange", 4, 3, 0));
        Assert.Equal("Rejected False 2/3", await OutcomeAsync("Dissolution", 3, 3, 0, true));
        Assert.Equal("Adopted True ", await OutcomeAsync("Ordinary", 3, 3, 0, true));
        Assert.Contains("nur die Generalversammlung", await OnboardingApp.ErrorAsync(await Resolve(board, "StatuteChange", 3, 0, 0)));

        var register = (await app.JsonAsync(HttpMethod.Get, "/api/resolutions/search?body=GeneralAssembly", P)).EnumerateArray().ToList();
        Assert.Equal(4, register.Count);
        Assert.Contains(register, r => r.GetProperty("requirement").GetString() == "Auflösung des Vereins, nötig 2/3 der gültigen Stimmen");
        foreach (var url in new[] { "/api/resolutions/export.pdf", $"/api/meetings/{ga.Id}/minutes.pdf", $"/api/resolutions/{register.First(r => r.GetProperty("title").GetString() == "StatuteChange 4:2").GetProperty("id").GetGuid()}/pdf" })
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(await (await app.SendAsync(HttpMethod.Get, url, P)).Content.ReadAsByteArrayAsync());
            Assert.Contains("Statutenänderung,nötig2/3", string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)).Replace(" ", ""));
        }
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/majorities", "kassier")).StatusCode);
    }
}
