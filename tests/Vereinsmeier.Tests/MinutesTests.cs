using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Tests;

/// <summary>UC-B-01, UC-B-04: what is possible before a meeting begins, and what closed minutes keep. Today is 12 December 2026, 10:00 in Vienna.</summary>
[Trait("Category", "Integration")]
public class MinutesTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post, Put = HttpMethod.Put;

    private static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();

    private static async Task<List<Member>> PraesidiumAsync(OnboardingApp app)
    {
        string[] functions = ["Präsident", "Vizepräsident", "Kassier", "Schriftführer"];
        string[] names = ["Paula Planer", "Viktor Vize", "Karla Kassa", "Sepp Schrift"];
        var list = functions.Zip(names, (f, n) =>
        {
            var m = OnboardingApp.Member(Array.IndexOf(functions, f) + 2, n.Split(' ')[0], n.Split(' ')[1], $"{n.Split(' ')[0].ToLowerInvariant()}@example.org");
            (m.PraesidiumFunction, m.Type) = (f, MemberType.Ordinary);
            return m;
        }).ToList();
        await app.InScopeAsync((_, db) => { db.Members.AddRange(list); return db.SaveChangesAsync(); });
        return list;
    }

    private static async Task<Guid> InvitedAsync(OnboardingApp app, string body = "Praesidium", int days = 3)
    {
        var id = Id(await app.JsonAsync(Post, "/api/meetings", P, new { body, startsAt = app.Clock.Now.AddDays(days), location = "Vereinsheim", onlineLink = (string?)null, agenda = new[] { "Allfälliges" } }));
        await app.JsonAsync(Post, $"/api/meetings/{id}/invite", P);
        return id;
    }

    private static object Vote(int yes, params Guid[] conflicted) => new
    {
        title = "Vertrag", text = "", yes, no = 0, abstain = 0, chairVotedYes = (bool?)null, requiresAllPraesidium = false, conflictedMemberIds = conflicted,
    };

    private static async Task<(string[] People, string[] Conflicted)> NamedAsync(OnboardingApp app, Guid meeting)
    {
        var d = await app.JsonAsync(Get, $"/api/meetings/{meeting}/detail", P);
        return (d.GetProperty("present").EnumerateArray().Select(p => $"{p.GetProperty("name").GetString()!.Trim()} ({p.GetProperty("function").GetString() ?? "-"})").ToArray(),
            d.GetProperty("resolutions").EnumerateArray().SelectMany(r => r.GetProperty("conflicted").EnumerateArray()).Select(c => c.GetProperty("label").GetString()!.Trim()).ToArray());
    }

    /// <summary>The text of the PDF, from the same data as the endpoint.</summary>
    private static Task<string> PdfTextAsync(OnboardingApp app, Guid meeting) => app.InScopeAsync(async (_, db) =>
    {
        var m = await db.Meetings.SingleAsync(x => x.Id == meeting);
        return MinutesPdf.PlainText(new ClubOptions { Name = "Musterverein" }, m, await MinutesPeople.PresentAsync(db, m, await MinutesPeople.KeptAsync(db, meeting, default), default),
            [], await db.Resolutions.Where(r => r.MeetingId == meeting).ToListAsync(), new(2026, 12, 15));
    });

    private static Task RenameAsync(OnboardingApp app, Guid member, string last, string? function) => app.InScopeAsync(async (_, db) =>
    {
        var m = await db.Members.SingleAsync(x => x.Id == member);
        (m.LastName, m.PraesidiumFunction) = (last, function);
        await db.SaveChangesAsync();
    });

    [Theory]
    [InlineData("Praesidium", 3)]
    [InlineData("GeneralAssembly", 20)]
    public async Task Attendance_resolutions_and_closing_wait_for_the_start(string body, int days)
    {
        await using var app = new OnboardingApp(pg);
        var people = await PraesidiumAsync(app);
        var present = people.Select(p => p.Id).ToArray();
        var id = await InvitedAsync(app, body, days);
        var start = app.Clock.Now.AddDays(days);
        var url = $"/api/meetings/{id}";

        // Preparing the meeting stays possible.
        await app.JsonAsync(Put, $"{url}/minutes", P, new { minutes = "Vorbereiteter Text" });
        if (body == "GeneralAssembly") await app.JsonAsync(Post, $"{url}/motions", P, new { memberId = people[0].Id, title = "Antrag", text = "Text" });

        async Task RefusedAsync(HttpMethod method, string path, object input)
        {
            var res = await app.SendAsync(method, url + path, P, input);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
            Assert.Contains($"erst ab dem Beginn der Sitzung möglich ({ClubTime.Text(start)})", await OnboardingApp.ErrorAsync(res));
        }
        foreach (var now in new[] { app.Clock.Now, start.AddSeconds(-1) })
        {
            app.Clock.Now = now;
            await RefusedAsync(Put, "/attendance", present);
            await RefusedAsync(Post, "/resolutions", Vote(4));
            await RefusedAsync(Post, "/close", new { minutes = "Zu früh" });
        }

        app.Clock.Now = start;
        await app.JsonAsync(Put, $"{url}/attendance", P, present);
        await app.JsonAsync(Post, $"{url}/resolutions", P, Vote(4));
        await app.JsonAsync(Post, $"{url}/close", P, new { minutes = "Fertig" });
    }

    [Fact]
    public async Task Resolutions_without_a_meeting_and_circular_ones_do_not_wait_for_a_planned_meeting()
    {
        await using var app = new OnboardingApp(pg);
        var people = await PraesidiumAsync(app);
        await InvitedAsync(app);
        await app.JsonAsync(Post, "/api/resolutions", P, new { body = "Praesidium", title = "Ankauf", text = "", yes = 3, no = 0, abstain = 0, reason = "keine Sitzung nötig" });
        await app.InScopeAsync(async (sp, db) =>
        {
            var (gov, res) = (sp.GetRequiredService<GovernanceService>(), sp.GetRequiredService<ResolutionService>());
            var circular = await gov.StartCircularAsync(new("Umlauf", "Text", app.Clock.Now.AddDays(1)), people[0].Id, "paula", res);
            foreach (var p in people) await gov.VoteCircularAsync(circular.Id, p.Id, VoteChoice.Yes, p.FirstName, res);
            Assert.Equal(CircularStatus.Decided, (await db.CircularResolutions.SingleAsync()).Status);
            Assert.All(await db.Resolutions.ToListAsync(), r => Assert.Null(r.MeetingId));
        });
    }

    [Fact]
    public async Task Closed_minutes_keep_names_and_functions_and_open_ones_follow_the_member_record()
    {
        await using var app = new OnboardingApp(pg);
        var people = await PraesidiumAsync(app);
        var (paula, karla) = (people[0].Id, people[2].Id);
        var id = await InvitedAsync(app);
        app.Clock.Now = app.Clock.Now.AddDays(3);
        // Karla is only named because of her conflict of interest.
        await app.JsonAsync(Put, $"/api/meetings/{id}/attendance", P, new[] { paula, people[1].Id, people[3].Id });
        await app.JsonAsync(Post, $"/api/meetings/{id}/resolutions", P, Vote(3, karla));

        await RenameAsync(app, paula, "Vorher", "Präsident");
        var (present, conflicted) = await NamedAsync(app, id);
        Assert.Equal(["Paula Vorher (Präsident)", "Viktor Vize (Vizepräsident)", "Sepp Schrift (Schriftführer)"], present);
        Assert.Equal(["Karla Kassa"], conflicted);
        Assert.False(await app.InScopeAsync((_, db) => db.MeetingPersons.AnyAsync()));

        await app.JsonAsync(Post, $"/api/meetings/{id}/close", P, new { minutes = "Fertig" });
        await RenameAsync(app, paula, "Nachher", null);
        await RenameAsync(app, karla, "Neu", null);
        var kept = await NamedAsync(app, id);
        Assert.Equal(present, kept.People);
        Assert.Equal(conflicted, kept.Conflicted);
        var text = await PdfTextAsync(app, id);
        Assert.Contains("Paula Vorher", text);
        Assert.Contains("Präsident", text);
        Assert.DoesNotContain("Nachher", text);
        Assert.Equal("application/pdf", (await app.SendAsync(Get, $"/api/meetings/{id}/minutes.pdf", P)).Content.Headers.ContentType?.MediaType);

        // The audit log can never be cleaned, so it records the rows without the values.
        await app.InScopeAsync(async (_, db) =>
        {
            var entries = await db.AuditEntries.Where(a => a.Entity == nameof(MeetingPerson)).ToListAsync();
            Assert.Equal(4, entries.Count);
            Assert.All(entries, e => { Assert.Contains("redacted", e.Changes); Assert.DoesNotContain("Vorher", e.Changes); Assert.DoesNotContain("räsident", e.Changes); });
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }

    [Fact]
    public async Task Minutes_closed_before_names_were_stored_keep_reading_the_member_record()
    {
        await using var app = new OnboardingApp(pg);
        var people = await PraesidiumAsync(app);
        var old = new Meeting { Body = ResolutionBody.Praesidium, StartsAt = app.Clock.Now.AddMonths(-1), ClosedAt = app.Clock.Now.AddMonths(-1), Minutes = "Alt", PresentMemberIds = [people[0].Id] };
        await app.InScopeAsync((_, db) => { db.Meetings.Add(old); return db.SaveChangesAsync(); });
        await RenameAsync(app, people[0].Id, "Nachher", "Obfrau");
        Assert.Equal(["Paula Nachher (Obfrau)"], (await NamedAsync(app, old.Id)).People);
        Assert.False(await app.InScopeAsync((_, db) => db.MeetingPersons.AnyAsync()));
    }

    [Fact]
    public async Task An_erasure_removes_the_name_from_closed_minutes_and_the_export_shows_it_before()
    {
        await using var app = new OnboardingApp(pg);
        var people = await PraesidiumAsync(app);
        var paula = people[0].Id;
        var id = await InvitedAsync(app);
        app.Clock.Now = app.Clock.Now.AddDays(3);
        await app.JsonAsync(Put, $"/api/meetings/{id}/attendance", P, people.Select(p => p.Id));
        await app.JsonAsync(Post, $"/api/meetings/{id}/close", P, new { minutes = "Fertig" });
        await app.InScopeAsync(async (_, db) =>
        {
            var m = await db.Members.SingleAsync(x => x.Id == paula);
            (m.LastName, m.PraesidiumFunction, m.Status, m.ExitDate) = ("Nachher", null, MemberStatus.Left, new DateOnly(2026, 12, 15));
            await db.SaveChangesAsync();
        });

        var export = JsonSerializer.SerializeToElement(await app.InScopeAsync(async (sp, db) =>
            await sp.GetRequiredService<SelfService>().ExportAsync(await db.Members.SingleAsync(m => m.Id == paula))), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var named = Assert.Single(export.GetProperty("further").GetProperty("namedInMinutes").EnumerateArray());
        Assert.Equal((id, "Paula Planer", "Präsident"), (named.GetProperty("meetingId").GetGuid(), named.GetProperty("name").GetString(), named.GetProperty("function").GetString()));

        var request = Id(await app.JsonAsync(Post, "/api/privacy/requests", P, new { kind = "Erasure", receivedOn = "2026-12-15", memberId = paula }));
        await app.JsonAsync(Post, $"/api/privacy/requests/{request}/identity", P, new { method = "Rückfrage" });
        var answer = (await app.JsonAsync(Post, $"/api/privacy/requests/{request}/erasure", P, new { member = true })).GetProperty("answerText").GetString();
        Assert.Contains("Anwesenheitslisten abgeschlossener Protokolle", answer);

        Assert.Contains("Anonymisiert (-)", (await NamedAsync(app, id)).People);
        Assert.DoesNotContain("Planer", await PdfTextAsync(app, id));
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(4, await db.MeetingPersons.CountAsync());
            Assert.False(await db.MeetingPersons.AnyAsync(p => p.MemberId == paula && (p.Name != "Anonymisiert" || p.Function != null)));
            Assert.Contains(await db.AuditEntries.Where(a => a.Entity == nameof(MeetingPerson)).ToListAsync(), a => a.Action == "Anonymised");
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }

    [Fact]
    public async Task Closing_during_an_erasure_does_not_bring_the_name_back()
    {
        await using var app = new OnboardingApp(pg);
        var people = await PraesidiumAsync(app);
        var paula = people[0].Id;
        var meeting = new Meeting { Body = ResolutionBody.Praesidium, StartsAt = app.Clock.Now, PresentMemberIds = [paula] };
        await app.InScopeAsync(async (_, db) =>
        {
            db.Meetings.Add(meeting);
            var m = await db.Members.SingleAsync(x => x.Id == paula);
            (m.Status, m.ExitDate) = (MemberStatus.Left, new DateOnly(2026, 12, 12));
            await db.SaveChangesAsync();
        });

        Task<HttpResponseMessage>? closing = null;
        await app.InScopeAsync(async (sp, db) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await TakeoverModel.LockAsync(db, default);
            closing = app.SendAsync(Post, $"/api/meetings/{meeting.Id}/close", P, new { minutes = "Fertig" });
            await Task.WhenAny(closing, Task.Delay(1000));
            Assert.False(closing.IsCompleted);
            await sp.GetRequiredService<RetentionService>().AnonymiseNowAsync(paula);
            await tx.CommitAsync();
        });
        Assert.Equal(HttpStatusCode.OK, (await closing!).StatusCode);
        Assert.Equal("Anonymisiert", (await app.InScopeAsync((_, db) => db.MeetingPersons.SingleAsync())).Name.Trim());
    }
}
