using System.Net;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

/// <summary>UC-M-05: the list names the member; it only suggests.</summary>
[Trait("Category", "Integration")]
public class TerminationListTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string Url = "/api/fees/termination-suggestions";

    private static async Task<Member> SeedAsync(OnboardingApp app, DateOnly due, MemberStatus status = MemberStatus.Active)
    {
        var m = OnboardingApp.Member(2, "Anna", "Musterfrau", "anna@example.org", status);
        await app.InScopeAsync((_, db) =>
        {
            db.Members.Add(m);
            db.FeeClaims.Add(new FeeClaim { MemberId = m.Id, Year = 2026, Category = "single", Amount = 30m, PaidAmount = 10m, DueDate = due, Reference = "MV-2026-0002", NotifiedOn = due });
            return db.SaveChangesAsync();
        });
        return m;
    }

    [Fact]
    public async Task The_entry_has_name_number_and_open_amount()
    {
        await using var app = new OnboardingApp(pg);
        var m = await SeedAsync(app, new(2026, 10, 11));
        var entry = Assert.Single((await app.JsonAsync(HttpMethod.Get, Url, "kassier")).EnumerateArray());
        Assert.Equal((m.Id, "Anna Musterfrau", 2, 20m), (entry.GetProperty("memberId").GetGuid(), entry.GetProperty("name").GetString(),
            entry.GetProperty("number").GetInt32(), entry.GetProperty("outstanding").GetDecimal()));
        Assert.Equal(MemberStatus.Active, await app.InScopeAsync(async (_, db) => (await db.Members.FindAsync(m.Id))!.Status));
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, Url, "mitglied")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, Url, "rechnungspruefer")).StatusCode);
    }

    [Fact]
    public async Task Exactly_two_months_after_the_due_date_nobody_is_listed()
    {
        await using var app = new OnboardingApp(pg);
        await SeedAsync(app, new(2026, 10, 12));
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, Url, "kassier")).EnumerateArray());
        app.Clock.Now = app.Clock.Now.AddDays(1);
        Assert.Single((await app.JsonAsync(HttpMethod.Get, Url, "kassier")).EnumerateArray());
    }
}
