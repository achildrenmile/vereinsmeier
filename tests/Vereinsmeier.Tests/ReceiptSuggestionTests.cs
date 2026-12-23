using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

/// <summary>
/// UC-R-03: the suggestion at ingest skips a bank debit that another receipt has already taken, because
/// linking it would be refused; a free debit of the same amount is still suggested. A debit that the same
/// receipt is confirmed with stays shown as its current link.
/// </summary>
[Trait("Category", "Integration")]
public class ReceiptSuggestionTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly DateOnly Day = new(2026, 12, 5);

    /// <summary>A taken debit, a free debit of the same amount, and a confirmed receipt that owns the taken one.</summary>
    private static Task<(Guid Taken, Guid Free)> SeedAsync(OnboardingApp app) => app.InScopeAsync(async (_, db) =>
    {
        var taken = new BankTransaction { ExternalId = "sug-1", BookingDate = Day, Amount = -12.90m, CounterpartyName = "Baumarkt" };
        var free = new BankTransaction { ExternalId = "sug-2", BookingDate = Day, Amount = -12.90m, CounterpartyName = "Baumarkt" };
        db.BankTransactions.AddRange(taken, free);
        await db.SaveChangesAsync();
        db.Receipts.Add(new Receipt
        {
            Sha256 = "sug-a", OriginalFileName = "sug-a.pdf", ContentType = "application/pdf", StorageKey = "inbox/sug-a.pdf",
            Status = ReceiptStatus.Confirmed, ReceivedAt = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            Date = Day, Amount = 12.90m, Supplier = "Baumarkt", BankTransactionId = taken.Id,
        });
        await db.SaveChangesAsync();
        return (taken.Id, free.Id);
    });

    private static async Task<JsonElement> UploadAsync(OnboardingApp app)
    {
        var jpeg = new byte[2_000];
        new Random(7).NextBytes(jpeg);
        (jpeg[0], jpeg[1], jpeg[2]) = (0xFF, 0xD8, 0xFF);
        var upload = new HttpRequestMessage(HttpMethod.Post, "/api/receipts?note=Baumarkt%2012,90")
        {
            Content = new MultipartFormDataContent { { new ByteArrayContent(jpeg), "file", "a.jpg" } },
        };
        upload.Headers.Add("X-Test-Roles", "kassier");
        var res = await app.CreateClient().SendAsync(upload);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("receipt");
    }

    [Fact]
    public async Task A_debit_taken_by_another_receipt_is_not_suggested_but_a_free_one_is()
    {
        await using var app = new OnboardingApp(pg);
        var (taken, free) = await SeedAsync(app);
        var receipt = await UploadAsync(app);
        var suggested = receipt.GetProperty("suggestedBankTransactionId");
        Assert.Equal(JsonValueKind.String, suggested.ValueKind);
        Assert.Equal(free, suggested.GetGuid());
        Assert.NotEqual(taken, suggested.GetGuid());
    }

    [Fact]
    public async Task A_debit_linked_to_the_same_receipt_stays_shown_as_its_link()
    {
        await using var app = new OnboardingApp(pg);
        var (_, free) = await SeedAsync(app);
        var b = (await UploadAsync(app)).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Post, $"/api/receipts/{b}/confirm", "kassier",
            new { date = "2026-12-12", amount = 12.90m, supplier = "Baumarkt", bankTransactionId = free })).StatusCode);
        var link = await app.JsonAsync(HttpMethod.Get, $"/api/receipts/{b}/link", "kassier");
        Assert.StartsWith("Bankbuchung", link.GetProperty("text").GetString()!);
        Assert.True(link.GetProperty("canUnlink").GetBoolean());
    }
}