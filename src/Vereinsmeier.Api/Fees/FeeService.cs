using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

public sealed record FeeRunPreviewLine(Guid MemberId, int MemberNumber, string Name, string Category, decimal Amount, string Reference);

public sealed record ImportResult(int Read, int New, int Duplicates, int Matched, int Unmatched);

public sealed class FeeService(VereinsDb db, IOptions<ClubOptions> options, CashService cash)
{
    private ClubOptions Club => options.Value;

    public async Task<List<FeeRunPreviewLine>> PreviewAsync(int year, DateOnly dueDate, CancellationToken ct = default)
    {
        var existing = await db.FeeClaims.Where(c => c.Year == year).Select(c => c.MemberId).ToListAsync(ct);
        // The first fee of an online application is for its fee year; earlier years are never charged (UC-M-02).
        existing.AddRange(await db.MembershipApplications.Where(a => a.MemberId != null && a.FeeYear > year).Select(a => a.MemberId!.Value).ToListAsync(ct));
        var members = await db.Members.Where(m => m.Status == MemberStatus.Active).OrderBy(m => m.Number).ToListAsync(ct);
        return members
            .Where(FeeRules.IsBillable)
            .Where(m => !existing.Contains(m.Id))
            .Select(m =>
            {
                var cat = FeeRules.EffectiveCategory(m, dueDate, Club);
                return new FeeRunPreviewLine(m.Id, m.Number!.Value, m.FullName, cat.Key, cat.Amount, FeeRules.Reference(Club, year, m.Number.Value));
            })
            .ToList();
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

    public async Task<ImportResult> ImportAsync(IReadOnlyCollection<BankTransaction> read, CancellationToken ct = default)
    {
        var ids = read.Select(t => t.ExternalId).ToList();
        var known = (await db.BankTransactions.Where(t => ids.Contains(t.ExternalId)).Select(t => t.ExternalId).ToListAsync(ct)).ToHashSet();
        var fresh = read.Where(t => known.Add(t.ExternalId)).ToList();
        db.BankTransactions.AddRange(fresh);

        var open = await db.FeeClaims.Where(c => c.Status == ClaimStatus.Open).ToListAsync(ct);
        var memberIds = open.Select(c => c.MemberId).Distinct().ToList();
        var members = await db.Members.Where(m => memberIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var matches = PaymentMatcher.Match(fresh, open, members,
            await db.MembershipApplications.Where(a => a.Reference != null).Select(a => a.Reference!).ToListAsync(ct));
        matches.ForEach(PaymentMatcher.Apply);
        await cash.BookBankTransactionsAsync(fresh, ct);
        await db.SaveChangesAsync(ct);

        var credits = fresh.Count(t => t.Amount > 0);
        return new ImportResult(read.Count, fresh.Count, read.Count - fresh.Count, matches.Count, credits - matches.Count);
    }

    /// <summary>Manual assignment from the unmatched queue.</summary>
    public async Task AssignAsync(Guid transactionId, Guid claimId, CancellationToken ct = default)
    {
        await using var dbTx = await db.Database.BeginTransactionAsync(ct);
        var tx = await db.BankTransactions.LockAsync(transactionId, ct) ?? throw new DomainException("Buchung nicht gefunden.");
        var claim = await db.FeeClaims.FindAsync([claimId], ct) ?? throw new DomainException("Forderung nicht gefunden.");
        if (tx.IsAssigned()) throw new DomainException("Buchung ist bereits zugeordnet.");
        if (tx.Amount <= 0) throw new DomainException("Nur Gutschriften können zugeordnet werden.");
        PaymentMatcher.Apply(new MatchResult(tx, claim, MatchKind.Reference));
        if (await db.CashEntries.FirstOrDefaultAsync(e => e.BankTransactionId == tx.Id, ct) is { } entry)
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
        return Dunning.Due(open, today, Club);
    }

    public async Task<List<FeeClaim>> TerminationSuggestionsAsync(DateOnly today, CancellationToken ct = default)
    {
        var open = await db.FeeClaims.Where(c => c.Status == ClaimStatus.Open).ToListAsync(ct);
        return open.Where(c => Dunning.SuggestTermination(c, today, Club)).ToList();
    }
}
