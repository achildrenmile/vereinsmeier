using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>UC-B-02, ADR 0006: date, number and casting vote of a resolution. Today is 12 December 2026, 10:00 in Vienna.</summary>
[Trait("Category", "Integration")]
public class MeetingResolutionTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post;

    private sealed record Ctx(OnboardingApp App, List<Member> Board, Meeting Meeting)
    {
        public Task<HttpResponseMessage> ResolveAsync(int yes, int no = 0, bool? chair = null, Guid[]? conflicted = null, string kind = "Ordinary", string title = "Ankauf") =>
            App.SendAsync(Post, $"/api/meetings/{Meeting.Id}/resolutions", P, new { title, text = "", yes, no, abstain = 0, chairVotedYes = chair, requiresAllPraesidium = false, conflictedMemberIds = conflicted ?? [], kind });
        public Task<Resolution> LastAsync() => App.InScopeAsync((_, db) => db.Resolutions.AsNoTracking().OrderByDescending(r => r.EnteredAt).ThenByDescending(r => r.Number).FirstAsync());
    }

    private static async Task<Ctx> SetupAsync(OnboardingApp app, DateTimeOffset startsAt, ResolutionBody body = ResolutionBody.Praesidium, int[]? absent = null, params string[] functions)
    {
        if (functions.Length == 0) functions = ["Präsident", "Vizepräsident", "Kassier", "Schriftführer"];
        var board = functions.Select((f, i) =>
        {
            var m = OnboardingApp.Member(i + 1, "Person", $"Nummer{i + 1}", $"p{i + 1}@example.org");
            (m.PraesidiumFunction, m.Type, m.EntryDate) = (f, MemberType.Ordinary, new(2020, 1, 1));
            return m;
        }).ToList();
        var meeting = new Meeting
        {
            Body = body, StartsAt = startsAt, Agenda = ["Allfälliges"], InvitationSentAt = startsAt.AddDays(-30),
            InvitedMemberIds = board.Select(b => b.Id).ToList(), PresentMemberIds = board.Where((_, i) => absent?.Contains(i) != true).Select(b => b.Id).ToList(),
        };
        await app.InScopeAsync((_, db) => { db.Members.AddRange(board); db.Meetings.Add(meeting); return db.SaveChangesAsync(); });
        return new(app, board, meeting);
    }

    [Fact]
    public async Task A_resolution_written_down_after_New_Year_belongs_to_the_day_and_year_of_the_meeting()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app, new(2026, 12, 30, 23, 30, 0, TimeSpan.Zero)); // 31 December, 00:30 in Vienna
        app.Clock.Now = new(2027, 1, 2, 9, 0, 0, TimeSpan.Zero);
        await app.JsonAsync(Post, "/api/resolutions", P, new { body = "Praesidium", title = "Neues Jahr", text = "", yes = 3, no = 0, abstain = 0, reason = "keine Sitzung nötig" });
        (await c.ResolveAsync(3, title: "Altes Jahr")).EnsureSuccessStatusCode();

        await app.InScopeAsync(async (_, db) =>
        {
            var list = await db.Resolutions.OrderBy(r => r.Date).ToListAsync();
            Assert.Equal(["P-2026-001", "P-2027-001"], list.Select(r => r.Label));
            Assert.Equal(new DateOnly(2026, 12, 31), list[0].Date);
            Assert.Equal(new DateOnly(2027, 1, 2), list[0].EnteredLaterOn);
            Assert.Equal(c.Meeting.Id, list[0].MeetingId);
            Assert.Equal(new DateOnly(2027, 1, 2), list[1].Date);
            Assert.Null(list[1].EnteredLaterOn);
        });
        var item = (await app.JsonAsync(Get, "/api/resolutions/search?q=Altes", P))[0];
        Assert.Equal("2027-01-02", item.GetProperty("enteredLaterOn").GetString());
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(await (await app.SendAsync(Get, $"/api/resolutions/{item.GetProperty("id").GetGuid()}/pdf", P)).Content.ReadAsByteArrayAsync());
        Assert.Contains("Eingetragen02.01.2027", string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)).Replace(" ", ""));
    }

    [Fact]
    public async Task The_report_of_new_statutes_counts_from_the_assembly()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app, new(2026, 12, 1, 17, 0, 0, TimeSpan.Zero), ResolutionBody.GeneralAssembly);
        (await c.ResolveAsync(4, kind: "StatuteChange")).EnsureSuccessStatusCode();
        var (late, report) = await app.InScopeAsync(async (_, db) => (await db.Resolutions.SingleAsync(), await db.AuthorityReports.SingleAsync()));
        Assert.Equal(new DateOnly(2026, 12, 1), late.Date);
        Assert.Equal(new DateOnly(2026, 12, 1), report.EventOn);
    }

    [Fact]
    public async Task Resolutions_entered_at_once_get_different_numbers()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app, new(2026, 12, 10, 17, 0, 0, TimeSpan.Zero));
        // One of the meeting two days ago and one of today share the series of the year.
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => i % 2 == 0 ? c.ResolveAsync(3)
            : app.SendAsync(Post, "/api/resolutions", P, new { body = "Praesidium", title = "Heute", text = "", yes = 3, no = 0, abstain = 0, reason = "keine Sitzung nötig" })));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(Enumerable.Range(1, 6), await app.InScopeAsync((_, db) => db.Resolutions.Select(r => r.Number).OrderBy(n => n).ToListAsync()));
    }

    [Fact]
    public async Task The_chair_decides_a_tie_only_if_present_and_without_a_conflict()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app, new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero));
        Assert.Contains("befangen", await OnboardingApp.ErrorAsync(await c.ResolveAsync(1, 1, true, [c.Board[0].Id])));
        (await c.ResolveAsync(2, 2, true)).EnsureSuccessStatusCode();
        Assert.Equal((ResolutionOutcome.Adopted, true), ((await c.LastAsync()).Outcome, (await c.LastAsync()).CastingVoteUsed));

        await app.InScopeAsync((_, db) => db.Meetings.ExecuteUpdateAsync(s => s.SetProperty(m => m.PresentMemberIds, c.Board.Skip(1).Select(b => b.Id).ToList())));
        Assert.Contains("nicht als anwesend", await OnboardingApp.ErrorAsync(await c.ResolveAsync(1, 1, true)));
        Assert.Equal(1, await app.InScopeAsync((_, db) => db.Resolutions.CountAsync()));
        // Without the casting vote the tie is a rejection.
        (await c.ResolveAsync(1, 1)).EnsureSuccessStatusCode();
        Assert.Equal(1, await app.InScopeAsync((_, db) => db.Resolutions.CountAsync(r => r.Outcome == ResolutionOutcome.Rejected && !r.CastingVoteUsed)));
    }

    [Theory]
    [InlineData("Vizepräsident", "hatte niemand die Funktion")]
    [InlineData("Präsident", "wessen Stimme entscheidet")]
    public async Task Nobody_or_two_people_with_the_function_decide_no_tie(string first, string error)
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app, new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero), ResolutionBody.GeneralAssembly, null, first, first, "Kassier", "Beirat");
        Assert.Contains(error, await OnboardingApp.ErrorAsync(await c.ResolveAsync(2, 2, true)));
        Assert.Contains(error, await OnboardingApp.ErrorAsync(await app.SendAsync(Post, "/api/resolutions", P,
            new { body = "Praesidium", title = "Patt", text = "", yes = 2, no = 2, abstain = 0, chairVotedYes = true, reason = "keine Sitzung nötig" })));
        Assert.Equal(0, await app.InScopeAsync((_, db) => db.Resolutions.CountAsync()));
        Assert.Equal(first == "Präsident" ? 2 : 0, (await app.JsonAsync(Get, $"/api/meetings/{c.Meeting.Id}/detail", P)).GetProperty("chairs").GetArrayLength());
    }

    [Fact]
    public async Task Without_a_meeting_there_are_not_more_votes_than_members_of_the_Praesidium()
    {
        await using var app = new OnboardingApp(pg);
        await SetupAsync(app, new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero));
        Task<HttpResponseMessage> Direct(int yes, int no) => app.SendAsync(Post, "/api/resolutions", P, new { body = "Praesidium", title = "Ankauf", text = "", yes, no, abstain = 0, reason = "keine Sitzung nötig" });
        Assert.Contains("Mehr Stimmen als Mitglieder des Präsidiums (4)", await OnboardingApp.ErrorAsync(await Direct(4, 1)));
        Assert.Contains("Mehr Stimmen", await OnboardingApp.ErrorAsync(await Direct(int.MaxValue, int.MaxValue)));
        (await Direct(3, 1)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task The_attendance_list_offers_only_the_Praesidium_and_a_motion_needs_a_known_member()
    {
        await using var app = new OnboardingApp(pg);
        var c = await SetupAsync(app, new(2026, 12, 12, 8, 0, 0, TimeSpan.Zero));
        var ga = new Meeting { Body = ResolutionBody.GeneralAssembly, StartsAt = app.Clock.Now.AddDays(40), Agenda = ["Wahl"] };
        var (anna, gone) = (OnboardingApp.Member(20, "Anna", "Musterfrau", "anna@example.org"), OnboardingApp.Member(21, "Gerda", "Gegangen", "gerda@example.org", MemberStatus.Left));
        await app.InScopeAsync((_, db) => { db.AddRange(anna, gone, ga); return db.SaveChangesAsync(); });

        async Task<List<Guid>> InviteesAsync(Guid id) => (await app.JsonAsync(Get, $"/api/meetings/{id}/detail", P)).GetProperty("invitees").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
        Assert.Equal(c.Board.Select(b => b.Id).Order(), (await InviteesAsync(c.Meeting.Id)).Order());
        Assert.Equal(c.Board.Select(b => b.Id).Append(anna.Id).Order(), (await InviteesAsync(ga.Id)).Order());

        Task<HttpResponseMessage> Motion(Guid? member) => app.SendAsync(Post, $"/api/meetings/{ga.Id}/motions", P, new { memberId = member, title = "Antrag", text = "Text" });
        foreach (var unknown in new[] { Guid.NewGuid(), gone.Id }) Assert.Contains("gibt es nicht", await OnboardingApp.ErrorAsync(await Motion(unknown)));
        (await Motion(anna.Id)).EnsureSuccessStatusCode();
        (await Motion(null)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Late_entries_from_before_do_not_count_as_a_second_assembly()
    {
        await using var app = new OnboardingApp(pg);
        var meeting = new Meeting { Body = ResolutionBody.GeneralAssembly, StartsAt = new(2026, 5, 4, 16, 0, 0, TimeSpan.Zero), ClosedAt = new(2026, 5, 6, 16, 0, 0, TimeSpan.Zero) };
        var days = await app.InScopeAsync(async (sp, db) =>
        {
            db.Meetings.Add(meeting);
            db.Resolutions.Add(new() { Body = ResolutionBody.GeneralAssembly, Number = 1, Date = new(2026, 5, 6), MeetingId = meeting.Id, Title = "Entlastung", Outcome = ResolutionOutcome.Adopted });
            await db.SaveChangesAsync();
            return await sp.GetRequiredService<Vereinsmeier.Api.Auditors.AuditorDirectory>().AssembliesAsync();
        });
        Assert.Equal([new DateOnly(2026, 5, 4)], days);
    }
}
