using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Archive;

/// <summary>
/// Files of the archive that have to be deleted. The key is stored in the transaction of the change that makes the file superfluous;
/// after the commit the file is deleted, and whatever fails is tried again by the daily job until it is gone.
/// </summary>
public static class ArchiveFiles
{
    /// <summary>In the transaction of the caller; does not save.</summary>
    public static void Queue(VereinsDb db, string key, TimeProvider clock)
    {
        if (db.ArchiveFileDeletions.Local.Any(f => f.StorageKey == key)) return;
        db.ArchiveFileDeletions.Add(new ArchiveFileDeletion { StorageKey = key, CreatedAt = clock.GetUtcNow() });
    }

    /// <summary>
    /// Deletes the queued files. Never throws because of a file: what fails stays queued. <paramref name="daily"/> counts the day as a
    /// failed one (once per day); a file that failed on enough days is an open task for the Präsidium.
    /// </summary>
    public static async Task<int> DrainAsync(VereinsDb db, IFileStore? store, TimeProvider clock, ILogger? log, bool daily = false, CancellationToken ct = default)
    {
        if (store is null) return 0;
        var done = 0;
        try
        {
            var today = ClubTime.Today(clock);
            foreach (var row in await db.ArchiveFileDeletions.OrderBy(f => f.CreatedAt).Take(500).ToListAsync(ct))
            {
                try
                {
                    await store.DeleteAsync(row.StorageKey, CancellationToken.None);
                    db.ArchiveFileDeletions.Remove(row);
                    done++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log?.LogError("Archive file {Key} could not be deleted yet: {Error}", row.StorageKey, ex.GetType().Name);
                    if (daily && row.LastFailedOn != today) (row.FailedDays, row.LastFailedOn) = (row.FailedDays + 1, today);
                }
            }
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogError("Archive files could not be deleted: {Error}", ex.GetType().Name);
        }
        return done;
    }

    /// <summary>For a file that was written, but whose transaction failed: deleted now, or queued by itself if that does not work.</summary>
    public static async Task ForgetAsync(VereinsDb db, IFileStore store, TimeProvider clock, ILogger? log, string key)
    {
        try
        {
            await store.DeleteAsync(key, CancellationToken.None);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogError("Archive file {Key} could not be deleted yet: {Error}", key, ex.GetType().Name);
        }
        try
        {
            // The failed transaction may have left changes behind in the context; they are not ours to save.
            db.ChangeTracker.Clear();
            Queue(db, key, clock);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogError("Archive file {Key} could not be queued either: {Error}", key, ex.GetType().Name);
        }
    }

    public static Task<int> OpenAsync(VereinsDb db, ArchiveOptions o, CancellationToken ct) =>
        db.ArchiveFileDeletions.CountAsync(f => f.FailedDays >= Math.Max(1, o.FileDeletionOpenDays), ct);
}
