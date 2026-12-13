using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Tasks;

/// <summary>
/// Reminds the responsible person 3 days before the due date, on it and then weekly. Each task has its own transaction:
/// the row is locked, judged again and saved together with the mail, so two workers or a restart never send it twice.
/// </summary>
public sealed class TaskReminderJob(VereinsDb db, TaskPeople people, TaskMails mails, TimeProvider clock, ILogger<TaskReminderJob> log) : IDailyMemberJob
{
    public string Name => "task-reminders";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        var latest = today.AddDays(TaskRules.FirstReminderDays);
        var ids = (await db.Tasks.AsNoTracking().Where(t => t.Status == ClubTaskStatus.Open && t.DueOn <= latest).OrderBy(t => t.DueOn).ToListAsync(ct))
            .Where(t => TaskRules.ReminderDue(t, today) is not null).Select(t => t.Id).ToList();
        var sent = 0;
        foreach (var id in ids)
        {
            try
            {
                if (await RemindAsync(id, today, ct)) sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The others must still be reminded; this one is tried again the next day.
                log.LogError(ex, "Task {Id}: reminder failed", id);
            }
            db.ChangeTracker.Clear();
        }
        return sent;
    }

    private async Task<bool> RemindAsync(Guid id, DateOnly today, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await TaskService.LockAsync(db, id, ct) is not { } t || TaskRules.ReminderDue(t, today) is not { } date) return false;
        var lookup = await people.LookupAsync([t], ct);
        // Somebody who left gets nothing any more; the Präsidium sees the task as "neu zuweisen".
        if (lookup.Unavailable(t) is not null) return false;
        var person = lookup.Responsible(t)!;
        if (mails.Address(person) is null)
        {
            log.LogWarning("Task {Id}: the responsible person has no valid address", id);
            return false;
        }
        await mails.ReminderAsync(t, person, await TaskService.ResolutionLabelAsync(db, t, ct), today, ct);
        t.RemindedFor = date;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}

/// <summary>Deletes done and dropped tasks without a resolution after the configured period, with the mails about them.</summary>
public sealed class TaskDeletionJob(VereinsDb db, IOptions<ClubOptions> club, TimeProvider clock) : IDailyMemberJob
{
    public string Name => "task-deletion";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var old = (await db.Tasks.FromSql($"SELECT * FROM tasks WHERE closed_on IS NOT NULL AND resolution_id IS NULL ORDER BY id FOR UPDATE").ToListAsync(ct))
            .Where(t => TaskRules.DeletedFrom(t, club.Value) <= today).ToList();
        if (old.Count == 0) return 0;
        var ids = old.Select(t => t.Id).ToList();
        await db.SentMails.Where(m => m.RelatedId != null && ids.Contains(m.RelatedId.Value)).ExecuteDeleteAsync(ct);
        await db.OutboxMails.Where(m => m.RelatedId != null && ids.Contains(m.RelatedId.Value)).ExecuteDeleteAsync(ct);
        db.Tasks.RemoveRange(old);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return old.Count;
    }
}
