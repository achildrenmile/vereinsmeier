using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

/// <summary>A resolution taken over from the paper archive decides nothing of today, in every module that asks for a resolution.</summary>
[Trait("Category", "Integration")]
public class HistoricResolutionUseTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident,kassier";

    [Fact]
    public async Task A_taken_over_resolution_is_refused_for_endings_write_offs_tasks_and_bookings()
    {
        await using var app = new OnboardingApp(pg);
        var anna = OnboardingApp.Member(11, "Anna", "Musterfrau", "anna@example.org");
        var claim = new FeeClaim { MemberId = anna.Id, Year = 2026, Category = "single", Amount = 30m, DueDate = new(2026, 2, 1), Reference = "MV-2026-0011" };
        var old = new Resolution
        {
            Historic = true, Body = ResolutionBody.Praesidium, Date = new(2019, 5, 1), Number = 1, Title = "Alter Beschluss", Text = Resolution.HistoricText,
            Outcome = ResolutionOutcome.Adopted, MemberIds = [anna.Id], EnteredAt = app.Clock.Now, EnteredBy = "Paula Beispiel",
        };
        await app.InScopeAsync((_, db) =>
        {
            db.AddRange(anna, claim, old);
            return db.SaveChangesAsync();
        });

        async Task RefusedAsync(HttpMethod method, string url, object body) =>
            Assert.Contains("Papierarchiv gilt nicht", await OnboardingApp.ErrorAsync(await app.SendAsync(method, url, P, body)));
        foreach (var reason in new[] { "Expelled", "Arrears", "Voluntary" })
            await RefusedAsync(HttpMethod.Post, $"/api/members/{anna.Id}/exit", new { reason, date = "2026-12-12", resolutionId = old.Id, ground = "Hat nicht bezahlt" });
        await RefusedAsync(HttpMethod.Post, $"/api/fees/claims/{claim.Id}/write-off", new { reason = "Erlass", resolutionId = old.Id });
        await RefusedAsync(HttpMethod.Post, "/api/tasks", new { title = "Kabel kaufen", dueOn = "2026-12-31", resolutionId = old.Id });
        await RefusedAsync(HttpMethod.Put, $"/api/resolutions/{old.Id}/links", new { memberIds = new[] { anna.Id }, cashEntryIds = new[] { Guid.NewGuid() } });

        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(MemberStatus.Active, (await db.Members.SingleAsync(m => m.Id == anna.Id)).Status);
            Assert.Equal(ClaimStatus.Open, (await db.FeeClaims.SingleAsync()).Status);
            Assert.False(await db.Tasks.AnyAsync() || await db.ClaimWriteOffs.AnyAsync() || await db.MembershipEndings.AnyAsync());
        });
        // Nobody is asked whether a task follows from an old decision, and it is not offered where one of today is needed.
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/tasks/questions", P)).EnumerateArray());
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/resolutions", P)).EnumerateArray());
        Assert.Single((await app.JsonAsync(HttpMethod.Get, "/api/resolutions?historic=true", P)).EnumerateArray());
    }
}
