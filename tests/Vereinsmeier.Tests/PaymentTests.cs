using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

[Trait("Category", "Integration")]
public class PaymentTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly ClubOptions Club = new() { Name = "Musterverein", Iban = "AT611904300234573201", ReferencePrefix = "MV" };

    private sealed record Ctx(VereinsDb Db, FixedClock Clock, SwitchableActor Actor, CashService Cash, FeeService Fees, PaymentService Payments,
        CashAccount Bank, CashAccount Box, FeeClaim Anna, FeeClaim Max);

    private async Task<Ctx> SetupAsync(bool withBox = true)
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero));
        var actor = new SwitchableActor("kassier");
        var connection = pg.NewDatabase("p");
        var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(connection).UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(actor, clock)).Options);
        var bank = new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningDate = new DateOnly(2026, 1, 1), IsMainBank = true };
        var box = new CashAccount { Name = "Handkassa", Kind = AccountKind.Cash, OpeningDate = new DateOnly(2026, 1, 1) };
        db.CashAccounts.Add(bank);
        if (withBox) db.CashAccounts.Add(box);
        var anna = new Member { FirstName = "Anna", LastName = "Musterfrau", Email = "anna@example.org", Number = 1, Status = MemberStatus.Active };
        var max = new Member { FirstName = "Max", LastName = "Beispiel", Email = "max@example.org", Number = 2, Status = MemberStatus.Active };
        db.Members.AddRange(anna, max);
        var c1 = new FeeClaim { MemberId = anna.Id, Year = 2027, Category = "single", Amount = 30m, DueDate = new DateOnly(2027, 1, 31), Reference = "MV-2027-0001" };
        var c2 = new FeeClaim { MemberId = max.Id, Year = 2027, Category = "family", Amount = 40m, DueDate = new DateOnly(2027, 1, 31), Reference = "MV-2027-0002" };
        db.FeeClaims.AddRange(c1, c2);
        await db.SaveChangesAsync();
        var cash = new CashService(db, actor, clock, Options.Create(Club));
        return new Ctx(db, clock, actor, cash, new FeeService(db, Options.Create(Club), cash), new PaymentService(db, cash, actor, clock),
            bank, box, c1, c2);
    }

    private static readonly BankCsvFormat Format = new()
    {
        Name = "Test", DateColumn = "Buchungsdatum", AmountColumn = "Betrag", CounterpartyNameColumn = "Name",
        IbanColumn = "IBAN", ReferenceColumns = ["Verwendungszweck"],
    };

    private static (int, int, int, int, int) Counts(ImportResult r) => (r.Read, r.New, r.Duplicates, r.Matched, r.Unmatched);

    private static byte[] Csv(params string[] lines) =>
        BankCsv.GetEncoding("windows-1252").GetBytes("Buchungsdatum;Betrag;Name;IBAN;Verwendungszweck\r\n" + string.Join("\r\n", lines) + "\r\n");

    [Fact]
    public async Task Csv_import_matches_queues_and_ignores_reimports()
    {
        var c = await SetupAsync();
        var file = Csv(
            "09.12.2026;30,00;Anna Musterfrau;AT611904300234573201;Mitgliedsbeitrag MV-2027-0001",
            "09.12.2026;40,00;Familie Beispiel;;Beitrag Familie",
            "10.12.2026;25,00;Unbekannt Gönner;;Spende",
            "10.12.2026;-8,90;Bank;;Kontoführung");
        var parsed = BankCsv.Parse(file, Format);
        var r = await c.Fees.ImportAsync(parsed.Transactions);
        Assert.Equal((4, 4, 0, 2, 1), Counts(r));
        // Only the credit without a reference is listed for a check.
        var byName = Assert.Single(r.ByName);
        Assert.Equal(("MV-2027-0002", "Max Beispiel", 40m), (byName.Reference, byName.Member, byName.Amount));

        await c.Db.Entry(c.Anna).ReloadAsync();
        await c.Db.Entry(c.Max).ReloadAsync();
        Assert.Equal(ClaimStatus.Paid, c.Anna.Status);
        Assert.Equal(ClaimStatus.Paid, c.Max.Status); // amount + name
        var queue = await c.Db.BankTransactions.Where(t => t.Amount > 0 && t.MatchedClaimId == null).ToListAsync();
        Assert.Equal("Unbekannt Gönner", Assert.Single(queue).CounterpartyName);
        Assert.Equal(2, await c.Db.CashEntries.CountAsync(e => e.Category == CashCategories.Fees));

        // Re-import of the same file, and of a longer overlapping export: only the new line is added.
        Assert.Equal((4, 0, 4, 0, 0), Counts(await c.Fees.ImportAsync(BankCsv.Parse(file, Format).Transactions)));
        var longer = Csv(
            "09.12.2026;30,00;Anna Musterfrau;AT611904300234573201;Mitgliedsbeitrag MV-2027-0001",
            "09.12.2026;40,00;Familie Beispiel;;Beitrag Familie",
            "10.12.2026;25,00;Unbekannt Gönner;;Spende",
            "10.12.2026;-8,90;Bank;;Kontoführung",
            "11.12.2026;15,00;Sepp Huber;;Spende");
        Assert.Equal((5, 1, 4, 0, 1), Counts(await c.Fees.ImportAsync(BankCsv.Parse(longer, Format).Transactions)));
        Assert.Equal(5, await c.Db.BankTransactions.CountAsync());
        Assert.Equal(5, await c.Db.CashEntries.CountAsync(e => e.AccountId == c.Bank.Id));
    }

    [Fact]
    public async Task Cash_payment_books_into_the_cash_box_and_writes_audit()
    {
        var c = await SetupAsync();
        var receipt = new Vereinsmeier.Api.Receipts.Receipt { Sha256 = "x", OriginalFileName = "quittung.jpg", ContentType = "image/jpeg", StorageKey = "k" };
        c.Db.Receipts.Add(receipt);
        await c.Db.SaveChangesAsync();

        // Paid at the club evening a few days ago; recorded today.
        var p = await c.Payments.RecordAsync(c.Anna.Id, new(PaymentKind.Cash, new DateOnly(2026, 12, 5), 30m, "Clubabend", null, receipt.Id));
        Assert.Equal(new DateOnly(2026, 12, 5), p.PaymentDate);
        Assert.Equal(c.Clock.Now, p.RecordedAt);
        Assert.Equal("kassier", p.RecordedBy);
        Assert.Equal(ClaimStatus.Paid, c.Anna.Status);

        var entry = await c.Db.CashEntries.SingleAsync(e => e.Id == p.CashEntryId);
        Assert.Equal(c.Box.Id, entry.AccountId);
        Assert.Equal(30m, entry.Amount);
        Assert.Equal(new DateOnly(2026, 12, 5), entry.Date);
        Assert.Equal(CashCategories.Fees, entry.Category);
        Assert.Equal(c.Anna.Id, entry.FeeClaimId);
        Assert.Equal(receipt.Id, entry.ReceiptId);
        Assert.Equal("Anna Musterfrau", entry.Counterparty);
        Assert.Equal(EntryStatus.Approved, entry.Status);

        var audit = await c.Db.AuditEntries.ToListAsync();
        Assert.Contains(audit, a => a.Entity == nameof(FeePayment) && a.EntityId == p.Id && a.Action == "Added" && a.Actor == "kassier");
        Assert.Contains(audit, a => a.Entity == nameof(FeeClaim) && a.EntityId == c.Anna.Id && a.Action == "Modified" && a.Changes.Contains("PaidAmount"));
        Assert.Contains(audit, a => a.Entity == nameof(CashEntry) && a.EntityId == entry.Id);
        Assert.Null(await AuditChain.FirstBrokenAsync(c.Db));

        var report = await c.Cash.ReportAsync(2026);
        Assert.Equal(30m, report.Accounts.Single(a => a.Name == "Handkassa").Closing);

        await Assert.ThrowsAsync<DomainException>(() => c.Payments.RecordAsync(c.Anna.Id, new(PaymentKind.Cash, new DateOnly(2026, 12, 11), 1m, null, null, null)));
    }

    [Fact]
    public async Task Partial_bank_payment_keeps_the_claim_open_with_the_rest()
    {
        var c = await SetupAsync();
        var p = await c.Payments.RecordAsync(c.Max.Id, new(PaymentKind.Bank, new DateOnly(2026, 12, 1), 25m, "Überweisung vom Zweitkonto", null, null));
        Assert.Equal(ClaimStatus.Open, c.Max.Status);
        Assert.Equal(15m, c.Max.Outstanding);
        Assert.Null(p.CashEntryId);
        Assert.Equal(0, await c.Db.CashEntries.CountAsync()); // bank lines come from the statement import

        await Assert.ThrowsAsync<DomainException>(() => c.Payments.RecordAsync(c.Max.Id, new(PaymentKind.Bank, new DateOnly(2026, 12, 2), 20m, null, null, null)));
        await c.Payments.RecordAsync(c.Max.Id, new(PaymentKind.Bank, new DateOnly(2026, 12, 2), 15m, null, null, null));
        Assert.Equal(ClaimStatus.Paid, c.Max.Status);
        Assert.Equal(2, await c.Db.FeePayments.CountAsync(x => x.ClaimId == c.Max.Id));
    }

    [Fact]
    public async Task Invalid_manual_payments_are_rejected_without_side_effects()
    {
        var c = await SetupAsync();
        DomainException Fails(ManualPaymentInput i, Guid? claim = null) =>
            Assert.ThrowsAsync<DomainException>(() => c.Payments.RecordAsync(claim ?? c.Anna.Id, i)).GetAwaiter().GetResult();

        Assert.Contains("Zukunft", Fails(new(PaymentKind.Cash, new DateOnly(2026, 12, 12), 30m, null, null, null)).Message);
        Assert.Contains("übersteigt", Fails(new(PaymentKind.Cash, new DateOnly(2026, 12, 11), 30.01m, null, null, null)).Message);
        Fails(new(PaymentKind.Cash, new DateOnly(2026, 12, 11), 0m, null, null, null));
        Fails(new(PaymentKind.Cash, new DateOnly(2026, 12, 11), 10.005m, null, null, null));
        Assert.Contains("Kassa", Fails(new(PaymentKind.Cash, new DateOnly(2026, 12, 11), 30m, null, c.Bank.Id, null)).Message);
        Fails(new(PaymentKind.Bank, new DateOnly(2026, 12, 11), 30m, null, c.Bank.Id, null));
        Fails(new(PaymentKind.Cash, new DateOnly(2026, 12, 11), 30m, null, null, Guid.NewGuid()));
        Fails(new(PaymentKind.Cash, new DateOnly(2026, 12, 11), 30m, null, null, null), Guid.NewGuid());

        // A closed year cannot receive a cash booking; nothing is half written.
        c.Db.FiscalYears.Add(new FiscalYear { Year = 2025, ClosedAt = c.Clock.Now, ClosedBy = "praesident" });
        await c.Db.SaveChangesAsync();
        Assert.Contains("abgeschlossen", Fails(new(PaymentKind.Cash, new DateOnly(2025, 12, 30), 30m, null, null, null)).Message);

        c.Db.ChangeTracker.Clear();
        Assert.Equal(0m, (await c.Db.FeeClaims.FindAsync(c.Anna.Id))!.PaidAmount);
        Assert.Equal(0, await c.Db.FeePayments.CountAsync());
        Assert.Equal(0, await c.Db.CashEntries.CountAsync());
    }

    [Fact]
    public async Task Cash_payment_needs_a_cash_box()
    {
        var c = await SetupAsync(withBox: false);
        var ex = await Assert.ThrowsAsync<DomainException>(() => c.Payments.RecordAsync(c.Anna.Id, new(PaymentKind.Cash, new DateOnly(2026, 12, 11), 30m, null, null, null)));
        Assert.Contains("keine Kassa", ex.Message);
    }

    [Fact]
    public async Task Imported_bank_line_can_be_linked_to_a_recorded_bank_payment()
    {
        var c = await SetupAsync();
        var p = await c.Payments.RecordAsync(c.Max.Id, new(PaymentKind.Bank, new DateOnly(2026, 12, 9), 40m, "laut Online-Banking", null, null));

        // The statement arrives later; the claim is already paid, so the line lands in the queue.
        await c.Fees.ImportAsync(BankCsv.Parse(Csv("09.12.2026;40,00;Max Beispiel;;Beitrag"), Format).Transactions);
        var line = await c.Db.BankTransactions.SingleAsync(t => t.MatchedClaimId == null);

        await c.Payments.LinkBankTransactionAsync(line.Id, p.Id);
        Assert.Equal(c.Max.Id, line.MatchedClaimId);
        Assert.Equal(line.Id, p.BankTransactionId);
        Assert.Equal(40m, c.Max.PaidAmount); // not paid twice
        var entry = await c.Db.CashEntries.SingleAsync(e => e.BankTransactionId == line.Id);
        Assert.Equal(CashCategories.Fees, entry.Category);
        Assert.Equal(c.Max.Id, entry.FeeClaimId);
        await Assert.ThrowsAsync<DomainException>(() => c.Payments.LinkBankTransactionAsync(line.Id, p.Id));
    }
}
