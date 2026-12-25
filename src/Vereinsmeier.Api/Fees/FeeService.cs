using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

/// <param name="WithoutEmail">The notice has to be printed.</param>
public sealed record FeeRunPreviewLine(Guid MemberId, int MemberNumber, string Name, string Category, decimal Amount, string Reference, string CategoryLabel, bool WithoutEmail);

/// <param name="Exempt">Members without a fee because of their type.</param>
/// <param name="Problems">What keeps notices from going out at all.</param>
public sealed record FeeRunNotices(List<string> Exempt, List<string> Warnings, List<string> Problems);

public enum SimilarLines { Skip, Import }

public sealed record ImportLine(DateOnly BookingDate, decimal Amount, string? CounterpartyName, string? RemittanceInfo);

/// <summary>A credit matched by amount and name only; a person should look at it.</summary>
public sealed record NameMatch(Guid TransactionId, DateOnly BookingDate, decimal Amount, string? CounterpartyName, string? RemittanceInfo, string Reference, string Member);

/// <param name="Reason">Why the app did not assign it.</param>
/// <param name="Category">What the cash book says, if somebody has chosen a category there.</param>
public sealed record WaitingCredit(Guid Id, DateOnly BookingDate, decimal Amount, string? CounterpartyName, string? CounterpartyIban, string? RemittanceInfo, string? Reason, string? Category);

public record ImportResult(int Read, int New, int Duplicates, int Matched, int Unmatched)
{
    /// <summary>Of the matched ones: lines that confirmed a payment recorded by hand.</summary>
    public int Linked { get; init; }
    public IReadOnlyList<NameMatch> ByName { get; init; } = [];
    /// <summary>Lines that did not get into the cash book, because their year is closed.</summary>
    public int SkippedClosed { get; init; }
    public IReadOnlyList<int> ClosedYears { get; init; } = [];
    /// <summary>Not empty: nothing was stored, a person has to decide about these lines first.</summary>
    public IReadOnlyList<ImportLine> Similar { get; init; } = [];
}

public sealed class FeeService(VereinsDb db, IOptions<ClubOptions> options, CashService cash)
{
    private ClubOptions Club => options.Value;

    /// <summary>Never in the past, and near the year of the fee: a typing mistake would start or stop the reminders.</summary>
    private void RequireDueDate(int year, DateOnly dueDate)
    {
        InputRules.RequireDate(dueDate, "Zahlungsziel");
        var today = cash.Today;
        if (dueDate < today) throw new DomainException("Das Zahlungsziel liegt in der Vergangenheit.");
        var (first, last) = (new DateOnly(year - 1, 7, 1), new DateOnly(year, 12, 31));
        if (last < today.AddMonths(6)) last = today.AddMonths(6);
        if (dueDate < first || dueDate > last)
            throw new DomainException($"Das Zahlungsziel passt nicht zum Beitragsjahr {year}. Es muss zwischen {ClubTime.Text(first > today ? first : today)} und {ClubTime.Text(last)} liegen.");
    }

    public async Task<List<FeeRunPreviewLine>> PreviewAsync(int year, DateOnly dueDate, CancellationToken ct = default)
    {
        InputRules.RequireYear(year);
        RequireDueDate(year, dueDate);
        var existing = await db.FeeClaims.Where(c => c.Year == year).Select(c => c.MemberId).ToListAsync(ct);
        // The first fee of an online application is for its fee year; earlier years are never charged (UC-M-02).
        existing.AddRange(await db.MembershipApplications.Where(a => a.MemberId != null && a.FeeYear > year).Select(a => a.MemberId!.Value).ToListAsync(ct));
        // One fee per household and year (UC-M-08): after a change of the payer the claim is still with the previous one.
        existing.AddRange(await db.Members.Where(m => m.HouseholdHeadId != null && existing.Contains(m.Id)).Select(m => m.HouseholdHeadId!.Value).ToListAsync(ct));
        var members = await db.Members.Where(m => m.Status == MemberStatus.Active).OrderBy(m => m.Number).ToListAsync(ct);
        return members
            .Where(m => Membership.InYear(m, year))
            .Where(m => FeeRules.IsBillable(m) && Club.PaysFee(m.Type))
            .Where(m => !existing.Contains(m.Id))
            .Select(m =>
            {
                var cat = FeeRules.EffectiveCategory(m, dueDate, Club);
                return new FeeRunPreviewLine(m.Id, m.Number!.Value, m.FullName, cat.Key, cat.Amount, FeeRules.Reference(Club, year, m.Number.Value),
                    cat.Label, string.IsNullOrWhiteSpace(m.Email));
            })
            .ToList();
    }

    /// <summary>What a person should know before and after the run: who is free because of the member type, and households nobody pays for.</summary>
    /// <param name="year">Without the people whose exit is entered for a day before that year; null: all members of today.</param>
    public async Task<FeeRunNotices> NoticesAsync(CancellationToken ct = default, int? year = null)
    {
        var members = (await db.Members.AsNoTracking().Where(m => m.Status == MemberStatus.Active).OrderBy(m => m.Number).ToListAsync(ct))
            .Where(m => year is not { } y || Membership.InYear(m, y)).ToList();
        return new(members.Where(m => !Club.PaysFee(m.Type)).Select(m => $"{m.FullName} ({MemberTypes.Label(m.Type)})").ToList(),
            HouseholdFees.Unpaid(members, Club).Select(u => u.Text).ToList(), BankDetails.IsValidIban(BankDetails.NormalizeIban(Club.Iban)) ? [] : [BankDetails.InvalidIban]);
    }

