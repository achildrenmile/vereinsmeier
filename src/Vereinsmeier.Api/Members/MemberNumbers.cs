using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

/// <summary>Member numbers are assigned one admission at a time.</summary>
public static class MemberNumbers
{
    private const long LockKey = 0x766D_0001;

    /// <summary>
    /// Serialises admissions and payments of applications until the end of the current transaction. Can be taken repeatedly.
    /// Lock order: this one first, then a bank line (BankCredits.LockAsync), the audit lock of VereinsDb.SaveChangesAsync last.
    /// </summary>
    public static Task LockAsync(VereinsDb db, CancellationToken ct = default) =>
        db.Database.CurrentTransaction is null
            ? throw new InvalidOperationException("The admission lock needs a transaction.")
            : db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockKey})", ct);

    /// <summary>The next free number; the lock keeps it free until the transaction ends.</summary>
    public static async Task<int> NextAsync(VereinsDb db, CancellationToken ct = default)
    {
        await LockAsync(db, ct);
        return (await db.Members.MaxAsync(m => m.Number, ct) ?? 0) + 1;
    }
}
