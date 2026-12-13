using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

/// <summary>UC-F-03: a paused member gets no reminders and no termination suggestion; the claim stays open.</summary>
[Trait("Category", "Integration")]
public class DunningPauseTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string Reason = "Ratenzahlung vereinbart";

    private static async Task<Member> SeedAsync(OnboardingApp app)
    {
        var m = OnboardingApp.Member(2, "Anna", "Musterfrau", "anna@example.org");
        await app.InScopeAsync((_, db) =>
        {
            db.Members.Add(m);
            // Due 13 months ago: reminder and termination suggestion are both due.
            db.FeeClaims.Add(new FeeClaim { MemberId = m.Id, Year = 2026, Category = "single", Amount = 30m, DueDate = new(2025, 11, 1), Reference = "MV-2026-0002", NotifiedOn = new(2025, 10, 1) });
            return db.SaveChangesAsync();
        });
        return m;
    }

    private static Task<HttpResponseMessage> PauseAsync(OnboardingApp app, Guid id, object body, string path = "pause", string roles = "kassier") =>
        app.SendAsync(HttpMethod.Post, $"/api/fees/members/{id}/{path}", roles, body);

    private static Task<(int Sent, int Suggested)> DailyAsync(OnboardingApp app) => app.InScopeAsync(async (sp, _) =>
        ((await sp.GetRequiredService<FeeNotifier>().DailyAsync()).Sent,
            (await sp.GetRequiredService<FeeService>().TerminationSuggestionsAsync(DateOnly.FromDateTime(app.Clock.Now.DateTime))).Count));

    [Fact]
    public async Task No_reminder_and_no_suggestion_until_a_person_ends_the_pause()
    {
        await using var app = new OnboardingApp(pg);
        var m = await SeedAsync(app);
        (await PauseAsync(app, m.Id, new { reason = Reason, until = (string?)null })).EnsureSuccessStatusCode();

        var person = Assert.Single((await app.JsonAsync(HttpMethod.Get, "/api/fees/people?year=2026", "kassier")).EnumerateArray());
        Assert.Equal(Reason, person.GetProperty("pause").GetProperty("reason").GetString());
        Assert.Equal((0, 0), await DailyAsync(app));
        Assert.Contains("bereits eine Mahnpause", await OnboardingApp.ErrorAsync(await PauseAsync(app, m.Id, new { reason = "noch einmal" })));

        Assert.Contains("Begründung fehlt", await OnboardingApp.ErrorAsync(await PauseAsync(app, m.Id, new { reason = "" }, "pause/end")));
        Assert.Equal(HttpStatusCode.NoContent, (await PauseAsync(app, m.Id, new { reason = "Rate ausgeblieben" }, "pause/end")).StatusCode);
        Assert.Contains("keine Mahnpause", await OnboardingApp.ErrorAsync(await PauseAsync(app, m.Id, new { reason = "x" }, "pause/end")));
        Assert.Equal((1, 1), await DailyAsync(app));
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(ClaimStatus.Open, (await db.FeeClaims.SingleAsync()).Status);
            var audit = await db.AuditEntries.Where(a => a.Entity == nameof(DunningPause)).ToListAsync();
            Assert.Equal(2, audit.Count);
            Assert.All(audit, a => { Assert.DoesNotContain(Reason, a.Changes); Assert.DoesNotContain("Rate ausgeblieben", a.Changes); });
        });
    }

    [Fact]
    public async Task A_pause_covers_its_last_day_and_is_over_the_day_after()
    {
        await using var app = new OnboardingApp(pg);
        var m = await SeedAsync(app);
        Assert.Contains("Vergangenheit", await OnboardingApp.ErrorAsync(await PauseAsync(app, m.Id, new { reason = Reason, until = "2026-12-11" })));
        (await PauseAsync(app, m.Id, new { reason = Reason, until = "2026-12-12" })).EnsureSuccessStatusCode();
        Assert.Equal((0, 0), await DailyAsync(app));
        app.Clock.Now = app.Clock.Now.AddDays(1);
        Assert.Equal((1, 1), await DailyAsync(app));
        // The earlier pause is over, so a new one is possible.
        (await PauseAsync(app, m.Id, new { reason = Reason })).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("rechnungspruefer")]
    [InlineData("mitglied")]
    public async Task Only_finance_roles_may_pause(string role)
    {
        await using var app = new OnboardingApp(pg);
        var m = await SeedAsync(app);
        Assert.Equal(HttpStatusCode.Forbidden, (await PauseAsync(app, m.Id, new { reason = Reason }, roles: role)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PauseAsync(app, m.Id, new { reason = Reason }, "pause/end", role)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/fees/people?year=2026", role)).StatusCode);
    }

    [Fact]
    public async Task The_export_has_the_pause_and_the_anonymisation_removes_it()
    {
        await using var app = new OnboardingApp(pg);
        var m = await SeedAsync(app);
        (await PauseAsync(app, m.Id, new { reason = Reason })).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (sp, db) =>
        {
            var member = await db.Members.SingleAsync();
            Assert.Contains(Reason, JsonSerializer.Serialize(await sp.GetRequiredService<SelfService>().ExportAsync(member)));
            (member.Status, member.ExitDate) = (MemberStatus.Left, new DateOnly(2020, 1, 1));
            (await db.FeeClaims.SingleAsync()).Status = ClaimStatus.Paid;
            await db.SaveChangesAsync();
            await sp.GetRequiredService<RetentionService>().RunAsync();
            Assert.Equal(0, await db.DunningPauses.CountAsync());
        });
    }
}
