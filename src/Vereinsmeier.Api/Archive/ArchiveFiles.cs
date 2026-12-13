using Microsoft.EntityFrameworkCore;
using Npgsql;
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
    /// Whether a scan uses the file, asked on a connection of its own (the connection of the caller may have lost the answer of a
    /// commit that went through). <c>null</c> when that cannot be found out; the file is then kept.
    /// </summary>
    public static async Task<bool?> InUseAsync(VereinsDb db, string key)
    {
        try
        {
            if (db.Database.GetConnectionString() is not { } connection) return null;
            await using var fresh = new NpgsqlConnection(connection);
            await fresh.OpenAsync(CancellationToken.None);
            await using var command = new NpgsqlCommand("select exists (select 1 from archive_scans where storage_key = @key)", fresh);
            command.Parameters.AddWithValue("key", key);
            return await command.ExecuteScalarAsync(CancellationToken.None) is true;
        }
        catch (Exception)
        {
            return null;
        }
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
                    // A file a scan uses is never deleted, whatever the queue says; and when that cannot be checked, it waits.
                    var used = await InUseAsync(db, row.StorageKey);
                    if (used is null) continue;
                    if (used is false) await store.DeleteAsync(row.StorageKey, CancellationToken.None);
                    db.ArchiveFileDeletions.Remove(row);
                    if (used is false) done++;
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
        // The commit may have gone through although its answer was lost: then a scan uses the file.
        var used = await InUseAsync(db, key);
        if (used is true) return;
        if (used is false)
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
        }
        else log?.LogError("Archive file {Key} is kept until it can be checked whether it is in use", key);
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
