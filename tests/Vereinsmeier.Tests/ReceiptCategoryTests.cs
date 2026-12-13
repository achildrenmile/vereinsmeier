using System.Net;
using System.Net.Http.Json;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

/// <summary>The category suggestion for receipts: from confirmed, approved bookings of the same supplier, never by itself.</summary>
public class CategorySuggestionRuleTests
{
    private static CategoryEvidence E(string category, int day = 1) => new(Guid.NewGuid(), new DateOnly(2026, 3, day), "Baumarkt Muster", category);

    [Theory]
    [InlineData("Baumarkt Müller GmbH", "baumarkt mueller")]
    [InlineData("  BAUMARKT   mueller  ", "baumarkt mueller")]
    [InlineData("Bäckerei Möller & Co.", "baeckerei moeller")]
    [InlineData("Café-Bar Éclair KG", "cafe bar eclair")]
    [InlineData("GmbH", null)]
    [InlineData("Ab", null)]
    [InlineData(null, null)]
    public void Supplier_names_are_compared_without_case_accents_and_legal_forms(string? name, string? expected) =>
        Assert.Equal(expected, CategorySuggestions.Normalize(name));

    [Fact]
    public void A_single_earlier_receipt_is_enough()
    {
        var (latest, matching, total) = CategorySuggestions.Choose([E("Material")])!.Value;
        Assert.Equal(("Material", 1, 1), (latest.Category, matching, total));
    }

    [Fact]
    public void A_clear_majority_wins_and_names_the_latest_receipt_of_it()
    {
        var newest = E("Material", 20);
        var (latest, matching, total) = CategorySuggestions.Choose([E("Material", 1), newest, E("Material", 5), E("Werkzeug", 9)])!.Value;
        Assert.Equal(newest.ReceiptId, latest.ReceiptId);
        Assert.Equal((3, 4), (matching, total));
    }

    [Fact]
    public void Contradicting_history_without_a_clear_majority_gives_nothing()
    {
        Assert.Null(CategorySuggestions.Choose([E("Material"), E("Werkzeug")]));
        Assert.Null(CategorySuggestions.Choose([E("Material"), E("Material"), E("Werkzeug")]));
        Assert.Null(CategorySuggestions.Choose([]));
    }

    [Theory]
    [InlineData(CashCategories.Fees)]
    [InlineData(CashCategories.Courses)]
    [InlineData(CashCategories.Uncategorized)]
    [InlineData(CashCategories.Transfer)]
    [InlineData("  ")]
    public void Bookkeeping_categories_are_never_suggested(string category)
    {
        Assert.False(CategorySuggestions.IsSuggestable(category));
        Assert.Null(CategorySuggestions.Choose([E(category), E(category)]));
        // They also do not count as a vote against a real category.
        Assert.Equal("Material", CategorySuggestions.Choose([E("Material"), E(category)])!.Value.Latest.Category);
    }

    [Fact]
    public void A_mail_with_a_heic_photo_and_open_values_gets_the_hint_once_for_the_sender()
    {
        Assert.True(ReceiptMailbox.NeedsHeicHint(new Receipt { ContentType = "image/heic" }));
        Assert.True(ReceiptMailbox.NeedsHeicHint(new Receipt { ContentType = "image/heic", SuggestedAmount = 5m }));
        Assert.False(ReceiptMailbox.NeedsHeicHint(new Receipt { ContentType = "image/heic", SuggestedAmount = 5m, SuggestedSupplier = "Baumarkt" }));
        Assert.False(ReceiptMailbox.NeedsHeicHint(new Receipt { ContentType = "image/jpeg" }));
        Assert.Contains("Maximale Kompatibilität", ReceiptMailbox.HeicHint);
    }
}

