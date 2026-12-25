using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public sealed class SwitchableActor(string name) : ICurrentActor
{
    public string Name { get; set; } = name;
    public string? Account => Name;
}

[Trait("Category", "Integration")]
public class CashTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly ClubOptions Club = new() { Name = "Musterverein", Iban = "AT611904300234573201", ApprovalThreshold = 100m };

    private async Task<(VereinsDb Db, CashService Cash, SwitchableActor Actor, CashAccount Bank, CashAccount Box)> SetupAsync()
    {
        // After the end of the year, so that it can be closed.
        var clock = new FixedClock(new DateTimeOffset(2027, 1, 7, 10, 0, 0, TimeSpan.Zero));
        var actor = new SwitchableActor("kassier");
        var connection = pg.NewDatabase("c");
        var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(connection).UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(actor, clock)).Options);
        var bank = new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningBalance = 500m, OpeningDate = new DateOnly(2026, 1, 1), IsMainBank = true };
        var box = new CashAccount { Name = "Handkassa", Kind = AccountKind.Cash, OpeningBalance = 50m, OpeningDate = new DateOnly(2026, 1, 1) };
        db.CashAccounts.AddRange(bank, box);
        await db.SaveChangesAsync();
        return (db, new CashService(db, actor, clock, Options.Create(Club)), actor, bank, box);
    }

    [Fact]
    public async Task Large_expense_needs_a_second_person()
    {
        var (db, cash, actor, bank, _) = await SetupAsync();
        var small = await cash.AddAsync(new(bank.Id, new DateOnly(2026, 3, 1), -40m, "Material", "Baumarkt", "Kabel", null));
        Assert.Equal(EntryStatus.Approved, small.Status);

        var big = await cash.AddAsync(new(bank.Id, new DateOnly(2026, 3, 2), -250m, "Ausrüstung", "Funkhandel", "Antenne", null));
        Assert.Equal(EntryStatus.Draft, big.Status);
        var approvals = new ExpenseApprovalService(db, actor, TimeProvider.System, Options.Create(Club));
        await Officers.AddAsync(db, ("kassier", "Kassier"), ("vize", "Vizepräsident"), ("praesident", "Präsident"));
        await Assert.ThrowsAsync<DomainException>(() => approvals.ApproveAsync(big.Id)); // entered by the same user name

        actor.Name = "vize";
        Assert.Equal(EntryStatus.Draft, (await approvals.ApproveAsync(big.Id)).Status);
        actor.Name = "praesident";
        var approved = await approvals.ApproveAsync(big.Id);
        Assert.Equal(EntryStatus.Approved, approved.Status);
        Assert.Equal("praesident", approved.ApprovedBy);
    }

    [Fact]
    public async Task Report_balances_and_closing_lock_the_year()
    {
        var (db, cash, actor, bank, box) = await SetupAsync();
        await cash.AddAsync(new(box.Id, new DateOnly(2026, 6, 1), 20m, "Spenden", null, "Spendenbox", null));
        await cash.AddAsync(new(bank.Id, new DateOnly(2026, 6, 2), -30m, "Material", "Baumarkt", "Kabel", null));
        var draft = await cash.AddAsync(new(bank.Id, new DateOnly(2026, 6, 3), -150m, "Ausrüstung", null, "Netzteil", null));

        var report = await cash.ReportAsync(2026);
        Assert.Equal(20m, report.Income);
        Assert.Equal(30m, report.Expense);
        Assert.Equal(1, report.Drafts);
        Assert.Equal(470m, report.Accounts.Single(a => a.Name == "Girokonto").Closing);
        Assert.Equal(70m, report.Accounts.Single(a => a.Name == "Handkassa").Closing);
        Assert.Equal(2, report.WithoutReceipt);

        await Assert.ThrowsAsync<DomainException>(() => cash.CloseAsync(2026));
        var approvals = new ExpenseApprovalService(db, actor, TimeProvider.System, Options.Create(Club));
        await Officers.AddAsync(db, ("vize", "Vizepräsident"), ("praesident", "Präsident"));
        foreach (var name in new[] { "vize", "praesident" })
        {
            actor.Name = name;
            await approvals.ApproveAsync(draft.Id);
        }
        await new YearEndService(db, actor, TimeProvider.System).RecordAsync(2026, bank.Id, new(320m, false));
        await cash.CloseAsync(2026);

        await Assert.ThrowsAsync<DomainException>(() =>
            cash.AddAsync(new(bank.Id, new DateOnly(2026, 12, 31), -5m, "Material", null, "nachträglich", null)));
        var next = await cash.ReportAsync(2027);
        Assert.Equal(320m, next.Accounts.Single(a => a.Name == "Girokonto").Opening);

        var csv = Encoding.UTF8.GetString(await cash.ExportCsvAsync(2026));
        Assert.Contains("01.06.2026;Handkassa;20,00;Spenden", csv);
        Assert.Equal(4, csv.Trim().Split('\n').Length);
    }

    [Fact]
    public async Task Report_csv_and_statement_agree_about_entries_before_the_opening_date()
    {
        var (db, cash, actor, bank, _) = await SetupAsync();
        var savings = new CashAccount { Name = "Sparbuch", Kind = AccountKind.Bank, OpeningBalance = 10m, OpeningDate = new DateOnly(2026, 3, 1) };
        var later = new CashAccount { Name = "Neues Konto", Kind = AccountKind.Bank, OpeningBalance = 7m, OpeningDate = new DateOnly(2027, 1, 1) };
        db.CashAccounts.AddRange(savings, later);
        await db.SaveChangesAsync();
        await cash.AddAsync(new(savings.Id, new DateOnly(2026, 2, 1), 100m, "Spenden", null, "zu früh", null));
        await cash.AddAsync(new(savings.Id, new DateOnly(2026, 2, 2), -20m, "Material", null, "auch zu früh", null));
        await cash.AddAsync(new(bank.Id, new DateOnly(2026, 4, 1), 40m, "Spenden", null, "zählt", null));

        var report = await cash.ReportAsync(2026);
        var statement = await new YearEndService(db, actor, TimeProvider.System).StatementAsync(2026);

        Assert.Equal((40m, 0m, 40m), (report.Income, report.Expense, report.Result));
        Assert.Equal((statement.Income, statement.Expense, statement.Result), (report.Income, report.Expense, report.Result));
        Assert.Equal(statement.Accounts.Select(a => (a.AccountId, a.Opening, a.Closing)), report.Accounts.Select(a => (a.AccountId, a.Opening, a.Closing)));
        Assert.DoesNotContain(report.Accounts, a => a.AccountId == later.Id);

        var csv = Encoding.UTF8.GetString(await cash.ExportCsvAsync(2026)).Trim().Split('\n');
        Assert.Equal(2, csv.Count(l => l.Contains(";vor Kontoeröffnung, nicht gerechnet;")));
        Assert.Contains(";freigegeben;", Assert.Single(csv, l => l.Contains("zählt")));
    }

    [Fact]
    public async Task Bank_import_books_fee_payments_and_leaves_the_rest_uncategorized()
    {
        var (db, cash, _, bank, _) = await SetupAsync();
        var claim = new FeeClaim { MemberId = Guid.NewGuid(), Year = 2027, Amount = 30m, Reference = "MV-2027-0001", Category = "single" };
        db.FeeClaims.Add(claim);
        await db.SaveChangesAsync();
        var fees = new FeeService(db, Options.Create(Club), cash);

        await fees.ImportAsync([
            new BankTransaction { ExternalId = "a", BookingDate = new DateOnly(2026, 12, 9), Amount = 30m, RemittanceInfo = "MV-2027-0001" },
            new BankTransaction { ExternalId = "b", BookingDate = new DateOnly(2026, 12, 9), Amount = -12.5m, CounterpartyName = "Bank", RemittanceInfo = "Kontoführung" },
        ]);

        var entries = await db.CashEntries.Where(e => e.AccountId == bank.Id).OrderBy(e => e.Amount).ToListAsync();
        Assert.Equal(2, entries.Count);
        Assert.Equal(CashCategories.Uncategorized, entries[0].Category);
        Assert.Equal(CashCategories.Fees, entries[1].Category);
        Assert.Equal(claim.Id, entries[1].FeeClaimId);
        await Assert.ThrowsAsync<DomainException>(() => cash.CloseAsync(2026));

        // Confirming a receipt for the debit categorises the cash line and links the receipt.
        var debit = await db.BankTransactions.SingleAsync(t => t.Amount < 0);
        var store = new LocalFileStore(Directory.CreateTempSubdirectory("vm-cash").FullName);
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero));
        var receipts = new Vereinsmeier.Api.Receipts.ReceiptService(db, store, clock, new SystemActor());
        var ingest = await receipts.IngestAsync(new("bank.pdf", "application/pdf", "%PDF-1.4"u8.ToArray()), Vereinsmeier.Api.Receipts.ReceiptSource.Upload, "kassier", "Bank 12,50");
        Assert.Equal(debit.Id, ingest.Receipt!.SuggestedBankTransactionId);
        await receipts.ConfirmAsync(ingest.Receipt.Id, new(new DateOnly(2026, 12, 9), 12.5m, "Bank", "Bankspesen", debit.Id));
        var line = await db.CashEntries.SingleAsync(e => e.BankTransactionId == debit.Id);
        Assert.Equal("Bankspesen", line.Category);
        Assert.Equal(ingest.Receipt.Id, line.ReceiptId);
    }

    [Fact]
    public void Formula_injection_in_csv_is_defused()
    {
        // Covered indirectly: values starting with '=' get a leading apostrophe.
        Assert.Equal("'=HYPERLINK(1)", CashService.Csv("=HYPERLINK(1)"));
        Assert.Equal("\"a;b\"", CashService.Csv("a;b"));
    }
}