    /// <summary>Creates claims for all billable members without a claim for the year. Zero amounts create no claim.</summary>
    public async Task<List<FeeClaim>> CreateRunAsync(int year, DateOnly dueDate, CancellationToken ct = default)
    {
        var lines = await PreviewAsync(year, dueDate, ct);
        var claims = lines.Where(l => l.Amount > 0).Select(l => new FeeClaim
        {
            MemberId = l.MemberId, Year = year, Category = l.Category, Amount = l.Amount,
            DueDate = dueDate, Reference = l.Reference,
        }).ToList();
        db.FeeClaims.AddRange(claims);
        await db.SaveChangesAsync(ct);
        return claims;
    }

    /// <summary>
    /// Stores new bank lines, matches credits to open claims and books everything. Runs while nobody else books, so two
    /// imports of the same file and a payment recorded at the same time are told apart. Without a main bank account nothing
    /// is read: the lines would count as known afterwards and never get into the cash book.
    /// </summary>
    /// <param name="similar">What to do with lines that look like stored ones under another id, e.g. the same period as CSV and as CAMT. Null: nothing is stored and the result lists them.</param>
    public Task<ImportResult> ImportAsync(IReadOnlyCollection<BankTransaction> read, SimilarLines? similar = null, CancellationToken ct = default) => BookingLock.ExclusiveAsync(db, async () =>
    {
        await cash.RequireMainBankAsync(ct);
        foreach (var t in read)
        {
            InputRules.RequireAmount(t.Amount, $"Betrag der Buchung vom {t.BookingDate:dd.MM.yyyy}");
            InputRules.RequireDate(t.BookingDate, "Buchungsdatum");
        }
        var fresh = await NewLinesAsync(read, ct);
        var alike = await SimilarAsync(read, fresh, ct);
        if (alike.Count > 0 && similar is null)
            return new ImportResult(read.Count, 0, read.Count - fresh.Count, 0, 0) { Similar = alike.Select(t => new ImportLine(t.BookingDate, t.Amount, t.CounterpartyName, t.RemittanceInfo)).ToList() };
        if (similar == SimilarLines.Skip) fresh = fresh.Except(alike).ToList();
        db.BankTransactions.AddRange(fresh);

        var context = await MatchContext.LoadAsync(db, ct);
        var matches = PaymentMatcher.Match(fresh, context);
        matches.ForEach(PaymentMatcher.Apply);
        var closedYears = await cash.BookBankTransactionsAsync(fresh, ct);
        await db.SaveChangesAsync(ct);

        var byName = matches.Where(m => m.Kind == MatchKind.AmountAndName).ToList();
        var memberIds = byName.Select(m => m.Claim.MemberId).ToList();
        var names = await db.Members.AsNoTracking().Where(m => memberIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.FullName, ct);
        return new ImportResult(read.Count, fresh.Count, read.Count - fresh.Count, matches.Count, fresh.Count(t => t.Amount > 0) - matches.Count)
        {
            Linked = matches.Count(m => m.Kind == MatchKind.RecordedPayment),
            ByName = byName.Select(m => new NameMatch(m.Transaction.Id, m.Transaction.BookingDate, m.Transaction.Amount, m.Transaction.CounterpartyName, m.Transaction.RemittanceInfo,
                m.Claim.Reference, names.GetValueOrDefault(m.Claim.MemberId, ""))).ToList(),
            ClosedYears = closedYears.Distinct().Order().ToList(), SkippedClosed = closedYears.Count,
        };
    }, ct);

    private async Task<List<BankTransaction>> NewLinesAsync(IReadOnlyCollection<BankTransaction> read, CancellationToken ct)
    {
        var ids = read.SelectMany(t => new[] { t.ExternalId, t.FormerExternalId }).OfType<string>().ToList();
        var stored = await db.BankTransactions.AsNoTracking().Where(t => ids.Contains(t.ExternalId)).ToDictionaryAsync(t => t.ExternalId, ct);
        var known = stored.Keys.ToHashSet();
        // Under the former id only the same day and amount is the same line; a standing order repeats that id.
        bool Former(BankTransaction t) => t.FormerExternalId is { } former && stored.TryGetValue(former, out var s) && (s.BookingDate, s.Amount) == (t.BookingDate, t.Amount);
        return read.Where(t => !Former(t) && known.Add(t.ExternalId)).ToList();
    }

