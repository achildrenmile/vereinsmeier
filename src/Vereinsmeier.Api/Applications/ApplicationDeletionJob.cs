using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

/// <summary>
/// Deletes unconfirmed applications after the confirmation period and rejected or lapsed ones after the
/// retention period: the row with household and declarations, the proof file and every mail about it.
/// </summary>
public sealed class ApplicationDeletionJob(VereinsDb db, IFileStore files, IOptions<ClubOptions> club, TimeProvider clock, ILogger<ApplicationDeletionJob> log) : IDailyMemberJob
{
    public string Name => "application-deletion";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var closed = now.AddMonths(-Math.Max(0, club.Value.Application.ClosedRetentionMonths));
        var ids = await db.MembershipApplications.Where(ApplicationIntake.Expired(club.Value, now)).Select(a => a.Id).ToListAsync(ct);
        ids.AddRange(await db.MembershipApplications
            .Where(a => (a.Status == ApplicationStatus.Rejected || a.Status == ApplicationStatus.Lapsed) && (a.ClosedAt ?? a.DecidedAt ?? a.SubmittedAt) <= closed)
            .Select(a => a.Id).ToListAsync(ct));

        var deleted = 0;
        foreach (var id in ids)
        {
            try
            {
                if (await DeleteAsync(id, ct)) deleted++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The others must still be deleted; this one is tried again the next day.
                log.LogError(ex, "Application {Id} could not be deleted", id);
            }
            db.ChangeTracker.Clear();
        }
        return deleted;
    }

    private async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ApplicationIntake.LockAsync(db, ct);
        if (await RemoveAsync(id, ct) is not { } app) return false; // replaced by a new application in the meantime
        // File first: if the database fails afterwards, the row is still there and the next run repeats both.
        if (app.ProofStorageKey is not null) await files.DeleteAsync(app.ProofStorageKey, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Marks one application for deletion and deletes its mails; also used for a confirmed erasure request. The caller holds
    /// the transaction and the intake lock, saves and deletes the proof file. Null if it no longer exists.
    /// </summary>
    public async Task<MembershipApplication?> RemoveAsync(Guid id, CancellationToken ct)
    {
        var app = await db.MembershipApplications.Include(a => a.Household).Include(a => a.Declarations).SingleOrDefaultAsync(a => a.Id == id, ct);
        if (app is not null) await ApplicationIntake.RemoveAsync(db, app, ct);
        return app;
    }
}
