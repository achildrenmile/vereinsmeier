using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Cash;

public sealed record EntryInput(Guid AccountId, DateOnly Date, decimal Amount, string Category, string? Counterparty, string Text, Guid? ReceiptId);

public sealed record CategoryLine(string Category, decimal Income, decimal Expense);

public sealed record AccountLine(Guid AccountId, string Name, decimal Opening, decimal Closing);

public sealed record YearReport(int Year, IReadOnlyList<CategoryLine> Categories, decimal Income, decimal Expense, decimal Result,
    IReadOnlyList<AccountLine> Accounts, int Drafts, int Uncategorized, int WithoutReceipt, bool Closed);

public sealed class CashService(VereinsDb db, ICurrentActor actor, TimeProvider clock, IOptions<ClubOptions> club)
{
    private async Task EnsureOpenAsync(int year, CancellationToken ct)
    {
        if (await db.FiscalYears.AnyAsync(f => f.Year == year, ct))
            throw new DomainException($"Das Jahr {year} ist abgeschlossen und kann nicht mehr geändert werden.");
    }

    /// <summary>Expenses above the threshold stay drafts until a second person approves (four-eyes principle).</summary>
    public async Task<CashEntry> AddAsync(EntryInput input, CancellationToken ct = default)
    {
        if (input.Amount == 0) throw new DomainException("Betrag darf nicht 0 sein.");
        if (string.IsNullOrWhiteSpace(input.Category)) throw new DomainException("Kategorie ist Pflicht.");
        _ = await db.CashAccounts.FindAsync([input.AccountId], ct) ?? throw new DomainException("Konto nicht gefunden.");
        await EnsureOpenAsync(input.Date.Year, ct);

        var needsApproval = input.Amount < 0 && -input.Amount > club.Value.ApprovalThreshold;
        var entry = new CashEntry
        {
            AccountId = input.AccountId, Date = input.Date, Amount = input.Amount, Category = input.Category.Trim(),
            Counterparty = input.Counterparty, Text = input.Text, ReceiptId = input.ReceiptId,
            Status = needsApproval ? EntryStatus.Draft : EntryStatus.Approved, CreatedBy = actor.Name,
            ApprovedBy = needsApproval ? null : actor.Name,
        };
        db.CashEntries.Add(entry);
        await db.SaveChangesAsync(ct);
        return entry;
    }

