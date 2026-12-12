using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

/// <summary>UC-F-03: the Präsidium gives up the open rest of a claim.</summary>
[Trait("Category", "Integration")]
public class ClaimWriteOffTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string Reason = "Sozialer Härtefall";

    private static async Task<(Member Member, FeeClaim Claim)> SeedAsync(OnboardingApp app)
    {
        var m = OnboardingApp.Member(2, "Anna", "Musterfrau", "anna@example.org");
        var claim = new FeeClaim { MemberId = m.Id, Year = 2026, Category = "single", Amount = 30m, PaidAmount = 10m, DueDate = new(2025, 11, 1), Reference = "MV-2026-0002", NotifiedOn = new(2025, 10, 1) };
        await app.InScopeAsync((_, db) =>
        {
            db.Members.Add(m);
            db.FeeClaims.Add(claim);
            db.CashAccounts.Add(new CashAccount { Name = "Bank", Kind = AccountKind.Bank, IsMainBank = true, OpeningDate = new(2026, 1, 1) });
            return db.SaveChangesAsync();
        });
        return (m, claim);
    }

    private static Task<HttpResponseMessage> WriteOffAsync(OnboardingApp app, Guid claim, string? reason = Reason, Guid? resolutionId = null, string roles = "vizepraesident,kassier") =>
        app.SendAsync(HttpMethod.Post, $"/api/fees/claims/{claim}/write-off", roles, new { reason, resolutionId });

    private static BankTransaction Credit(string id, decimal amount, string text) =>
        new() { ExternalId = id, BookingDate = new(2026, 12, 12), Amount = amount, CounterpartyName = "Anna Musterfrau", RemittanceInfo = text };

    [Fact]
    public async Task Only_the_rest_is_given_up_and_nothing_is_deleted()
    {
        await using var app = new OnboardingApp(pg);
        var (m, claim) = await SeedAsync(app);
        Assert.Contains("Begründung fehlt", await OnboardingApp.ErrorAsync(await WriteOffAsync(app, claim.Id, " ")));
        Assert.Equal(HttpStatusCode.NoContent, (await WriteOffAsync(app, claim.Id)).StatusCode);
        Assert.Contains("Nur eine offene Forderung", await OnboardingApp.ErrorAsync(await WriteOffAsync(app, claim.Id)));

        await app.InScopeAsync(async (sp, db) =>
        {
            var c = await db.FeeClaims.SingleAsync();
            Assert.Equal((ClaimStatus.Cancelled, 30m, 10m, 0m), (c.Status, c.Amount, c.PaidAmount, c.Outstanding));
            Assert.Equal(20m, (await db.ClaimWriteOffs.SingleAsync()).Amount);
            Assert.Equal(0, (await sp.GetRequiredService<FeeNotifier>().DailyAsync()).Sent);
            Assert.Empty(await sp.GetRequiredService<FeeService>().TerminationSuggestionsAsync(new(2026, 12, 12)));
            // The year is settled: the next run of the same year charges nothing.
            Assert.Empty(await sp.GetRequiredService<FeeService>().PreviewAsync(2026, new(2026, 12, 31)));
            Assert.DoesNotContain(Reason, (await db.AuditEntries.SingleAsync(a => a.Entity == nameof(ClaimWriteOff))).Changes);
            var self = sp.GetRequiredService<SelfService>();
            var mine = Assert.Single(await self.ClaimsAsync(m));
            Assert.Equal(("Cancelled", 0m), (mine.Status, mine.Outstanding));
            Assert.Contains("Cancelled", JsonSerializer.Serialize(await self.ExportAsync(m)));
        });
        var entry = Assert.Single((await app.JsonAsync(HttpMethod.Get, $"/api/members/{m.Id}/write-offs", "praesident")).EnumerateArray());
        Assert.Equal(Reason, entry.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task The_resolution_is_optional_but_has_to_be_adopted()
    {
        await using var app = new OnboardingApp(pg);
        var (_, claim) = await SeedAsync(app);
        var rejected = new Resolution { Number = 1, Date = new(2026, 12, 1), Title = "Nein", Outcome = ResolutionOutcome.Rejected };
        var adopted = new Resolution { Number = 2, Date = new(2026, 12, 1), Title = "Erlass", Outcome = ResolutionOutcome.Adopted };
        await app.InScopeAsync((_, db) => { db.Resolutions.AddRange(rejected, adopted); return db.SaveChangesAsync(); });
        Assert.Contains("nicht gefunden", await OnboardingApp.ErrorAsync(await WriteOffAsync(app, claim.Id, resolutionId: Guid.NewGuid())));
        Assert.Contains("nicht angenommen", await OnboardingApp.ErrorAsync(await WriteOffAsync(app, claim.Id, resolutionId: rejected.Id)));
        (await WriteOffAsync(app, claim.Id, resolutionId: adopted.Id)).EnsureSuccessStatusCode();
        Assert.Contains("Erlass", Assert.Single((await app.JsonAsync(HttpMethod.Get, "/api/fees/write-offs", "kassier")).EnumerateArray()).GetProperty("resolution").GetString());
    }

    [Theory]
    [InlineData("kassier")]
    [InlineData("rechnungspruefer")]
    [InlineData("mitglied")]
    public async Task Only_the_Praesidium_may_write_off(string role)
    {
        await using var app = new OnboardingApp(pg);
        var (_, claim) = await SeedAsync(app);
        Assert.Equal(HttpStatusCode.Forbidden, (await WriteOffAsync(app, claim.Id, roles: role)).StatusCode);
        Assert.Equal(ClaimStatus.Open, await app.InScopeAsync(async (_, db) => (await db.FeeClaims.SingleAsync()).Status));
        if (role == "kassier") return;
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/fees/write-offs", role)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Post, $"/api/fees/bank-transactions/{Guid.NewGuid()}/assign-written-off", role, new { claimId = claim.Id })).StatusCode);
    }

    [Fact]
    public async Task A_later_payment_waits_for_a_person_even_if_another_claim_would_fit()
    {
        await using var app = new OnboardingApp(pg);
        var (m, claim) = await SeedAsync(app);
        (await WriteOffAsync(app, claim.Id)).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (sp, db) =>
        {
            // Same member and same amount as the credit: name and amount alone would match it.
            db.FeeClaims.Add(new FeeClaim { MemberId = m.Id, Year = 2027, Category = "single", Amount = 20m, DueDate = new(2027, 2, 28), Reference = "MV-2027-0002" });
            await db.SaveChangesAsync();
            var r = await sp.GetRequiredService<FeeService>().ImportAsync([Credit("late", 20m, "Beitrag mv 2026/0002")]);
            Assert.Equal((0, 1), (r.Matched, r.Unmatched));
        });

        var tx = Assert.Single((await app.JsonAsync(HttpMethod.Get, "/api/fees/bank-transactions/unmatched", "kassier")).EnumerateArray()).GetProperty("id").GetGuid();
        Task<HttpResponseMessage> Assign(Guid claimId) => app.SendAsync(HttpMethod.Post, $"/api/fees/bank-transactions/{tx}/assign-written-off", "kassier", new { claimId });
        var other = await app.InScopeAsync((_, db) => db.FeeClaims.Where(c => c.Year == 2027).Select(c => c.Id).SingleAsync());
        Assert.Contains("nicht abgeschrieben", await OnboardingApp.ErrorAsync(await Assign(other)));
        Assert.Equal(HttpStatusCode.NoContent, (await Assign(claim.Id)).StatusCode);
        await app.InScopeAsync(async (_, db) =>
        {
            var c = await db.FeeClaims.SingleAsync(x => x.Id == claim.Id);
            Assert.Equal((ClaimStatus.Paid, 30m), (c.Status, c.PaidAmount));
            var entry = await db.CashEntries.SingleAsync();
            Assert.Equal((CashCategories.Fees, (Guid?)claim.Id), (entry.Category, entry.FeeClaimId));
            Assert.Equal(1, await db.ClaimWriteOffs.CountAsync());
        });
    }

    [Fact]
    public async Task A_written_off_claim_does_not_block_the_anonymisation_and_loses_the_reason()
    {
        await using var app = new OnboardingApp(pg);
        var (m, claim) = await SeedAsync(app);
        await app.InScopeAsync(async (sp, db) =>
        {
            var member = await db.Members.SingleAsync();
            (member.Status, member.ExitDate) = (MemberStatus.Left, new DateOnly(2020, 1, 1));
            await db.SaveChangesAsync();
            Assert.Equal("Offene Beitragsforderung", await sp.GetRequiredService<RetentionService>().BlockedAsync(member));
        });
        (await WriteOffAsync(app, claim.Id)).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (sp, db) =>
        {
            await sp.GetRequiredService<RetentionService>().RunAsync();
            Assert.NotNull((await db.Members.AsNoTracking().SingleAsync()).AnonymisedAt);
            var off = await db.ClaimWriteOffs.SingleAsync();
            Assert.Equal(("", 20m), (off.Reason, off.Amount));
            Assert.Equal(1, await db.FeeClaims.CountAsync());
        });
    }

    [Fact]
    public async Task Late_cash_for_a_written_off_claim_needs_a_decision_and_is_booked()
    {
        await using var app = new OnboardingApp(pg);
        var (_, claim) = await SeedAsync(app);
        await app.InScopeAsync((_, db) => { db.CashAccounts.Add(new CashAccount { Name = "Handkassa", Kind = AccountKind.Cash, OpeningDate = new(2026, 1, 1) }); return db.SaveChangesAsync(); });
        (await WriteOffAsync(app, claim.Id)).EnsureSuccessStatusCode();
        Task<HttpResponseMessage> Pay(decimal amount, bool writtenOff, string role = "kassier") =>
            app.SendAsync(HttpMethod.Post, $"/api/fees/claims/{claim.Id}/payments", role, new { kind = "Cash", date = "2026-12-12", amount, writtenOff });
        Assert.Contains("wurde abgeschrieben", await OnboardingApp.ErrorAsync(await Pay(5m, false)));
        Assert.Contains("20", await OnboardingApp.ErrorAsync(await Pay(20.01m, true)));
        Assert.Equal(HttpStatusCode.Forbidden, (await Pay(5m, true, "rechnungspruefer")).StatusCode);

        async Task PaidAsync(decimal amount, ClaimStatus status, decimal total)
        {
            (await Pay(amount, true)).EnsureSuccessStatusCode();
            await app.InScopeAsync(async (_, db) =>
            {
                var c = await db.FeeClaims.SingleAsync();
                Assert.Equal((status, total, 0m), (c.Status, c.PaidAmount, c.Outstanding));
            });
        }
        await PaidAsync(5m, ClaimStatus.Cancelled, 15m); // a part changes nothing about the write-off
        await PaidAsync(15m, ClaimStatus.Paid, 30m);
        Assert.Contains("nicht mehr offen", await OnboardingApp.ErrorAsync(await Pay(1m, true)));
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(20m, (await db.ClaimWriteOffs.SingleAsync()).Amount);
            Assert.Equal(20m, await db.CashEntries.Where(e => e.FeeClaimId == claim.Id && e.Category == CashCategories.Fees).SumAsync(e => e.Amount));
        });
    }
}
