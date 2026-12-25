using Vereinsmeier.Api.Cash;

namespace Vereinsmeier.Tests;

public class YearStatementOpeningDateTests
{
    private static CashEntry E(CashAccount a, DateOnly date, decimal amount, string category, EntryStatus status = EntryStatus.Approved) =>
        new() { AccountId = a.Id, Date = date, Amount = amount, Category = category, Status = status };

    [Fact]
    public void Income_before_the_opening_date_does_not_count()
    {
        var account = new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningBalance = 0m, OpeningDate = new DateOnly(2026, 3, 1) };
        var entries = new[] { E(account, new DateOnly(2026, 2, 1), 100m, "Spenden") };

        var s = YearStatement.Compute(2026, [account], entries, closed: false);

        Assert.Equal(0m, s.Income);
        var line = Assert.Single(s.Accounts);
        Assert.Equal(0m, line.Income);
        Assert.Equal(s.Accounts.Sum(a => a.Income), s.Income);
        Assert.Equal(s.Accounts.Sum(a => a.Expense), s.Expense);
    }

    [Fact]
    public void Expense_before_the_opening_date_does_not_count()
    {
        var account = new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningBalance = 0m, OpeningDate = new DateOnly(2026, 3, 1) };
        var entries = new[] { E(account, new DateOnly(2026, 2, 1), -80m, "Material") };

        var s = YearStatement.Compute(2026, [account], entries, closed: false);

        Assert.Equal(0m, s.Expense);
        var line = Assert.Single(s.Accounts);
        Assert.Equal(0m, line.Expense);
        Assert.Equal(s.Accounts.Sum(a => a.Income), s.Income);
        Assert.Equal(s.Accounts.Sum(a => a.Expense), s.Expense);
    }

    [Fact]
    public void Entries_from_the_opening_date_on_count()
    {
        var account = new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningBalance = 0m, OpeningDate = new DateOnly(2026, 3, 1) };
        var entries = new[]
        {
            E(account, new DateOnly(2026, 3, 1), 100m, "Spenden"),
            E(account, new DateOnly(2026, 3, 2), -30m, "Material"),
        };

        var s = YearStatement.Compute(2026, [account], entries, closed: false);

        Assert.Equal(100m, s.Income);
        Assert.Equal(30m, s.Expense);
    }

    [Fact]
    public void Totals_match_the_account_lines_with_two_accounts()
    {
        var early = new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningBalance = 0m, OpeningDate = new DateOnly(2026, 1, 1) };
        var late = new CashAccount { Name = "Sparbuch", Kind = AccountKind.Bank, OpeningBalance = 0m, OpeningDate = new DateOnly(2026, 6, 1) };
        var entries = new[]
        {
            E(early, new DateOnly(2026, 2, 1), 100m, "Spenden"),
            E(late, new DateOnly(2026, 3, 1), 50m, "Spenden"), // before the opening date, does not count
            E(late, new DateOnly(2026, 7, 1), -20m, "Material"),
        };

        var s = YearStatement.Compute(2026, [early, late], entries, closed: false);

        Assert.Equal(2, s.Accounts.Count);
        Assert.Equal(100m, s.Income);
        Assert.Equal(20m, s.Expense);
        Assert.Equal(s.Accounts.Sum(a => a.Income), s.Income);
        Assert.Equal(s.Accounts.Sum(a => a.Expense), s.Expense);
        Assert.Equal(s.Accounts.Sum(a => a.Categories.Sum(c => c.Income)), s.Categories.Sum(c => c.Income));
        Assert.Equal(s.Accounts.Sum(a => a.Categories.Sum(c => c.Expense)), s.Categories.Sum(c => c.Expense));
    }

    [Fact]
    public void Account_opened_after_the_year_end_is_not_part_of_it()
    {
        var later = new CashAccount { Name = "Sparbuch", Kind = AccountKind.Bank, OpeningBalance = 5m, OpeningDate = new DateOnly(2027, 1, 1) };
        var entries = new[] { E(later, new DateOnly(2026, 12, 1), 999m, "Spenden") };

        var s = YearStatement.Compute(2026, [later], entries, closed: false);

        Assert.Empty(s.Accounts);
        Assert.Empty(s.Categories);
        Assert.Equal(0m, s.Income);
        Assert.Equal(0m, s.Expense);
    }

    [Fact]
    public void Opening_balance_still_carries_over()
    {
        var account = new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningBalance = 100m, OpeningDate = new DateOnly(2025, 1, 1) };
        var entries = new[] { E(account, new DateOnly(2025, 11, 1), 50m, "Spenden") };

        var s = YearStatement.Compute(2026, [account], entries, closed: false);

        Assert.Equal(150m, Assert.Single(s.Accounts).Opening);
    }
}