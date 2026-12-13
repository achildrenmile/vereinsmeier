using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Cash;

public sealed record BalanceInput(decimal? StatementBalance, bool UseImported);

public sealed record AcknowledgeInput(string Note);

/// <summary>Year-end statement and balance check against the bank statement (UC-K-03).</summary>
public sealed class YearEndService(VereinsDb db, ICurrentActor actor, TimeProvider clock)
{
    public async Task<YearStatement> StatementAsync(int year, CancellationToken ct = default)
    {
        var to = new DateOnly(year, 12, 31);
        var accounts = await db.CashAccounts.AsNoTracking().ToListAsync(ct);
        var entries = await db.CashEntries.AsNoTracking().Where(e => e.Date <= to).ToListAsync(ct);
        var closed = await db.FiscalYears.AnyAsync(f => f.Year == year, ct);
        return YearStatement.Compute(year, accounts, entries, closed);
    }

    public async Task<List<BalanceCheckLine>> BalanceCheckAsync(int year, CancellationToken ct = default) =>
        await BalanceCheckAsync(await StatementAsync(year, ct), ct);

    public async Task<List<BalanceCheckLine>> BalanceCheckAsync(YearStatement statement, CancellationToken ct = default)
    {
        var checks = await db.YearEndBalances.AsNoTracking().Where(b => b.Year == statement.Year).ToDictionaryAsync(b => b.AccountId, ct);
        var imported = await LatestImportedAsync(statement.Year, ct);
        return statement.Accounts
            .Select(a => BalanceCheck.Line(a, checks.GetValueOrDefault(a.AccountId), imported.GetValueOrDefault(a.AccountId)))
            .ToList();
    }

    /// <summary>Records the balance according to the bank statement (or cash count) at year end, typed in or taken from the last import.</summary>
    public Task<BalanceCheckLine> RecordAsync(int year, Guid accountId, BalanceInput input, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        await EnsureOpenAsync(year, ct);
        var statement = await StatementAsync(year, ct);
        var account = statement.Accounts.FirstOrDefault(a => a.AccountId == accountId) ?? throw new DomainException("Konto nicht gefunden.");

        decimal amount;
        DateOnly date;
        BalanceSource source;
        if (input.UseImported)
        {
            var imported = (await LatestImportedAsync(year, ct)).GetValueOrDefault(accountId)
                ?? throw new DomainException($"Für {account.Name} gibt es keinen importierten Kontoauszug aus {year}.");
            (amount, date, source) = (imported.Amount, imported.Date, BalanceSource.Camt053);
        }
        else
        {
            amount = input.StatementBalance ?? throw new DomainException("Kontostand laut Auszug ist Pflicht.");
            InputRules.RequireAmount(amount, "Kontostand");
            (date, source) = (new DateOnly(year, 12, 31), BalanceSource.Manual);
        }

        var check = await db.YearEndBalances.FirstOrDefaultAsync(b => b.Year == year && b.AccountId == accountId, ct);
        if (check is null)
        {
            check = new YearEndBalance { Year = year, AccountId = accountId };
            db.YearEndBalances.Add(check);
        }
        check.StatementBalance = amount;
        check.StatementDate = date;
        check.Source = source;
        check.RecordedBy = actor.Name;
        check.RecordedAt = clock.GetUtcNow();
        // A new balance needs a new acknowledgement.
        check.AcknowledgedDifference = null;
        check.AcknowledgedNote = null;
        check.AcknowledgedBy = null;
        check.AcknowledgedAt = null;
        await db.SaveChangesAsync(ct);
        return BalanceCheck.Line(account, check, null);
    }, ct);

    /// <summary>Accepts the current difference with an explanation, so the year can be closed nonetheless.</summary>
    public Task<BalanceCheckLine> AcknowledgeAsync(int year, Guid accountId, string note, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        if (string.IsNullOrWhiteSpace(note)) throw new DomainException("Bitte die Differenz begründen.");
        await EnsureOpenAsync(year, ct);
        var statement = await StatementAsync(year, ct);
        var account = statement.Accounts.FirstOrDefault(a => a.AccountId == accountId) ?? throw new DomainException("Konto nicht gefunden.");
        var check = await db.YearEndBalances.FirstOrDefaultAsync(b => b.Year == year && b.AccountId == accountId, ct)
            ?? throw new DomainException("Zuerst den Kontostand laut Auszug erfassen.");
        var difference = BalanceCheck.Difference(check.StatementBalance, account.Closing);
        if (difference == 0) throw new DomainException("Es gibt keine Differenz.");
        check.AcknowledgedDifference = difference;
        check.AcknowledgedNote = note.Trim();
        check.AcknowledgedBy = actor.Name;
        check.AcknowledgedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return BalanceCheck.Line(account, check, null);
    }, ct);

    /// <summary>Stores closing balances from an imported camt.053 for the main bank account (the account imports are booked to).</summary>
    public Task<int> RecordStatementBalancesAsync(IEnumerable<StatementBalance> balances, CancellationToken ct = default) => BookingLock.ExclusiveAsync(db, async () =>
    {
        var bank = await db.CashAccounts.FirstOrDefaultAsync(a => a.IsMainBank, ct);
        if (bank is null) return 0;
        var n = 0;
        foreach (var b in balances)
        {
            InputRules.RequireAmount(b.Amount, "Kontostand");
            InputRules.RequireDate(b.Date, "Datum des Kontostands");
            if (await db.BankStatementBalances.AnyAsync(x => x.AccountId == bank.Id && x.Date == b.Date, ct)
                || db.BankStatementBalances.Local.Any(x => x.AccountId == bank.Id && x.Date == b.Date))
                continue;
            db.BankStatementBalances.Add(new BankStatementBalance
            {
                AccountId = bank.Id, Iban = b.Iban, Date = b.Date, Amount = b.Amount, ImportedAt = clock.GetUtcNow(), ImportedBy = actor.Name,
            });
            n++;
        }
        await db.SaveChangesAsync(ct);
        return n;
    }, ct);

    private async Task<Dictionary<Guid, ImportedBalance>> LatestImportedAsync(int year, CancellationToken ct)
    {
        var from = new DateOnly(year, 1, 1);
        var to = new DateOnly(year, 12, 31);
        var rows = await db.BankStatementBalances.AsNoTracking().Where(b => b.Date >= from && b.Date <= to).ToListAsync(ct);
        return rows.GroupBy(b => b.AccountId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(b => b.Date).Select(b => new ImportedBalance(b.Date, b.Amount)).First());
    }

    private async Task EnsureOpenAsync(int year, CancellationToken ct)
    {
        if (await db.FiscalYears.AnyAsync(f => f.Year == year, ct))
            throw new DomainException($"Das Jahr {year} ist abgeschlossen und kann nicht mehr geändert werden.");
    }
}
