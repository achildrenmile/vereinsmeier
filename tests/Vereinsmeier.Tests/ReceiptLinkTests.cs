using System.Net;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

/// <summary>UC-K-01, UC-R-03: one confirmed receipt for one booking, linked by a person.</summary>
[Trait("Category", "Integration")]
public class ReceiptLinkTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private sealed record Seed(Guid Account, Guid Entry, Guid Other, Guid Closed, Guid Confirmed, Guid Second, Guid Pending);

    private static Receipt NewReceipt(string hash, ReceiptStatus status) => new()
    {
        Sha256 = hash, OriginalFileName = $"{hash}.pdf", ContentType = "application/pdf", StorageKey = $"inbox/{hash}.pdf", Status = status, ReceivedAt = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
        Date = new(2026, 12, 1), Amount = 12.9m, Supplier = "Baumarkt", Category = "Material",
    };

    private static Task<Seed> SeedAsync(OnboardingApp app) => app.InScopeAsync(async (_, db) =>
    {
        var account = new CashAccount { Name = "Handkassa", Kind = AccountKind.Cash, OpeningDate = new(2025, 1, 1) };
        CashEntry Entry(DateOnly date, decimal amount) => new() { AccountId = account.Id, Date = date, Amount = amount, Category = CashCategories.Uncategorized, Text = "Einkauf", Status = EntryStatus.Approved, CreatedBy = "test" };
        CashEntry[] entries = [Entry(new(2026, 12, 1), -12.9m), Entry(new(2026, 12, 2), -5m), Entry(new(2025, 12, 1), -12.9m)];
        Receipt[] receipts = [NewReceipt("a", ReceiptStatus.Confirmed), NewReceipt("b", ReceiptStatus.Confirmed), NewReceipt("c", ReceiptStatus.Pending)];
        db.CashAccounts.Add(account);
        db.CashEntries.AddRange(entries);
        db.Receipts.AddRange(receipts);
        db.FiscalYears.Add(new FiscalYear { Year = 2025, ClosedAt = new(2026, 1, 31, 0, 0, 0, TimeSpan.Zero), ClosedBy = "test" });
        await db.SaveChangesAsync();
        return new Seed(account.Id, entries[0].Id, entries[1].Id, entries[2].Id, receipts[0].Id, receipts[1].Id, receipts[2].Id);
    });

    private static Task<HttpResponseMessage> LinkAsync(OnboardingApp app, Guid receipt, Guid? entry, Guid? bank = null, string roles = "kassier") =>
        app.SendAsync(HttpMethod.Post, $"/api/receipts/{receipt}/link", roles, new { cashEntryId = entry, bankTransactionId = bank });

    [Fact]
    public async Task A_confirmed_receipt_is_linked_once_and_gives_the_booking_its_category()
    {
        await using var app = new OnboardingApp(pg);
        var s = await SeedAsync(app);
        Assert.Contains("geprüfter", await OnboardingApp.ErrorAsync(await LinkAsync(app, s.Pending, s.Entry)));
        Assert.Contains("Beleg nicht gefunden", await OnboardingApp.ErrorAsync(await LinkAsync(app, Guid.NewGuid(), s.Entry)));
        Assert.Contains("Buchung nicht gefunden", await OnboardingApp.ErrorAsync(await LinkAsync(app, s.Confirmed, Guid.NewGuid())));
        Assert.Contains("genau eine Buchung", await OnboardingApp.ErrorAsync(await LinkAsync(app, s.Confirmed, null)));
        Assert.Contains("2025 ist abgeschlossen", await OnboardingApp.ErrorAsync(await LinkAsync(app, s.Confirmed, s.Closed)));

        Assert.Equal(HttpStatusCode.NoContent, (await LinkAsync(app, s.Confirmed, s.Entry)).StatusCode);
        Assert.Contains("gehört bereits", await OnboardingApp.ErrorAsync(await LinkAsync(app, s.Confirmed, s.Other)));
        Assert.Contains("hat bereits einen Beleg", await OnboardingApp.ErrorAsync(await LinkAsync(app, s.Second, s.Entry)));
        Assert.Equal("Material", await app.InScopeAsync(async (_, db) => (await db.CashEntries.FindAsync(s.Entry))!.Category));

        // Only what is still free is offered.
        Assert.Equal([s.Second], (await app.JsonAsync(HttpMethod.Get, "/api/receipts/free", "kassier")).EnumerateArray().Select(r => r.GetProperty("id").GetGuid()));
        Assert.Equal([s.Other], (await app.JsonAsync(HttpMethod.Get, "/api/receipts/targets", "kassier")).EnumerateArray().Select(r => r.GetProperty("cashEntryId").GetGuid()));

        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(HttpMethod.Post, $"/api/receipts/{s.Confirmed}/unlink", "kassier", new { })).StatusCode);
        Assert.Contains("mit keiner Buchung", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, $"/api/receipts/{s.Confirmed}/unlink", "kassier", new { })));
        Assert.Equal(HttpStatusCode.NoContent, (await LinkAsync(app, s.Confirmed, s.Other)).StatusCode);
    }

    [Fact]
    public async Task A_new_booking_and_a_categorised_one_follow_the_same_rules()
    {
        await using var app = new OnboardingApp(pg);
        var s = await SeedAsync(app);
        Task<HttpResponseMessage> Book(Guid receipt) => app.SendAsync(HttpMethod.Post, "/api/cash/entries", "kassier",
            new { accountId = s.Account, date = "2026-12-12", amount = -12.9m, category = "Material", text = "Schrauben", receiptId = receipt });
        Assert.Contains("nicht gefunden", await OnboardingApp.ErrorAsync(await Book(Guid.NewGuid())));
        Assert.Contains("geprüfter", await OnboardingApp.ErrorAsync(await Book(s.Pending)));
        (await Book(s.Confirmed)).EnsureSuccessStatusCode();
        Assert.Contains("gehört bereits", await OnboardingApp.ErrorAsync(await Book(s.Confirmed)));

        Task<HttpResponseMessage> Categorize(Guid receipt) => app.SendAsync(HttpMethod.Post, $"/api/cash/entries/{s.Entry}/categorize", "kassier", new { category = "Werkzeug", receiptId = receipt });
        Assert.Contains("gehört bereits", await OnboardingApp.ErrorAsync(await Categorize(s.Confirmed)));
        Assert.Equal(CashCategories.Uncategorized, await app.InScopeAsync(async (_, db) => (await db.CashEntries.FindAsync(s.Entry))!.Category));
        (await Categorize(s.Second)).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (_, db) =>
        {
            var e = await db.CashEntries.FindAsync(s.Entry);
            Assert.Equal(("Werkzeug", (Guid?)s.Second), (e!.Category, e.ReceiptId));
        });
    }

    [Fact]
    public async Task All_parts_of_a_bank_line_share_the_receipt_and_a_line_without_booking_can_have_one()
    {
        await using var app = new OnboardingApp(pg);
        var s = await SeedAsync(app);
        var (split, single) = (new BankTransaction { ExternalId = "1", BookingDate = new(2026, 12, 3), Amount = 80m }, new BankTransaction { ExternalId = "2", BookingDate = new(2026, 12, 4), Amount = -9m });
        var first = await app.InScopeAsync(async (_, db) =>
        {
            db.BankTransactions.AddRange(split, single);
            CashEntry Part(decimal amount) => new() { AccountId = s.Account, Date = new(2026, 12, 3), Amount = amount, Category = "Teil", BankTransactionId = split.Id, Status = EntryStatus.Approved, CreatedBy = "test" };
            CashEntry[] parts = [Part(30m), Part(50m)];
            db.CashEntries.AddRange(parts);
            await db.SaveChangesAsync();
            return parts[0].Id;
        });
        Assert.Contains((await app.JsonAsync(HttpMethod.Get, "/api/receipts/targets", "kassier")).EnumerateArray(), t => t.GetProperty("amount").GetDecimal() == 80m);
        (await LinkAsync(app, s.Confirmed, first)).EnsureSuccessStatusCode();
        (await LinkAsync(app, s.Second, null, single.Id)).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(2, await db.CashEntries.CountAsync(e => e.ReceiptId == s.Confirmed));
            Assert.Equal(split.Id, (await db.Receipts.FindAsync(s.Confirmed))!.BankTransactionId);
            Assert.Equal(single.Id, (await db.Receipts.FindAsync(s.Second))!.BankTransactionId);
        });
    }

    [Fact]
    public async Task A_receipt_of_a_fee_payment_cannot_be_used_unlinked_or_rejected()
    {
        await using var app = new OnboardingApp(pg);
        var s = await SeedAsync(app);
        var claim = await app.InScopeAsync(async (_, db) =>
        {
            var m = OnboardingApp.Member(2, "Anna", "Musterfrau", "anna@example.org");
            var c = new FeeClaim { MemberId = m.Id, Year = 2026, Category = "single", Amount = 30m, DueDate = new(2026, 12, 31), Reference = "MV-2026-0002" };
            db.Members.Add(m);
            db.FeeClaims.Add(c);
            await db.SaveChangesAsync();
            return c.Id;
        });
        Task<HttpResponseMessage> Pay() => app.SendAsync(HttpMethod.Post, $"/api/fees/claims/{claim}/payments", "kassier", new { kind = "Cash", date = "2026-12-12", amount = 10m, receiptId = s.Pending });
        (await Pay()).EnsureSuccessStatusCode();
        Assert.Contains("gehört bereits", await OnboardingApp.ErrorAsync(await Pay()));
        Assert.Equal(1, await app.InScopeAsync((_, db) => db.FeePayments.CountAsync()));
        Assert.Contains("bleibt dort", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, $"/api/receipts/{s.Pending}/unlink", "kassier", new { })));
        Assert.Contains("nicht verworfen", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, $"/api/receipts/{s.Pending}/reject", "kassier", new { })));
        Assert.Contains("gehört bereits", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, $"/api/receipts/{s.Pending}/confirm", "kassier",
            new { date = "2026-12-01", amount = 12.9m, supplier = "Baumarkt", cashEntryId = s.Entry })));
        Assert.Equal(ReceiptStatus.Pending, await app.InScopeAsync(async (_, db) => (await db.Receipts.FindAsync(s.Pending))!.Status));
    }

    [Theory]
    [InlineData("rechnungspruefer")]
    [InlineData("mitglied")]
    public async Task Only_finance_roles_may_link(string role)
    {
        await using var app = new OnboardingApp(pg);
        var s = await SeedAsync(app);
        Assert.Equal(HttpStatusCode.Forbidden, (await LinkAsync(app, s.Confirmed, s.Entry, roles: role)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Post, $"/api/receipts/{s.Confirmed}/unlink", role, new { })).StatusCode);
        foreach (var url in new[] { "targets", "free", $"{s.Confirmed}/link" })
            Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, $"/api/receipts/{url}", role)).StatusCode);
    }
}
