using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

/// <summary>Two people book the same thing at the same moment.</summary>
[Trait("Category", "Integration")]
public class ParallelBookingTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly DateOnly Day = new(2026, 12, 10);

    private static async Task<(FeeClaim Claim, CashAccount Bank, CashAccount Box)> SeedAsync(TestDatabase t)
    {
        var bank = await t.AddAsync(new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningDate = new DateOnly(2026, 1, 1), IsMainBank = true });
        var box = await t.AddAsync(new CashAccount { Name = "Handkassa", Kind = AccountKind.Cash, OpeningDate = new DateOnly(2026, 1, 1) });
        var member = await t.AddAsync(new Member { FirstName = "Anna", LastName = "Musterfrau", Email = "anna@example.org", Number = 1, Status = MemberStatus.Active });
        var claim = await t.AddAsync(new FeeClaim { MemberId = member.Id, Year = 2026, Category = "single", Amount = 30m, DueDate = Day, Reference = "MV-2026-0001" });
        return (claim, bank, box);
    }

    private static BankTransaction Credit(string id, decimal amount = 30m, string? text = null) =>
        new() { ExternalId = id, BookingDate = Day, Amount = amount, RemittanceInfo = text };

    [Fact]
    public async Task One_cash_payment_recorded_twice_at_once_is_booked_once()
    {
        var t = await TestDatabase.CreateAsync(pg);
        var (claim, _, _) = await SeedAsync(t);
        Task Pay(Vereinsmeier.Api.Platform.VereinsDb db) => t.Payments(db).RecordAsync(claim.Id, new(PaymentKind.Cash, Day, 30m, null, null, null));

        var errors = await t.AtOnceAsync(Pay, Pay);

        Assert.Equal("DomainException: Die Forderung ist nicht mehr offen.", Assert.Single(errors, e => e is not null));
        Assert.Equal(30m, (await t.ReadAsync(db => db.FeeClaims.SingleAsync())).PaidAmount);
        Assert.Equal(1, await t.ReadAsync(db => db.FeePayments.CountAsync()));
        Assert.Equal(30m, await t.ReadAsync(db => db.CashEntries.SumAsync(e => e.Amount)));
    }

    [Fact]
    public async Task Partial_payments_at_once_both_count()
    {
        var t = await TestDatabase.CreateAsync(pg);
        var (claim, _, _) = await SeedAsync(t);
        var credit = await t.AddAsync(Credit("c", 10m));

        var errors = await t.AtOnceAsync(
            db => t.Payments(db).RecordAsync(claim.Id, new(PaymentKind.Cash, Day, 20m, null, null, null)),
            db => t.Fees(db).AssignAsync(credit.Id, claim.Id));

        Assert.All(errors, Assert.Null);
        var after = await t.ReadAsync(db => db.FeeClaims.SingleAsync());
        Assert.Equal((30m, ClaimStatus.Paid), (after.PaidAmount, after.Status));
    }

    [Fact]
    public async Task Import_and_payment_at_once_both_count()
    {
        var t = await TestDatabase.CreateAsync(pg);
        var (claim, _, _) = await SeedAsync(t);

        var errors = await t.AtOnceAsync(
            db => t.Payments(db).RecordAsync(claim.Id, new(PaymentKind.Cash, Day, 10m, null, null, null)),
            db => t.Fees(db).ImportAsync([Credit("i", 5m, "MV-2026-0001")]));

        Assert.All(errors, Assert.Null);
        Assert.Equal(15m, (await t.ReadAsync(db => db.FeeClaims.SingleAsync())).PaidAmount);
    }

    [Fact]
    public async Task The_same_statement_imported_twice_at_once_is_read_once()
    {
        var t = await TestDatabase.CreateAsync(pg);
        await SeedAsync(t);

        var errors = await t.AtOnceAsync(
            db => t.Fees(db).ImportAsync([Credit("same", 30m, "MV-2026-0001")]),
            db => t.Fees(db).ImportAsync([Credit("same", 30m, "MV-2026-0001")]));

        Assert.All(errors, Assert.Null);
        Assert.Equal(30m, (await t.ReadAsync(db => db.FeeClaims.SingleAsync())).PaidAmount);
        Assert.Equal(1, await t.ReadAsync(db => db.CashEntries.CountAsync()));
    }

    [Fact]
    public async Task A_paid_claim_takes_no_second_credit()
    {
        var t = await TestDatabase.CreateAsync(pg);
        var (claim, _, _) = await SeedAsync(t);
        var (first, second) = (await t.AddAsync(Credit("1")), await t.AddAsync(Credit("2")));

        var errors = await t.AtOnceAsync(db => t.Fees(db).AssignAsync(first.Id, claim.Id), db => t.Fees(db).AssignAsync(second.Id, claim.Id));

        Assert.Equal("DomainException: Die Forderung ist nicht mehr offen.", Assert.Single(errors, e => e is not null));
        Assert.Equal(30m, (await t.ReadAsync(db => db.FeeClaims.SingleAsync())).PaidAmount);
        Assert.Equal(1, await t.ReadAsync(db => db.BankTransactions.CountAsync(x => x.MatchedClaimId == null)));
    }

    [Fact]
    public async Task Nothing_gets_into_a_year_while_it_is_closed()
    {
        var t = await TestDatabase.CreateAsync(pg);
        var box = await t.AddAsync(new CashAccount { Name = "Handkassa", Kind = AccountKind.Cash, OpeningDate = new DateOnly(2026, 1, 1) });

        var errors = await t.AtOnceAsync(
            db => t.Cash(db).AddAsync(new(box.Id, Day, 5m, CashCategories.Uncategorized, null, "Spende", null)),
            db => t.Cash(db, "praesident").CloseAsync(2026));

        // Whoever comes second sees the work of the first: the open line stops the closing, or the closed year the line.
        Assert.Single(errors, e => e is not null);
        Assert.StartsWith("DomainException", errors.Single(e => e is not null));
        Assert.NotEqual(await t.ReadAsync(db => db.FiscalYears.AnyAsync()), await t.ReadAsync(db => db.CashEntries.AnyAsync()));
    }

    [Fact]
    public async Task A_bank_line_gets_one_receipt_and_the_other_stays_open_with_its_file()
    {
        var t = await TestDatabase.CreateAsync(pg);
        await SeedAsync(t);
        var debit = await t.AddAsync(new BankTransaction { ExternalId = "d", BookingDate = Day, Amount = -12.5m });
        async Task<Receipt> Ingest(byte n)
        {
            await using var db = t.Db();
            return (await t.Receipts(db).IngestAsync(new($"b{n}.pdf", "application/pdf", [.. "%PDF-1.4\n"u8, n]), ReceiptSource.Upload, "kassier", "Bank")).Receipt!;
        }
        var (a, b) = (await Ingest(1), await Ingest(2));
        Func<Vereinsmeier.Api.Platform.VereinsDb, Task> Confirm(Receipt r) =>
            db => t.Receipts(db).ConfirmAsync(r.Id, new(Day, 12.5m, "Bank", "Spesen", debit.Id));

        var errors = await t.AtOnceAsync(Confirm(a), Confirm(b));

        Assert.Equal("DomainException: Diese Bankbuchung hat bereits einen Beleg.", Assert.Single(errors, e => e is not null));
        var receipts = await t.ReadAsync(db => db.Receipts.ToListAsync());
        Assert.Single(receipts, r => r.Status == ReceiptStatus.Pending && r.BankTransactionId is null);
        Assert.All(receipts, r => Assert.True(File.Exists(Path.Combine(t.Root, r.StorageKey)), r.StorageKey));
    }

    [Fact]
    public async Task Failed_confirmation_keeps_the_file_where_the_receipt_says()
    {
        var t = await TestDatabase.CreateAsync(pg);
        await using var db = t.Db();
        var r = (await t.Receipts(db).IngestAsync(new("b.pdf", "application/pdf", "%PDF-1.4"u8.ToArray()), ReceiptSource.Upload, "kassier", "Bank")).Receipt!;
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE receipts ADD CONSTRAINT refuse CHECK (status <> 'Confirmed')");

        await Assert.ThrowsAnyAsync<Exception>(() => t.Receipts(db).ConfirmAsync(r.Id, new(Day, 12.5m, "Bank", null, null)));

        var stored = await t.ReadAsync(x => x.Receipts.SingleAsync());
        Assert.Equal(ReceiptStatus.Pending, stored.Status);
        Assert.True(File.Exists(Path.Combine(t.Root, stored.StorageKey)));
        Assert.Single(Directory.GetFiles(t.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Failed_save_does_not_block_the_next_attempt()
    {
        var t = await TestDatabase.CreateAsync(pg);
        IncomingFile file = new("b.pdf", "application/pdf", "%PDF-1.4"u8.ToArray());
        await using (var db = t.Db())
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE receipts ADD CONSTRAINT refuse CHECK (false)");
            await Assert.ThrowsAnyAsync<Exception>(() => t.Receipts(db).IngestAsync(file, ReceiptSource.Upload, "kassier", "Bank"));
            Assert.Empty(Directory.GetFiles(t.Root, "*", SearchOption.AllDirectories));
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE receipts DROP CONSTRAINT refuse");
        }
        await using var again = t.Db();
        Assert.NotNull((await t.Receipts(again).IngestAsync(file, ReceiptSource.Upload, "kassier", "Bank")).Receipt);
    }
}