[Trait("Category", "Integration")]
public class CategorySuggestionApiTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static Receipt NewReceipt(string hash, string supplier, ReceiptStatus status = ReceiptStatus.Confirmed, int day = 1) => new()
    {
        Sha256 = hash, OriginalFileName = $"{hash}.pdf", ContentType = "application/pdf", StorageKey = $"inbox/{hash}.pdf", Status = status, ReceivedAt = new(2026, 3, day, 0, 0, 0, TimeSpan.Zero),
        Date = new(2026, 3, day), Amount = 10m, Supplier = supplier, Category = "ignored: the line counts",
    };

    private static async Task<(CashAccount Account, Func<string, decimal, EntryStatus, Receipt, CashEntry> Line)> SeedAccountAsync(OnboardingApp app)
    {
        var account = await app.InScopeAsync(async (_, db) =>
        {
            var a = new CashAccount { Name = "Handkassa", Kind = AccountKind.Cash, OpeningDate = new(2025, 1, 1) };
            db.CashAccounts.Add(a);
            await db.SaveChangesAsync();
            return a;
        });
        return (account, (category, amount, status, receipt) => new CashEntry
        {
            AccountId = account.Id, Date = receipt.Date!.Value, Amount = amount, Category = category, Text = "Einkauf", Status = status, CreatedBy = "test", ReceiptId = receipt.Id,
        });
    }

    private static async Task<(string? Category, string? Source)> AskAsync(OnboardingApp app, string supplier)
    {
        var json = await app.JsonAsync(HttpMethod.Get, $"/api/receipts/category-suggestion?supplier={Uri.EscapeDataString(supplier)}", "kassier");
        string? Text(string name) => json.TryGetProperty(name, out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String ? p.GetString() : null;
        return (Text("category"), Text("source"));
    }

    [Fact]
    public async Task The_category_comes_from_confirmed_approved_expense_lines_of_the_same_supplier()
    {
        await using var app = new OnboardingApp(pg);
        var (_, line) = await SeedAccountAsync(app);
        Receipt[] receipts = [NewReceipt("a", "Baumarkt Muster GmbH", day: 3), NewReceipt("b", "baumarkt muster", day: 9), NewReceipt("c", "Baumarkt Muster"), NewReceipt("d", "Baumarkt Muster"), NewReceipt("e", "Baumarkt Muster")];
        await app.InScopeAsync(async (_, db) =>
        {
            db.Receipts.AddRange(receipts);
            await db.SaveChangesAsync();
            db.CashEntries.AddRange(
                line("Material", -10m, EntryStatus.Approved, receipts[0]),
                line("Material", -10m, EntryStatus.Approved, receipts[1]),
                line("Werkzeug", -10m, EntryStatus.Draft, receipts[2]),       // not approved: no evidence
                line("Spende", 10m, EntryStatus.Approved, receipts[3]),       // income: no evidence
                line(CashCategories.Uncategorized, -10m, EntryStatus.Approved, receipts[4]));
            await db.SaveChangesAsync();
        });

        var (category, source) = await AskAsync(app, "BAUMARKT Müller");
        Assert.Null(category);
        (category, source) = await AskAsync(app, "Baumarkt Muster GmbH");
        Assert.Equal("Material", category);
        Assert.Equal("wie beim Beleg vom 09.03.2026 (baumarkt muster), 2 von 2 früheren Belegen dieses Lieferanten", source);
        Assert.Equal((null, null), await AskAsync(app, ""));
    }

    [Fact]
    public async Task Contradicting_history_a_pending_receipt_and_a_split_line_give_nothing()
    {
        await using var app = new OnboardingApp(pg);
        var (_, line) = await SeedAccountAsync(app);
        Receipt[] receipts = [NewReceipt("a", "Elektro Beispiel"), NewReceipt("b", "Elektro Beispiel"), NewReceipt("c", "Druckerei Beispiel", ReceiptStatus.Pending), NewReceipt("d", "Tischlerei Beispiel")];
        await app.InScopeAsync(async (_, db) =>
        {
            db.Receipts.AddRange(receipts);
            await db.SaveChangesAsync();
            db.CashEntries.AddRange(
                line("Material", -10m, EntryStatus.Approved, receipts[0]), line("Werkzeug", -10m, EntryStatus.Approved, receipts[1]),
                line("Druck", -10m, EntryStatus.Approved, receipts[2]),
                line("Material", -5m, EntryStatus.Approved, receipts[3]), line("Werkzeug", -5m, EntryStatus.Approved, receipts[3]));
            await db.SaveChangesAsync();
        });
        Assert.Equal((null, null), await AskAsync(app, "Elektro Beispiel"));
        Assert.Equal((null, null), await AskAsync(app, "Druckerei Beispiel"));
        Assert.Equal((null, null), await AskAsync(app, "Tischlerei Beispiel"));
    }

    [Fact]
    public async Task A_suggestion_changes_nothing_and_confirming_without_a_category_leaves_it_empty()
    {
        await using var app = new OnboardingApp(pg);
        var (_, line) = await SeedAccountAsync(app);
        var earlier = NewReceipt("a", "Baumarkt Muster");
        var jpeg = new byte[2_000];
        new Random(7).NextBytes(jpeg);
        (jpeg[0], jpeg[1], jpeg[2]) = (0xFF, 0xD8, 0xFF);
        var upload = new HttpRequestMessage(HttpMethod.Post, "/api/receipts?note=Baumarkt%20Muster%2010,00") { Content = new MultipartFormDataContent { { new ByteArrayContent(jpeg), "file", "a.jpg" } } };
        upload.Headers.Add("X-Test-Roles", "kassier");
        var uploaded = await app.CreateClient().SendAsync(upload);
        Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
        var pending = new Receipt { Id = (await uploaded.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("receipt").GetProperty("id").GetGuid() };
        await app.InScopeAsync(async (_, db) =>
        {
            db.Receipts.Add(earlier);
            await db.SaveChangesAsync();
            db.CashEntries.Add(line("Material", -10m, EntryStatus.Approved, earlier));
            await db.SaveChangesAsync();
        });
        Assert.Equal("Material", (await AskAsync(app, "Baumarkt Muster")).Category);
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Post, $"/api/receipts/{pending.Id}/confirm", "kassier",
            new { date = "2026-03-05", amount = 10m, supplier = "Baumarkt Muster", category = (string?)null })).StatusCode);
        Assert.Null(await app.InScopeAsync(async (_, db) => (await db.Receipts.FindAsync(pending.Id))!.Category));
        Assert.Equal(1, await app.InScopeAsync(async (_, db) => await Task.FromResult(db.CashEntries.Count())));
    }

    [Fact]
    public async Task Only_the_finance_roles_may_ask()
    {
        await using var app = new OnboardingApp(pg);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/receipts/category-suggestion?supplier=x", "mitglied")).StatusCode);
    }
}
