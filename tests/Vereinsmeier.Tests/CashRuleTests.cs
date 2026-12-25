using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

/// <summary>Four-eyes rule, amounts and closed years of the cash book.</summary>
[Trait("Category", "Integration")]
public class CashRuleTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly DateOnly Day = new(2026, 12, 10);

    private static Task<CashAccount> BoxAsync(TestDatabase t) =>
        t.AddAsync(new CashAccount { Name = "Handkassa", Kind = AccountKind.Cash, OpeningDate = new DateOnly(2026, 1, 1) });

    [Theory]
    [InlineData("Ausrüstung", "Umbuchung")]
    [InlineData("Umbuchung", "Ausrüstung")]
    public async Task Large_expense_needs_a_new_approval_when_it_becomes_a_transfer_or_stops_being_one(string before, string after)
    {
        var t = await TestDatabase.CreateAsync(pg);
        var box = await BoxAsync(t);
        await using var db = t.Db();
        await Officers.AddAsync(db, ("paula", "Präsident"), ("vera", "Vizepräsident"));
        var e = await t.Cash(db, "vera").AddAsync(new(box.Id, Day, -250m, before, null, "Antenne", null));
        await t.Approvals(db, "paula").ApproveAsync(e.Id);

        // Not even the person who approved it can do this alone; the one who recorded it is a second person here.
        var changed = await t.Cash(db, "paula").CategorizeAsync(e.Id, $" {after} ", null);
        Assert.Equal((after, EntryStatus.Draft, null), (changed.Category, changed.Status, changed.ApprovedBy));
        await Assert.ThrowsAsync<DomainException>(() => t.Approvals(db, "paula").ApproveAsync(e.Id));
        Assert.Equal(EntryStatus.Approved, (await t.Approvals(db, "vera").ApproveAsync(e.Id)).Status);

        // Paula approved this line before; a new round needs her again.
        await t.Cash(db, "vera").CategorizeAsync(e.Id, before, null);
        await Assert.ThrowsAsync<DomainException>(() => t.Approvals(db, "vera").ApproveAsync(e.Id));
        Assert.Equal(EntryStatus.Approved, (await t.Approvals(db, "paula").ApproveAsync(e.Id)).Status);
        Assert.Equal([0, 1, 2], await db.ExpenseApprovals.OrderBy(a => a.Round).Select(a => a.Round).ToListAsync());
    }

    [Fact]
    public async Task An_approval_given_before_the_line_became_a_transfer_no_longer_counts()
    {
        var t = await TestDatabase.CreateAsync(pg);
        var box = await BoxAsync(t);
        await using var db = t.Db();
        await Officers.AddAsync(db, ("paula", "Präsident"), ("vera", "Vizepräsident"));
        var e = await t.Cash(db, "karl").AddAsync(new(box.Id, Day, -250m, "Ausrüstung", null, "Antenne", null));
        Assert.Equal(EntryStatus.Draft, (await t.Approvals(db, "paula").ApproveAsync(e.Id)).Status);
        await t.Cash(db, "karl").CategorizeAsync(e.Id, CashCategories.Transfer, null);
        Assert.Equal(EntryStatus.Draft, (await t.Approvals(db, "vera").ApproveAsync(e.Id)).Status);
        Assert.Equal(EntryStatus.Approved, (await t.Approvals(db, "paula").ApproveAsync(e.Id)).Status);
    }

    [Fact]
    public async Task Other_categories_and_small_transfers_stay_approved()
    {
        var t = await TestDatabase.CreateAsync(pg);
        var box = await BoxAsync(t);
        await using var db = t.Db();
        await Officers.AddAsync(db, ("paula", "Präsident"), ("vera", "Vizepräsident"));
        var large = await t.Cash(db, "vera").AddAsync(new(box.Id, Day, -250m, "Ausrüstung", null, "Antenne", null));
        await t.Approvals(db, "paula").ApproveAsync(large.Id);
        Assert.Equal(EntryStatus.Approved, (await t.Cash(db).CategorizeAsync(large.Id, "Material", null)).Status);
        var small = await t.Cash(db).AddAsync(new(box.Id, Day, -100m, CashCategories.Uncategorized, null, "Wechselgeld", null));
        Assert.Equal(EntryStatus.Approved, (await t.Cash(db).CategorizeAsync(small.Id, CashCategories.Transfer, null)).Status);
        await Assert.ThrowsAsync<DomainException>(() => t.Cash(db).CategorizeAsync(small.Id, " ", null));
        await Assert.ThrowsAsync<DomainException>(() => t.Cash(db).CategorizeAsync(small.Id, "Material", Guid.NewGuid()));
    }

    [Fact]
    public async Task Receipt_does_not_turn_a_bank_line_into_a_transfer()
    {
        var t = await TestDatabase.CreateAsync(pg);
        await t.AddAsync(new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningDate = new DateOnly(2026, 1, 1), IsMainBank = true });
        await using var db = t.Db();
        var debit = new BankTransaction { ExternalId = "d", BookingDate = Day, Amount = -250m };
        await t.Fees(db).ImportAsync([debit]);
        var r = (await t.Receipts(db).IngestAsync(new("b.pdf", "application/pdf", "%PDF-1.4"u8.ToArray()), ReceiptSource.Upload, "kassier", "Bank")).Receipt!;
        await t.Receipts(db).ConfirmAsync(r.Id, new(Day, 250m, "Bank", " Umbuchung ", debit.Id));
        var line = await t.ReadAsync(x => x.CashEntries.SingleAsync());
        Assert.Equal((CashCategories.Uncategorized, r.Id), (line.Category, line.ReceiptId!.Value));
    }

    [Theory]
    [InlineData("0.001")]
    [InlineData("12.345")]
    [InlineData("99999999999.99")]
    [InlineData("-99999999999.99")]
    public async Task Amounts_have_two_decimals_and_a_limit(string amount)
    {
        var t = await TestDatabase.CreateAsync(pg);
        var box = await BoxAsync(t);
        await using var db = t.Db();
        await t.AddAsync(new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningDate = new DateOnly(2026, 1, 1), IsMainBank = true });
        var value = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        await Assert.ThrowsAsync<DomainException>(() => t.Cash(db).AddAsync(new(box.Id, Day, value, "Material", null, "x", null)));
        await Assert.ThrowsAsync<DomainException>(() => new YearEndService(db, new SwitchableActor("kassier"), t.Clock).RecordAsync(2026, box.Id, new(value, false)));
        await Assert.ThrowsAsync<DomainException>(() => t.Fees(db).ImportAsync([new BankTransaction { ExternalId = "a", BookingDate = Day, Amount = value }]));
        var r = (await t.Receipts(db).IngestAsync(new("b.pdf", "application/pdf", "%PDF-1.4"u8.ToArray()), ReceiptSource.Upload, "kassier", "Bank")).Receipt!;
        await Assert.ThrowsAsync<DomainException>(() => t.Receipts(db).ConfirmAsync(r.Id, new(Day, value, "Bank", null, null)));
        Assert.Empty(await t.ReadAsync(x => x.CashEntries.ToListAsync()));
    }

    [Fact]
    public async Task Assigning_a_credit_leaves_the_books_of_a_closed_year_alone()
    {
        var t = await TestDatabase.CreateAsync(pg);
        await t.AddAsync(new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningDate = new DateOnly(2026, 1, 1), IsMainBank = true });
        var claim = await t.AddAsync(new FeeClaim { MemberId = Guid.NewGuid(), Year = 2027, Category = "single", Amount = 30m, DueDate = Day, Reference = "MV-2027-0001" });
        await using var db = t.Db();
        var credit = new BankTransaction { ExternalId = "c", BookingDate = Day, Amount = 30m };
        await t.Fees(db).ImportAsync([credit]);
        await t.Cash(db).CategorizeAsync((await db.CashEntries.SingleAsync()).Id, "Spenden", null);
        await t.AddAsync(new FiscalYear { Year = 2026 });

        await t.Fees(db).AssignAsync(credit.Id, claim.Id);

        Assert.Equal(ClaimStatus.Paid, (await t.ReadAsync(x => x.FeeClaims.SingleAsync())).Status);
        Assert.Equal(("Spenden", null), await t.ReadAsync(async x => { var e = await x.CashEntries.SingleAsync(); return (e.Category, e.FeeClaimId); }));
    }
}