    /// <summary>New lines with the day, amount and other party of a stored line that is not in this file. Each stored line stands for one.</summary>
    private async Task<List<BankTransaction>> SimilarAsync(IReadOnlyCollection<BankTransaction> read, List<BankTransaction> fresh, CancellationToken ct)
    {
        if (fresh.Count == 0) return [];
        var (from, to) = (fresh.Min(t => t.BookingDate), fresh.Max(t => t.BookingDate));
        var ids = read.SelectMany(t => new[] { t.ExternalId, t.FormerExternalId }).OfType<string>().ToHashSet();
        var stored = (await db.BankTransactions.AsNoTracking().Where(t => t.BookingDate >= from && t.BookingDate <= to).ToListAsync(ct)).Where(t => !ids.Contains(t.ExternalId)).ToList();
        var result = new List<BankTransaction>();
        foreach (var t in fresh)
        {
            if (stored.FirstOrDefault(s => (s.BookingDate, s.Amount) == (t.BookingDate, t.Amount) && SameParty(s, t)) is not { } twin) continue;
            stored.Remove(twin);
            result.Add(t);
        }
        return result;

        static bool SameParty(BankTransaction a, BankTransaction b)
        {
            var (ibanA, ibanB) = (FeeRules.Normalize(a.CounterpartyIban), FeeRules.Normalize(b.CounterpartyIban));
            if (ibanA != "" && ibanB != "") return ibanA == ibanB;
            var (nameA, nameB) = (FeeRules.Normalize(a.CounterpartyName), FeeRules.Normalize(b.CounterpartyName));
            return nameA == "" || nameB == "" || nameA == nameB;
        }
    }

    /// <summary>Credits that wait for a person, each with the reason.</summary>
    public async Task<List<WaitingCredit>> WaitingAsync(CancellationToken ct = default)
    {
        var lines = await db.BankTransactions.AsNoTracking().Where(BankCredits.Unassigned).OrderBy(t => t.BookingDate).ToListAsync(ct);
        if (lines.Count == 0) return [];
        var context = await MatchContext.LoadAsync(db, ct);
        var ids = lines.Select(t => t.Id).ToList();
        var categories = (await db.CashEntries.AsNoTracking().Where(e => e.BankTransactionId != null && ids.Contains(e.BankTransactionId.Value))
            .Select(e => new { Line = e.BankTransactionId!.Value, e.Category }).ToListAsync(ct)).ToLookup(e => e.Line, e => e.Category);
        return lines.Select(t => new WaitingCredit(t.Id, t.BookingDate, t.Amount, t.CounterpartyName, t.CounterpartyIban, t.RemittanceInfo, PaymentMatcher.Reason(t, context),
            categories[t.Id].FirstOrDefault(c => c != CashCategories.Uncategorized))).ToList();
    }

    /// <summary>Manual assignment from the unmatched queue.</summary>
    /// <param name="overpaid">The person knows that the credit is higher than what is open.</param>
    /// <returns>A note for the person, if the cash book stays as it is.</returns>
    public async Task<string?> AssignAsync(Guid transactionId, Guid claimId, bool overpaid = false, CancellationToken ct = default)
    {
        await using var dbTx = await db.Database.BeginTransactionAsync(ct);
        await BookingLock.SharedAsync(db, ct);
        var tx = await db.BankTransactions.LockAsync(transactionId, ct) ?? throw new DomainException("Buchung nicht gefunden.");
        var claim = await db.FeeClaims.LockAsync(claimId, ct) ?? throw new DomainException("Beitrag nicht gefunden.");
        if (tx.IsAssigned()) throw new DomainException("Buchung ist bereits zugeordnet.");
        if (tx.Amount <= 0) throw new DomainException("Nur Gutschriften können zugeordnet werden.");
        if (claim.Status != ClaimStatus.Open) throw new DomainException("Der Beitrag ist nicht mehr offen.");
        BankCredits.RequireFits(tx, claim, overpaid);
        PaymentMatcher.Apply(new MatchResult(tx, claim, MatchKind.Reference));
        // The books of a closed year stay as they are; the claim is paid nonetheless.
        var closed = await db.FiscalYears.AnyAsync(f => f.Year == tx.BookingDate.Year, ct);
        if (!closed && await db.CashEntries.FirstOrDefaultAsync(e => e.BankTransactionId == tx.Id, ct) is { } entry) entry.MarkFee(claim.Id);
        await db.SaveChangesAsync(ct);
        await dbTx.CommitAsync(ct);
        return closed ? $"Der Beitrag ist bezahlt. Das Jahr {tx.BookingDate.Year} ist abgeschlossen, deshalb bleibt das Kassabuch, wie es ist." : null;
    }

    public async Task<List<DunningAction>> DueDunningAsync(DateOnly today, CancellationToken ct = default)
    {
        var open = await db.FeeClaims.Where(c => c.Status == ClaimStatus.Open).ToListAsync(ct);
        return Dunning.Due(open, today, Club, await Dunning.SkipAsync(db, today, ct));
    }

    public async Task<List<FeeClaim>> TerminationSuggestionsAsync(DateOnly today, CancellationToken ct = default)
    {
        var open = await db.FeeClaims.Where(c => c.Status == ClaimStatus.Open).ToListAsync(ct);
        var skip = await Dunning.SkipAsync(db, today, ct);
        return open.Where(c => !skip.Contains(c.MemberId) && Dunning.SuggestTermination(c, today, Club)).ToList();
    }
}
