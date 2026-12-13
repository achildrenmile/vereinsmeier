using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Tasks;

/// <summary>
/// Mails to the responsible person. They go to the outbox in the caller's transaction (ADR 0007). The subject holds no
/// text of the task, because the mail log keeps it.
/// </summary>
public sealed class TaskMails(PraesidiumMail mail)
{
    public const string AssignedKind = "task-assigned";
    public const string ReminderKind = "task-reminder";
    public static readonly string[] Kinds = [AssignedKind, ReminderKind];

    public string? Address(Member m) => mail.Valid([m.Email]).FirstOrDefault();

    public Task AssignedAsync(ClubTask t, Member to, string? resolution, DateOnly today, CancellationToken ct) =>
        QueueAsync(t, to, $"Neue Aufgabe, {(t.DueOn < today ? "fällig seit" : "fällig am")} {ClubTime.Text(t.DueOn)}", "du bist für eine Aufgabe im Verein verantwortlich:", resolution, AssignedKind, ct);

    public Task ReminderAsync(ClubTask t, Member to, string? resolution, DateOnly today, CancellationToken ct)
    {
        var due = ClubTime.Text(t.DueOn);
        var (subject, intro) = t.DueOn.CompareTo(today) switch
        {
            > 0 => ($"Erinnerung: Aufgabe fällig am {due}", "diese Aufgabe ist bald fällig:"),
            0 => ($"Erinnerung: Aufgabe heute fällig ({due})", "diese Aufgabe ist heute fällig:"),
            _ => ($"Erinnerung: Aufgabe überfällig seit {due}", "diese Aufgabe ist überfällig:"),
        };
        return QueueAsync(t, to, subject, intro, resolution, ReminderKind, ct);
    }

    private Task QueueAsync(ClubTask t, Member to, string subject, string intro, string? resolution, string kind, CancellationToken ct)
    {
        var address = Address(to) ?? throw new DomainException("Die verantwortliche Person hat keine gültige E-Mail-Adresse.");
        var body = $"{Greeting(to.FirstName)}\n\n{intro}\n\n{t.Title}\nFällig am {ClubTime.Text(t.DueOn)}\n"
            + (resolution is null ? "" : $"Beschluss {resolution}\n")
            + (t.Note is null ? "" : $"\nNotiz:\n{t.Note}\n")
            + $"\nIst sie erledigt? Dann trag das bitte hier ein:\n{mail.Link("/aufgaben")}\n\nvereinsmeier";
        return mail.QueueAsync(address, subject, body, kind, t.Id, ct: ct);
    }

    /// <summary>First line of every mail; also tells whose mail it was when a family shares one address.</summary>
    public static string Greeting(string firstName) => $"Hallo {firstName},";
}
