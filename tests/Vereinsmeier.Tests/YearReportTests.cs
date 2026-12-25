using Vereinsmeier.Api.Cash;

namespace Vereinsmeier.Tests;

/// <summary>The year report of the cash page is the year statement plus the open points (no database).</summary>
public class YearReportTests
{
    private static readonly CashAccount Bank = new() { Name = "Girokonto", Kind = AccountKind.Bank, OpeningBalance = 10m, OpeningDate = new DateOnly(2026, 3, 1) };
    private static readonly CashAccount Later = new() { Name = "Sparbuch", Kind = AccountKind.Bank, OpeningBalance = 7m, OpeningDate = new DateOnly(2027, 1, 1) };

    private static CashEntry E(DateOnly date, decimal amount, string category) =>
        new() { AccountId = Bank.Id, Date = date, Amount = amount, Category = category, Status = EntryStatus.Approved };

    [Fact]
    public void Entries_before_the_opening_date_are_open_points_but_not_money()
    {
        CashEntry[] entries =
        [
            E(new DateOnly(2026, 2, 1), 100m, "Spenden"),
            E(new DateOnly(2026, 2, 2), -20m, CashCategories.Uncategorized),
            E(new DateOnly(2026, 4, 1), 40m, "Spenden"),
        ];
        var statement = YearStatement.Compute(2026, [Bank, Later], entries, closed: false);

        var report = CashService.ToReport(statement, entries);

        Assert.Equal((40m, 0m, 40m), (report.Income, report.Expense, report.Result));
        Assert.Equal([new CategoryLine("Spenden", 40m, 0m)], report.Categories);
        Assert.Equal([new AccountLine(Bank.Id, "Girokonto", 10m, 50m)], report.Accounts); // the later account is left out
        Assert.Equal((1, 1), (report.Uncategorized, report.WithoutReceipt));
    }
}
