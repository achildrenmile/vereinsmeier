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
        var unconfirmed = ApplicationIntake.ExpiryCutoff(club.Value, now);
        var closed = now.AddMonths(-Math.Max(0, club.Value.Application.ClosedRetentionMonths));
        var due = db.MembershipApplications.Where(a =>
            (a.Status == ApplicationStatus.Unconfirmed && a.SubmittedAt <= unconfirmed)
            || ((a.Status == ApplicationStatus.Rejected || a.Status == ApplicationStatus.Lapsed) && (a.ClosedAt ?? a.DecidedAt ?? a.SubmittedAt) <= closed));

        var deleted = 0;
        foreach (var id in await due.Select(a => a.Id).ToListAsync(ct))
        {
            try
            {
                await DeleteAsync(id, ct);
                deleted++;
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

    private async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ApplicationIntake.LockAsync(db, ct);
        var app = await db.MembershipApplications.Include(a => a.Household).Include(a => a.Declarations).SingleAsync(a => a.Id == id, ct);
        // File first: if the database fails afterwards, the row is still there and the next run repeats both.
        if (app.ProofStorageKey is not null) await files.DeleteAsync(app.ProofStorageKey, ct);
        await db.SentMails.Where(m => m.RelatedId == id).ExecuteDeleteAsync(ct);
        await db.OutboxMails.Where(m => m.RelatedId == id).ExecuteDeleteAsync(ct);
        db.MembershipApplications.Remove(app);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
