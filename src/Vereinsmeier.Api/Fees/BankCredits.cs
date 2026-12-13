using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace Vereinsmeier.Api.Fees;

/// <summary>A bank line is assigned either to a fee claim or to a membership application, never to both.</summary>
public static class BankCredits
{
    /// <summary>Credits that wait for a person: not assigned, not ignored.</summary>
    public static readonly Expression<Func<BankTransaction, bool>> Unassigned =
        t => t.Amount > 0 && t.MatchedClaimId == null && t.MatchedApplicationId == null && !t.Ignored;

    public static bool IsAssigned(this BankTransaction t) => t.MatchedClaimId is not null || t.MatchedApplicationId is not null;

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
