using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Api.Cash;

public sealed record EntryInput(Guid AccountId, DateOnly Date, decimal Amount, string Category, string? Counterparty, string Text, Guid? ReceiptId);

public sealed record CategoryLine(string Category, decimal Income, decimal Expense);

public sealed record AccountLine(Guid AccountId, string Name, decimal Opening, decimal Closing);

public sealed record YearReport(int Year, IReadOnlyList<CategoryLine> Categories, decimal Income, decimal Expense, decimal Result,
    IReadOnlyList<AccountLine> Accounts, int Drafts, int Uncategorized, int WithoutReceipt, bool Closed, int ToReview = 0);

public sealed class CashService(VereinsDb db, ICurrentActor actor, TimeProvider clock, IOptions<ClubOptions> club)
{
    internal DateOnly Today => ClubTime.Today(clock);

    private async Task EnsureOpenAsync(int year, CancellationToken ct)
    {
        if (await db.FiscalYears.AnyAsync(f => f.Year == year, ct))
            throw new DomainException($"Das Jahr {year} ist abgeschlossen und kann nicht mehr geändert werden.");
    }

    private bool NeedsApproval(decimal amount) => ExpenseApprovalRules.AboveLimit(amount, club.Value.ApprovalThreshold);

    private static string RequireCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) throw new DomainException("Kategorie ist Pflicht.");
        category = category.Trim();
        return category.Length <= 100 ? category : throw new DomainException("Kategorie ist zu lang (max. 100 Zeichen).");
    }

    private Task<OfficeHolder> ActorAsync(CancellationToken ct) => OfficeHolder.FindAsync(db, club.Value.Offices, actor.Account, ClubTime.Today(clock), ct);

    private async Task RequireReceiptAsync(Guid? id, CancellationToken ct)
    {
        if (id is { } given && await db.Receipts.FindAsync([given], ct) is not { Status: not ReceiptStatus.Rejected })
            throw new DomainException("Beleg nicht gefunden.");
    }

    public Task<CashAccount> AddAccountAsync(CashAccount input, CancellationToken ct = default) => BookingLock.ExclusiveAsync(db, async () =>
    {
        if (string.IsNullOrWhiteSpace(input.Name)) throw new DomainException("Der Name des Kontos fehlt.");
        InputRules.RequireAmount(input.OpeningBalance, "Anfangsbestand");
        InputRules.RequireDate(input.OpeningDate, "Eröffnungsdatum");
        await EnsureOpenAsync(input.OpeningDate.Year, ct);
        if (input.IsMainBank && input.Kind != AccountKind.Bank) throw new DomainException("Nur ein Bankkonto kann das Hauptkonto sein.");
        if (input.IsMainBank && await db.CashAccounts.AnyAsync(x => x.IsMainBank, ct)) throw new DomainException("Es gibt bereits ein Hauptbankkonto.");
        var a = new CashAccount { Name = input.Name.Trim(), Kind = input.Kind, OpeningBalance = input.OpeningBalance, OpeningDate = input.OpeningDate, IsMainBank = input.IsMainBank };
        db.CashAccounts.Add(a);
        await db.SaveChangesAsync(ct);
        return a;
    }, ct);

    public async Task RequireMainBankAsync(CancellationToken ct = default)
    {
        if (!await db.CashAccounts.AnyAsync(a => a.IsMainBank, ct))
            throw new DomainException("Es gibt noch kein Hauptkonto. Bitte zuerst bei „Kassa“ ein Bankkonto anlegen oder ein bestehendes als Hauptkonto festlegen. Es wurde nichts eingelesen.");
    }

    /// <summary>Statement imports are booked to this account from now on. Another main account is replaced only while nothing was imported to it.</summary>
    public Task<CashAccount> SetMainBankAsync(Guid id, CancellationToken ct = default) => BookingLock.ExclusiveAsync(db, async () =>
    {
        var a = await db.CashAccounts.FindAsync([id], ct) ?? throw new DomainException("Konto nicht gefunden.");
        if (a.Kind != AccountKind.Bank) throw new DomainException("Nur ein Bankkonto kann das Hauptkonto sein.");
        foreach (var other in await db.CashAccounts.Where(x => x.IsMainBank && x.Id != id).ToListAsync(ct))
        {
            if (await db.CashEntries.AnyAsync(e => e.AccountId == other.Id && e.BankTransactionId != null, ct) || await db.BankStatementBalances.AnyAsync(b => b.AccountId == other.Id, ct))
                throw new DomainException($"Auf das Hauptkonto „{other.Name}“ wurden schon Kontoauszüge eingelesen. Es bleibt das Hauptkonto.");
            other.IsMainBank = false;
        }
        a.IsMainBank = true;
        await db.SaveChangesAsync(ct);
        return a;
    }, ct);

    /// <summary>Expenses above the threshold stay drafts until the rule in <see cref="ExpenseApprovalService"/> is met (four-eyes principle).</summary>
    public Task<CashEntry> AddAsync(EntryInput input, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        if (input.Amount == 0) throw new DomainException("Betrag darf nicht 0 sein.");
        InputRules.RequireAmount(input.Amount);
        InputRules.RequireDate(input.Date);
        var category = RequireCategory(input.Category);
        _ = await db.CashAccounts.FindAsync([input.AccountId], ct) ?? throw new DomainException("Konto nicht gefunden.");
        await RequireReceiptAsync(input.ReceiptId, ct);
        await EnsureOpenAsync(input.Date.Year, ct);

        var needsApproval = NeedsApproval(input.Amount);
        var by = await ActorAsync(ct);
        var entry = new CashEntry
        {
            AccountId = input.AccountId, Date = input.Date, Amount = input.Amount, Category = category,
            Counterparty = input.Counterparty, Text = input.Text ?? "", ReceiptId = input.ReceiptId,
            Status = needsApproval ? EntryStatus.Draft : EntryStatus.Approved, CreatedBy = actor.Name,
            CreatedByAccount = actor.Account, CreatedByMemberId = by.MemberId, CreatedByFunction = ExpenseApprovalRules.FunctionOf(by.Functions.Contains),
            ApprovedBy = needsApproval ? null : actor.Name,
        };
        db.CashEntries.Add(entry);
        await db.SaveChangesAsync(ct);
        return entry;
    }, ct);

    /// <summary>
    /// Changes the category. A transfer is neither income nor expense, so making a large expense a transfer takes it out
    /// of the statement: from or to a transfer the line needs the approvals again (<see cref="ExpenseApprovalService"/>).
    /// </summary>
    public Task<CashEntry> CategorizeAsync(Guid id, string category, Guid? receiptId, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        category = RequireCategory(category);
        await RequireReceiptAsync(receiptId, ct);
        var e = await LockEntryAsync(id, ct);
        await EnsureOpenAsync(e.Date.Year, ct);
        EntryVoids.RequireNotVoided(e);
        if (e.Category != category)
        {
            if (e.FeeClaimId is not null || e.ApplicationId is not null)
                throw new DomainException("Diese Buchung gehört zu einem Beitrag oder Antrag. Hebe zuerst bei „Beiträge“ die Zuordnung auf, dann lässt sich die Kategorie ändern.");
            var transfer = e.Category == CashCategories.Transfer || category == CashCategories.Transfer;
            var again = e.Status == EntryStatus.Draft && e.CategoryChangedBy is not null;
            if (transfer && NeedsApproval(e.Amount))
                again |= e.Status == EntryStatus.Approved || await db.ExpenseApprovals.AnyAsync(a => a.EntryId == e.Id && a.Round == e.ApprovalRound, ct);
            if (again)
            {
                var by = await ActorAsync(ct);
                (e.Status, e.ApprovedBy, e.ApprovalRound) = (EntryStatus.Draft, null, e.ApprovalRound + 1);
                (e.CategoryChangedBy, e.CategoryChangedByAccount, e.CategoryChangedByMemberId) = (actor.Name, actor.Account, by.MemberId);
                e.CategoryChangedByFunction = ExpenseApprovalRules.FunctionOf(by.Functions.Contains);
            }
            e.Category = category;
        }
        if (receiptId is not null) e.ReceiptId = receiptId;
        await db.SaveChangesAsync(ct);
        return e;
    }, ct);

    private async Task<CashEntry> LockEntryAsync(Guid id, CancellationToken ct)
    {
        var e = (await db.CashEntries.FromSql($"SELECT * FROM cash_entries WHERE id = {id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault()
            ?? throw new DomainException("Buchung nicht gefunden.");
        await db.Entry(e).ReloadAsync(ct);
        return e;
    }

    /// <summary>Books imported bank transactions to the main bank account; matched fee payments get the fee category.</summary>
    /// <returns>The year of every line that was left out because that year is closed.</returns>
    public async Task<List<int>> BookBankTransactionsAsync(IEnumerable<BankTransaction> transactions, CancellationToken ct = default)
    {
        await RequireMainBankAsync(ct);
        var bank = await db.CashAccounts.FirstAsync(a => a.IsMainBank, ct);
        var closed = await db.FiscalYears.Select(f => f.Year).ToListAsync(ct);
        var skipped = new List<int>();
        foreach (var t in transactions)
        {
            if (closed.Contains(t.BookingDate.Year))
            {
                skipped.Add(t.BookingDate.Year);
                continue;
            }
            db.CashEntries.Add(new CashEntry
            {
                AccountId = bank.Id, Date = t.BookingDate, Amount = t.Amount,
                Category = t.MatchedClaimId is not null ? CashCategories.Fees : CashCategories.Uncategorized,
                Counterparty = t.CounterpartyName, Text = t.RemittanceInfo ?? "", BankTransactionId = t.Id,
                FeeClaimId = t.MatchedClaimId, Status = EntryStatus.Approved, CreatedBy = "bankimport", ApprovedBy = "bankimport",
                ReviewPending = ExpenseApprovalRules.AboveLimit(t.Amount, club.Value.ApprovalThreshold),
            });
        }
        return skipped;
    }

    /// <summary>Income/expense statement with balances and open points for the auditors.</summary>
    public async Task<YearReport> ReportAsync(int year, CancellationToken ct = default)
    {
        var from = new DateOnly(year, 1, 1);
        var to = new DateOnly(year, 12, 31);
        var entries = await db.CashEntries.Where(e => e.Date >= from && e.Date <= to && e.Status != EntryStatus.Voided).ToListAsync(ct);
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
            await db.FiscalYears.AnyAsync(f => f.Year == year, ct),
            entries.Count(e => e.ReviewPending));
    }

    /// <summary>Closing locks the year. Not possible with drafts, uncategorized entries or an open balance check.</summary>
    public Task<FiscalYear> CloseAsync(int year, CancellationToken ct = default) => BookingLock.ExclusiveAsync(db, async () =>
    {
        await EnsureOpenAsync(year, ct);
        if (year >= Today.Year) throw new DomainException($"Das Jahr {year} ist noch nicht vorbei. Abschließen kannst du es ab 1.1.{year + 1}.");
        var pending = await db.CashEntries.CountAsync(e => e.Date.Year == year && e.VoidReason != null && e.Status != EntryStatus.Voided, ct);
        if (pending > 0) throw new DomainException($"{pending} Storno(s) warten noch auf Freigabe.");
        var report = await ReportAsync(year, ct);
        if (report.Drafts > 0) throw new DomainException($"{report.Drafts} Buchung(en) warten noch auf Freigabe.");
        if (report.Uncategorized > 0) throw new DomainException($"{report.Uncategorized} Buchung(en) haben keine Kategorie.");
        var blockers = BalanceCheck.Blockers(year, await new YearEndService(db, actor, clock).BalanceCheckAsync(year, ct));
        if (blockers.Count > 0) throw new DomainException("Kontoabgleich offen: " + string.Join(" ", blockers));
        var fy = new FiscalYear { Year = year, ClosedAt = clock.GetUtcNow(), ClosedBy = actor.Name };
        db.FiscalYears.Add(fy);
        await db.SaveChangesAsync(ct);
        return fy;
    }, ct);

    /// <summary>CSV for the auditors (semicolon, de-AT number format, UTF-8 with BOM for Excel).</summary>
    public async Task<byte[]> ExportCsvAsync(int year, CancellationToken ct = default)
    {
        var from = new DateOnly(year, 1, 1);
        var to = new DateOnly(year, 12, 31);
        var accounts = await db.CashAccounts.ToDictionaryAsync(a => a.Id, a => a.Name, ct);
        var receipts = await db.Receipts.Where(r => r.FiledName != null).ToDictionaryAsync(r => r.Id, r => r.FiledName!, ct);
        var rows = await db.CashEntries.Where(e => e.Date >= from && e.Date <= to).OrderBy(e => e.Date).ToListAsync(ct);
        var ids = rows.Select(e => e.Id).ToList();
        var approvals = (await db.ExpenseApprovals.Where(a => ids.Contains(a.EntryId)).OrderBy(a => a.At).ToListAsync(ct)).ToLookup(a => (a.EntryId, a.Round), a => a.By);
        var de = CultureInfo.GetCultureInfo("de-AT");
        var sb = new StringBuilder("Datum;Konto;Betrag;Kategorie;Gegenpartei;Text;Beleg;Status;Erfasst;Freigegeben;Storno\n");
        foreach (var e in rows)
            sb.AppendJoin(';', e.Date.ToString("dd.MM.yyyy", de), Csv(accounts.GetValueOrDefault(e.AccountId)), e.Amount.ToString("0.00", de),
                Csv(e.Category), Csv(e.Counterparty), Csv(e.Text), Csv(e.ReceiptId is { } r ? receipts.GetValueOrDefault(r) : null),
                e.Status == EntryStatus.Voided ? "storniert" : e.Status == EntryStatus.Draft ? "Entwurf" : e.ReviewPending ? "nachträglich zu prüfen" : "freigegeben", Csv(e.CreatedBy), Csv(approvals[(e.Id, e.ApprovalRound)] is var given && given.Any() ? string.Join(", ", given) : e.ApprovedBy),
                Csv(EntryVoids.Describe(e))).Append('\n');
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    /// <summary>One CSV cell: quoted if needed, spreadsheet formulas defused.</summary>
    public static string Csv(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        // Defuse spreadsheet formulas. Programs skip leading blanks, and some also a tab or line break.
        var formula = s[0] is '\t' or '\r' or '\n' || s.AsSpan().TrimStart() is ['=' or '+' or '-' or '@', ..];
        s = s.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
        if (formula) s = "'" + s;
        return s.Contains(';') || s.Contains('"') ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
    }
}
