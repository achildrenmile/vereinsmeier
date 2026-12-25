using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

/// <summary>A bank line is assigned either to a fee claim or to a membership application, never to both.</summary>
public static class BankCredits
{
    /// <summary>Credits that wait for a person: not assigned, not ignored.</summary>
    public static readonly Expression<Func<BankTransaction, bool>> Unassigned =
        t => t.Amount > 0 && t.MatchedClaimId == null && t.MatchedApplicationId == null && !t.Ignored;

    /// <summary>Decided: assigned, or marked as no membership fee.</summary>
    public static bool IsAssigned(this BankTransaction t) => t.MatchedClaimId is not null || t.MatchedApplicationId is not null || t.Ignored;

    /// <summary>Makes the cash book line a fee and remembers what it was, so that the assignment can be undone.</summary>
    public static void MarkFee(this CashEntry entry, Guid claimId)
    {
        entry.PreviousCategory = entry.Category;
        entry.Category = CashCategories.Fees;
        entry.FeeClaimId = claimId;
    }

    /// <summary>The way back; a category that somebody has changed since then stays.</summary>
    public static void RestoreCategory(this CashEntry entry, string setTo)
    {
        if (entry.Category == setTo) entry.Category = entry.PreviousCategory ?? CashCategories.Uncategorized;
        entry.PreviousCategory = null;
    }

    /// <summary>More than what is open is accepted only if the person knows it.</summary>
    public static void RequireFits(BankTransaction tx, FeeClaim claim, bool overpaid)
    {
        var rest = claim.Amount - claim.PaidAmount;
        if (tx.Amount > rest && !overpaid)
            throw new DomainException($"Die Gutschrift ist höher als der offene Betrag von {rest:0.00} €. Bitte bestätigen, dass sie trotzdem ganz zu diesem Beitrag gehört.");
    }

    /// <summary>Takes a payment off a claim that turned out wrong. The claim is open again, or written off if it was before.</summary>
    public static async Task TakeOffAsync(VereinsDb db, FeeClaim claim, decimal amount, CancellationToken ct)
    {
        claim.PaidAmount -= amount;
        claim.Status = claim.PaidAmount >= claim.Amount ? ClaimStatus.Paid
            : await db.ClaimWriteOffs.AnyAsync(w => w.ClaimId == claim.Id, ct) ? ClaimStatus.Cancelled : ClaimStatus.Open;
    }

    /// <summary>The first payment of an application made the person a member; taking it back is no correction of a booking.</summary>
    public static async Task RequireNoApplicationAsync(VereinsDb db, Guid claimId, CancellationToken ct)
    {
        if (await FromApplicationAsync(db, claimId, ct))
            throw new DomainException("Diese Zahlung gehört zu einem Aufnahmeantrag. Mit ihr begann die Mitgliedschaft; sie lässt sich hier nicht zurücknehmen.");
    }

    public static Task<bool> FromApplicationAsync(VereinsDb db, Guid claimId, CancellationToken ct) =>
        db.FeeClaims.AnyAsync(c => c.Id == claimId && db.MembershipApplications.Any(a => a.MemberId == c.MemberId && a.FeeYear == c.Year), ct);

    /// <summary>Loads the line with a row lock until the end of the transaction, so two people cannot assign it at the same time.</summary>
    public static async Task<BankTransaction?> LockAsync(this DbSet<BankTransaction> set, Guid id, CancellationToken ct = default)
    {
        var tx = (await set.FromSql($"SELECT * FROM bank_transactions WHERE id = {id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault();
        // An instance that was already tracked keeps its old values without this.
        if (tx is not null) await set.Entry(tx).ReloadAsync(ct);
        return tx;
    }

    /// <summary>Loads the claim with a row lock, so that the outstanding amount cannot change until the end of the transaction.</summary>
    public static async Task<FeeClaim?> LockAsync(this DbSet<FeeClaim> set, Guid id, CancellationToken ct = default)
    {
        var claim = (await set.FromSql($"SELECT * FROM fee_claims WHERE id = {id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault();
        if (claim is not null) await set.Entry(claim).ReloadAsync(ct);
        return claim;
    }
}
