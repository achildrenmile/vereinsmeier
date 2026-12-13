using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Tasks;

public enum ClubTaskStatus { Open, Done, Dropped }

/// <summary>
/// A task from a resolution, from an agenda item or on its own (UC-B-05). It refers to the resolution but never changes
/// it. The texts are free text and may name people, so the audit log records that they changed, not what they said.
/// </summary>
public sealed class ClubTask : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [AuditRedacted] public string Title { get; set; } = "";
    [AuditRedacted] public string? Note { get; set; }
    public DateOnly DueOn { get; set; }
    /// <summary>The responsible member; null after the member was anonymised.</summary>
    public Guid? ResponsibleId { get; set; }
    /// <summary>The person had a function in the Präsidium when the task was given to them. Without it later, the task needs somebody else.</summary>
    public bool AsPraesidium { get; set; }
    /// <summary>The day the responsible person got the task and the mail about it.</summary>
    public DateOnly AssignedOn { get; set; }

    public Guid? ResolutionId { get; set; }
    public Guid? MeetingId { get; set; }
    /// <summary>Text of the agenda item; agenda items have no id of their own.</summary>
    [AuditRedacted] public string? AgendaItem { get; set; }

    public ClubTaskStatus Status { get; set; }
    /// <summary>The real day the task was marked as done or dropped, set by the server.</summary>
    public DateOnly? ClosedOn { get; set; }
    /// <summary>Login that closed the task, and the member it belongs to if it is linked.</summary>
    [AuditRedacted] public string? ClosedBy { get; set; }
    public Guid? ClosedByMemberId { get; set; }
    /// <summary>Result of a done task (optional) or the reason why it was dropped.</summary>
    [AuditRedacted] public string? ClosingText { get; set; }

    public DateOnly CreatedOn { get; set; }
    /// <summary>The reminder date that was served last, see <see cref="TaskRules.ReminderDue"/>. Saved together with the mail.</summary>
    public DateOnly? RemindedFor { get; set; }
    /// <summary>Counts the changes made by people, so nobody overwrites a change they have not seen.</summary>
    public int Revision { get; set; } = 1;
}

public enum TaskAnswer { Task, NoTask }

/// <summary>
/// Asks once whether an adopted resolution leads to a task. It is created together with the resolution, so rejected
/// resolutions and those from before this feature have none.
/// </summary>
public sealed class TaskQuestion : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ResolutionId { get; set; }
    /// <summary>Null: not answered yet.</summary>
    public TaskAnswer? Answer { get; set; }
    public DateTimeOffset? AnsweredAt { get; set; }
}

public sealed class TaskOptions
{
    /// <summary>Done and dropped tasks without a resolution are deleted after this time.</summary>
    public int RetentionMonths { get; set; } = 24;
}

public static class TaskRules
{
    public const int FirstReminderDays = 3;
    public const int RepeatDays = 7;

    /// <summary>The latest reminder date up to today: 3 days before the due date, on it, then every 7 days.</summary>
    public static DateOnly? LastReminderDate(DateOnly dueOn, DateOnly today)
    {
        if (today < dueOn.AddDays(-FirstReminderDays)) return null;
        if (today < dueOn) return dueOn.AddDays(-FirstReminderDays);
        return dueOn.AddDays((today.DayNumber - dueOn.DayNumber) / RepeatDays * RepeatDays);
    }

    /// <summary>
    /// The reminder date to serve today, or null. After days without a running job only the latest missed one counts.
    /// Dates up to the day of the assignment are covered by the mail about the assignment.
    /// </summary>
    public static DateOnly? ReminderDue(ClubTask t, DateOnly today) =>
        t.Status == ClubTaskStatus.Open && LastReminderDate(t.DueOn, today) is { } date && date > t.AssignedOn && (t.RemindedFor is null || date > t.RemindedFor)
            ? date : null;

    public static bool Overdue(ClubTask t, DateOnly today) => t.Status == ClubTaskStatus.Open && t.DueOn < today;

    public static int RetentionMonths(ClubOptions club) => Math.Max(1, club.Tasks.RetentionMonths);

    /// <summary>Null: the task stays (it is open or belongs to a resolution).</summary>
    public static DateOnly? DeletedFrom(ClubTask t, ClubOptions club) => t.ResolutionId is null ? t.ClosedOn?.AddMonths(RetentionMonths(club)) : null;
}

public static class TaskMapping
{
    public static void AddTasks(this ModelBuilder b)
    {
        b.Entity<ClubTask>(e =>
        {
            e.HasIndex(t => new { t.Status, t.DueOn });
            e.HasIndex(t => t.ResponsibleId);
            e.HasIndex(t => t.ResolutionId);
            e.HasIndex(t => t.MeetingId);
            e.Property(t => t.Status).HasConversion<string>();
        });
        b.Entity<TaskQuestion>(e =>
        {
            e.HasIndex(q => q.ResolutionId).IsUnique();
            e.Property(q => q.Answer).HasConversion<string>();
        });
    }
}
