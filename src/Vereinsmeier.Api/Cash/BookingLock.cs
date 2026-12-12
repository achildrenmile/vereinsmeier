using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Cash;

/// <summary>
/// Keeps bookings and the closing of a year apart. Everything that writes cash book lines or payments takes the lock
/// shared, before it checks whether the year is open; closing a year and importing a statement take it exclusively.
/// Lock order: admission (MemberNumbers), this one, bank line, fee claim, the audit lock of VereinsDb.SaveChangesAsync last.
/// </summary>
public static class BookingLock
{
    private const long Key = 7300830;

    /// <summary>Takes the lock until the end of the current transaction. Can be taken repeatedly.</summary>
    public static Task SharedAsync(VereinsDb db, CancellationToken ct) =>
        db.Database.CurrentTransaction is null
            ? throw new InvalidOperationException("The booking lock needs a transaction.")
            : db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock_shared({Key})", ct);

    /// <summary>Runs the work under the shared lock, in the caller's transaction or in an own one.</summary>
    public static Task<T> BookAsync<T>(VereinsDb db, Func<Task<T>> work, CancellationToken ct) => RunAsync(db, false, work, ct);

    /// <summary>Runs the work while nobody else books.</summary>
    public static Task<T> ExclusiveAsync<T>(VereinsDb db, Func<Task<T>> work, CancellationToken ct) => RunAsync(db, true, work, ct);

    private static async Task<T> RunAsync<T>(VereinsDb db, bool exclusive, Func<Task<T>> work, CancellationToken ct)
    {
        await using var own = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        if (exclusive) await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({Key})", ct);
        else await SharedAsync(db, ct);
        var result = await work();
        if (own is not null) await own.CommitAsync(ct);
        return result;
    }
}
