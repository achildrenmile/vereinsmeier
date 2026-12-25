using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

/// <param name="WithoutEmail">The notice has to be printed.</param>
public sealed record FeeRunPreviewLine(Guid MemberId, int MemberNumber, string Name, string Category, decimal Amount, string Reference, string CategoryLabel, bool WithoutEmail);

/// <param name="Exempt">Members without a fee because of their type.</param>
public sealed record FeeRunNotices(List<string> Exempt, List<string> Warnings);

public sealed record ImportResult(int Read, int New, int Duplicates, int Matched, int Unmatched);

public sealed class FeeService(VereinsDb db, IOptions<ClubOptions> options, CashService cash)
{
    private ClubOptions Club => options.Value;

    public async Task<List<FeeRunPreviewLine>> PreviewAsync(int year, DateOnly dueDate, CancellationToken ct = default)
    {
        InputRules.RequireYear(year);
        InputRules.RequireDate(dueDate, "Fälligkeitsdatum");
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
            HouseholdFees.Unpaid(members, Club).Select(u => u.Text).ToList());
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
    /// imports of the same file and a payment recorded at the same time are told apart.
    /// </summary>
    public Task<ImportResult> ImportAsync(IReadOnlyCollection<BankTransaction> read, CancellationToken ct = default) => BookingLock.ExclusiveAsync(db, async () =>
    {
        foreach (var t in read)
        {
            InputRules.RequireAmount(t.Amount, $"Betrag der Buchung vom {t.BookingDate:dd.MM.yyyy}");
            InputRules.RequireDate(t.BookingDate, "Buchungsdatum");
        }
        var ids = read.Select(t => t.ExternalId).ToList();
        var known = (await db.BankTransactions.Where(t => ids.Contains(t.ExternalId)).Select(t => t.ExternalId).ToListAsync(ct)).ToHashSet();
        var fresh = read.Where(t => known.Add(t.ExternalId)).ToList();
        db.BankTransactions.AddRange(fresh);

        var open = await db.FeeClaims.Where(c => c.Status == ClaimStatus.Open).ToListAsync(ct);
        var memberIds = open.Select(c => c.MemberId).Distinct().ToList();
        var members = await db.Members.Where(m => memberIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var matches = PaymentMatcher.Match(fresh, open, members,
            await db.MembershipApplications.Where(a => a.Reference != null).Select(a => a.Reference!).ToListAsync(ct), await ClaimWriteOffService.ReferencesAsync(db, ct));
        matches.ForEach(PaymentMatcher.Apply);
        await cash.BookBankTransactionsAsync(fresh, ct);
        await db.SaveChangesAsync(ct);

        var credits = fresh.Count(t => t.Amount > 0);
        return new ImportResult(read.Count, fresh.Count, read.Count - fresh.Count, matches.Count, credits - matches.Count);
    }, ct);

    /// <summary>Manual assignment from the unmatched queue.</summary>
    public async Task AssignAsync(Guid transactionId, Guid claimId, CancellationToken ct = default)
    {
        await using var dbTx = await db.Database.BeginTransactionAsync(ct);
        await BookingLock.SharedAsync(db, ct);
        var tx = await db.BankTransactions.LockAsync(transactionId, ct) ?? throw new DomainException("Buchung nicht gefunden.");
        var claim = await db.FeeClaims.LockAsync(claimId, ct) ?? throw new DomainException("Beitrag nicht gefunden.");
        if (tx.IsAssigned()) throw new DomainException("Buchung ist bereits zugeordnet.");
        if (tx.Amount <= 0) throw new DomainException("Nur Gutschriften können zugeordnet werden.");
        if (claim.Status != ClaimStatus.Open) throw new DomainException("Der Beitrag ist nicht mehr offen.");
        PaymentMatcher.Apply(new MatchResult(tx, claim, MatchKind.Reference));
        // The books of a closed year stay as they are; the claim is paid nonetheless.
        if (await db.CashEntries.FirstOrDefaultAsync(e => e.BankTransactionId == tx.Id, ct) is { } entry
            && !await db.FiscalYears.AnyAsync(f => f.Year == entry.Date.Year, ct))
        {
            entry.Category = CashCategories.Fees;
            entry.FeeClaimId = claim.Id;
        }
        await db.SaveChangesAsync(ct);
        await dbTx.CommitAsync(ct);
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
