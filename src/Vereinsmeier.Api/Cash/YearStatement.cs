using System.Globalization;

namespace Vereinsmeier.Api.Cash;

public sealed record StatementCategory(string Category, decimal Income, decimal Expense)
{
    public decimal Net => Income - Expense;
}

public sealed record StatementAccount(Guid AccountId, string Name, AccountKind Kind, decimal Opening, decimal Income, decimal Expense,
    decimal Transfers, decimal Closing, IReadOnlyList<StatementCategory> Categories);

/// <summary>Einnahmen-Ausgaben-Rechnung of one year: totals per category and per account with opening and closing balances.</summary>
public sealed record YearStatement(int Year, IReadOnlyList<StatementCategory> Categories, IReadOnlyList<StatementAccount> Accounts,
    decimal Income, decimal Expense, int Drafts, bool Closed)
{
    public decimal Result => Income - Expense;
    public decimal Opening => Accounts.Sum(a => a.Opening);
    public decimal Closing => Accounts.Sum(a => a.Closing);

    private static readonly StringComparer Order = StringComparer.Create(CultureInfo.GetCultureInfo("de-AT"), true);

    /// <summary>
    /// Computes the statement from all entries up to the end of the year. Only approved entries count;
    /// transfers between accounts change balances but are neither income nor expense.
    /// Entries booked before an account's opening date do not count.
    /// </summary>
    public static YearStatement Compute(int year, IEnumerable<CashAccount> accounts, IEnumerable<CashEntry> entries, bool closed)
    {
        var from = new DateOnly(year, 1, 1);
        var to = new DateOnly(year, 12, 31);
        var all = entries.Where(e => e.Date <= to).ToList();
        var inYear = all.Where(e => e.Date >= from).ToList();
        // Only accounts part of the statement count, and only entries from their opening date on,
        // so the totals never exceed the sum of the account lines.
        var openings = accounts.Where(a => a.OpeningDate <= to).ToDictionary(a => a.Id, a => a.OpeningDate);
        var approved = inYear.Where(e => e.Status == EntryStatus.Approved
            && openings.TryGetValue(e.AccountId, out var opened) && e.Date >= opened).ToList();

        static List<StatementCategory> Group(IEnumerable<CashEntry> list) => list
            .Where(e => e.Category != CashCategories.Transfer)
            .GroupBy(e => e.Category)
            .Select(g => new StatementCategory(g.Key, g.Where(e => e.Amount > 0).Sum(e => e.Amount), -g.Where(e => e.Amount < 0).Sum(e => e.Amount)))
            .OrderBy(c => c.Category, Order)
            .ToList();

        var accountLines = new List<StatementAccount>();
        // Accounts opened after the year are not part of it.
        foreach (var a in accounts.Where(a => a.OpeningDate <= to).OrderBy(a => a.Name, Order))
        {
            var before = all.Where(e => e.AccountId == a.Id && e.Status == EntryStatus.Approved && e.Date < from && e.Date >= a.OpeningDate).Sum(e => e.Amount);
            var opening = a.OpeningBalance + before;
            var during = approved.Where(e => e.AccountId == a.Id && e.Date >= a.OpeningDate).ToList();
            var categories = Group(during);
            var transfers = during.Where(e => e.Category == CashCategories.Transfer).Sum(e => e.Amount);
            var income = categories.Sum(c => c.Income);
            var expense = categories.Sum(c => c.Expense);
            accountLines.Add(new StatementAccount(a.Id, a.Name, a.Kind, opening, income, expense, transfers, opening + during.Sum(e => e.Amount), categories));
        }

        var totals = Group(approved);
        return new YearStatement(year, totals, accountLines, totals.Sum(c => c.Income), totals.Sum(c => c.Expense),
            inYear.Count(e => e.Status == EntryStatus.Draft), closed);
    }
}

public sealed record BalanceCheckLine(Guid AccountId, string Name, AccountKind Kind, decimal BookBalance,
    decimal? StatementBalance, DateOnly? StatementDate, BalanceSource? Source, string? RecordedBy,
    string? AcknowledgedNote, string? AcknowledgedBy, ImportedBalance? Imported)
{
    /// <summary>Statement minus book balance; null while no statement balance is recorded.</summary>
    public decimal? Difference => StatementBalance - BookBalance;
    public bool Acknowledged { get; init; }
    public bool Ok => Difference == 0 || (Difference is not null && Acknowledged);
}

public sealed record ImportedBalance(DateOnly Date, decimal Amount);

public static class BalanceCheck
{
    public static decimal Difference(decimal statementBalance, decimal bookBalance) => statementBalance - bookBalance;

    /// <summary>An acknowledgement only covers the very difference it was given for.</summary>
    public static bool IsAcknowledged(YearEndBalance? check, decimal bookBalance) =>
        check?.AcknowledgedDifference is { } ack && ack == Difference(check.StatementBalance, bookBalance);

    public static BalanceCheckLine Line(StatementAccount account, YearEndBalance? check, ImportedBalance? imported) =>
        new(account.AccountId, account.Name, account.Kind, account.Closing, check?.StatementBalance, check?.StatementDate, check?.Source,
            check?.RecordedBy, IsAcknowledged(check, account.Closing) ? check!.AcknowledgedNote : null,
            IsAcknowledged(check, account.Closing) ? check!.AcknowledgedBy : null, imported)
        { Acknowledged = IsAcknowledged(check, account.Closing) };

    /// <summary>
    /// Reasons that prevent closing the year: every bank account needs a statement balance, and every recorded
    /// balance (bank or cash count) must match the books or have its difference acknowledged.
    /// </summary>
    public static List<string> Blockers(int year, IEnumerable<BalanceCheckLine> lines)
    {
        var de = CultureInfo.GetCultureInfo("de-AT");
        var result = new List<string>();
        foreach (var l in lines)
        {
            if (l.StatementBalance is null)
            {
                if (l.Kind == AccountKind.Bank)
                    result.Add($"{l.Name}: Kontoauszugsstand zum Jahresende {year} fehlt.");
                continue;
            }
            if (!l.Ok)
                result.Add($"{l.Name}: Differenz {l.Difference!.Value.ToString("0.00", de)} € zum Kontoauszug ist nicht bestätigt.");
        }
        return result;
    }
}