    public async Task<CashEntry> ApproveAsync(Guid id, CancellationToken ct = default)
    {
        var e = await db.CashEntries.FindAsync([id], ct) ?? throw new DomainException("Buchung nicht gefunden.");
        if (e.Status == EntryStatus.Approved) throw new DomainException("Buchung ist bereits freigegeben.");
        if (string.Equals(e.CreatedBy, actor.Name, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("Vier-Augen-Prinzip: Die Freigabe muss eine andere Person machen.");
        await EnsureOpenAsync(e.Date.Year, ct);
        e.Status = EntryStatus.Approved;
        e.ApprovedBy = actor.Name;
        await db.SaveChangesAsync(ct);
        return e;
    }

    public async Task<CashEntry> CategorizeAsync(Guid id, string category, Guid? receiptId, CancellationToken ct = default)
    {
        var e = await db.CashEntries.FindAsync([id], ct) ?? throw new DomainException("Buchung nicht gefunden.");
        await EnsureOpenAsync(e.Date.Year, ct);
        e.Category = category;
        if (receiptId is not null) e.ReceiptId = receiptId;
        await db.SaveChangesAsync(ct);
        return e;
    }

    /// <summary>Books imported bank transactions to the main bank account; matched fee payments get the fee category.</summary>
    public async Task<int> BookBankTransactionsAsync(IEnumerable<BankTransaction> transactions, CancellationToken ct = default)
    {
        var bank = await db.CashAccounts.FirstOrDefaultAsync(a => a.IsMainBank, ct);
        if (bank is null) return 0;
        var closed = await db.FiscalYears.Select(f => f.Year).ToListAsync(ct);
        var n = 0;
        foreach (var t in transactions)
        {
            if (closed.Contains(t.BookingDate.Year)) continue;
            db.CashEntries.Add(new CashEntry
            {
                AccountId = bank.Id, Date = t.BookingDate, Amount = t.Amount,
                Category = t.MatchedClaimId is not null ? CashCategories.Fees : CashCategories.Uncategorized,
                Counterparty = t.CounterpartyName, Text = t.RemittanceInfo ?? "", BankTransactionId = t.Id,
                FeeClaimId = t.MatchedClaimId, Status = EntryStatus.Approved, CreatedBy = "bankimport", ApprovedBy = "bankimport",
            });
            n++;
        }
        return n;
    }

    /// <summary>Income/expense statement with balances and open points for the auditors.</summary>
    public async Task<YearReport> ReportAsync(int year, CancellationToken ct = default)
    {
        var from = new DateOnly(year, 1, 1);
        var to = new DateOnly(year, 12, 31);
        var entries = await db.CashEntries.Where(e => e.Date >= from && e.Date <= to).ToListAsync(ct);
        var approved = entries.Where(e => e.Status == EntryStatus.Approved && e.Category != CashCategories.Transfer).ToList();
        var categories = approved.GroupBy(e => e.Category)
            .Select(g => new CategoryLine(g.Key, g.Where(e => e.Amount > 0).Sum(e => e.Amount), -g.Where(e => e.Amount < 0).Sum(e => e.Amount)))
            .OrderBy(c => c.Category, StringComparer.Create(CultureInfo.GetCultureInfo("de-AT"), true)).ToList();

        var accounts = new List<AccountLine>();
        foreach (var a in await db.CashAccounts.OrderBy(a => a.Name).ToListAsync(ct))
        {
            var before = await db.CashEntries.Where(e => e.AccountId == a.Id && e.Status == EntryStatus.Approved && e.Date < from && e.Date >= a.OpeningDate)
                .SumAsync(e => e.Amount, ct);
            var opening = a.OpeningDate > to ? 0 : a.OpeningBalance + before;
            var during = entries.Where(e => e.AccountId == a.Id && e.Status == EntryStatus.Approved && e.Date >= a.OpeningDate).Sum(e => e.Amount);
            accounts.Add(new AccountLine(a.Id, a.Name, opening, opening + during));
        }

        var income = categories.Sum(c => c.Income);
        var expense = categories.Sum(c => c.Expense);
        return new YearReport(year, categories, income, expense, income - expense, accounts,
            entries.Count(e => e.Status == EntryStatus.Draft),
            entries.Count(e => e.Category == CashCategories.Uncategorized),
            entries.Count(e => e.Amount < 0 && e.ReceiptId is null),
            await db.FiscalYears.AnyAsync(f => f.Year == year, ct));
    }

    /// <summary>Closing locks the year. Not possible with drafts, uncategorized entries or an open balance check.</summary>
    public async Task<FiscalYear> CloseAsync(int year, CancellationToken ct = default)
    {
        await EnsureOpenAsync(year, ct);
        var report = await ReportAsync(year, ct);
        if (report.Drafts > 0) throw new DomainException($"{report.Drafts} Buchung(en) warten noch auf Freigabe.");
        if (report.Uncategorized > 0) throw new DomainException($"{report.Uncategorized} Buchung(en) haben keine Kategorie.");
        var blockers = BalanceCheck.Blockers(year, await new YearEndService(db, actor, clock).BalanceCheckAsync(year, ct));
        if (blockers.Count > 0) throw new DomainException("Kontoabgleich offen: " + string.Join(" ", blockers));
        var fy = new FiscalYear { Year = year, ClosedAt = clock.GetUtcNow(), ClosedBy = actor.Name };
        db.FiscalYears.Add(fy);
        await db.SaveChangesAsync(ct);
        return fy;
    }

    /// <summary>CSV for the auditors (semicolon, de-AT number format, UTF-8 with BOM for Excel).</summary>
    public async Task<byte[]> ExportCsvAsync(int year, CancellationToken ct = default)
    {
        var from = new DateOnly(year, 1, 1);
        var to = new DateOnly(year, 12, 31);
        var accounts = await db.CashAccounts.ToDictionaryAsync(a => a.Id, a => a.Name, ct);
        var receipts = await db.Receipts.Where(r => r.FiledName != null).ToDictionaryAsync(r => r.Id, r => r.FiledName!, ct);
        var rows = await db.CashEntries.Where(e => e.Date >= from && e.Date <= to).OrderBy(e => e.Date).ToListAsync(ct);
        var de = CultureInfo.GetCultureInfo("de-AT");
        var sb = new StringBuilder("Datum;Konto;Betrag;Kategorie;Gegenpartei;Text;Beleg;Status;Erfasst;Freigegeben\n");
        foreach (var e in rows)
            sb.AppendJoin(';', e.Date.ToString("dd.MM.yyyy", de), Csv(accounts.GetValueOrDefault(e.AccountId)), e.Amount.ToString("0.00", de),
                Csv(e.Category), Csv(e.Counterparty), Csv(e.Text), Csv(e.ReceiptId is { } r ? receipts.GetValueOrDefault(r) : null),
                e.Status == EntryStatus.Approved ? "freigegeben" : "Entwurf", Csv(e.CreatedBy), Csv(e.ApprovedBy)).Append('\n');
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    /// <summary>One CSV cell: quoted if needed, spreadsheet formulas defused.</summary>
    internal static string Csv(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("\r", " ").Replace("\n", " ");
        // Defuse spreadsheet formulas.
        if (s[0] is '=' or '+' or '-' or '@') s = "'" + s;
        return s.Contains(';') || s.Contains('"') ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
    }
}
