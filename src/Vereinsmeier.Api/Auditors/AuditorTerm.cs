using System.ComponentModel.DataAnnotations.Schema;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Auditors;

public enum AuditorAppointment
{
    /// <summary>Elected by the general assembly (§ 5 (5) VerG).</summary>
    Elected,
    /// <summary>Selected by the Präsidium until the next general assembly, e.g. after an auditor dropped out (§ 5 (5) VerG).</summary>
    Provisional,
}

/// <summary>
/// Term of one auditor (UC-K-05). A re-election is a new term; the old one stays. The person is a member or an external
/// person with name and email. Name, email and note are redacted in the audit log, because they must be deletable.
/// </summary>
public sealed class AuditorTerm : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? MemberId { get; set; }
    /// <summary>External person only; for a member the name comes from the member record.</summary>
    [AuditRedacted] public string? Name { get; set; }
    /// <summary>External person only, lower case; the verified login address that gives access.</summary>
    [AuditRedacted] public string? Email { get; set; }

    public AuditorAppointment Appointment { get; set; }
    /// <summary>Real date of the election or selection; never changed or backdated.</summary>
    public DateOnly AppointedOn { get; set; }
    /// <summary>Null only for an election from before the resolution register existed (<see cref="RecordedLater"/>).</summary>
    public Guid? ResolutionId { get; set; }
    public bool RecordedLater { get; set; }

    public DateOnly StartsOn { get; set; }
    /// <summary>Last day of the term as planned.</summary>
    public DateOnly PlannedEnd { get; set; }
    public int FirstFiscalYear { get; set; }
    /// <summary>Reduced when the term ends early; before the first year if nothing is to be audited any more.</summary>
    public int LastFiscalYear { get; set; }

    /// <summary>Real day on which the person dropped out before the planned end.</summary>
    public DateOnly? EndedOn { get; set; }
    [AuditRedacted] public string? EndNote { get; set; }

    public DateTimeOffset RecordedAt { get; set; }
    public string RecordedBy { get; set; } = "";
    public DateTimeOffset? ReminderSentAt { get; set; }

    /// <summary>Noted by a person after changing the role in the identity provider; the app never changes roles.</summary>
    public DateTimeOffset? RoleGrantedAt { get; set; }
    public string? RoleGrantedBy { get; set; }
    public DateTimeOffset? RoleWithdrawnAt { get; set; }
    public string? RoleWithdrawnBy { get; set; }

    public DateTimeOffset? AnonymisedAt { get; set; }

    /// <summary>Same member, or the same external address.</summary>
    [NotMapped] public string PersonKey => MemberId is { } id ? "m:" + id : AnonymisedAt is null ? "e:" + Email : "a:" + Id;
}

/// <summary>When a term is in force and which fiscal years it covers. Pure rules; the fiscal year is the calendar year.</summary>
public static class AuditorRules
{
    /// <summary>§ 5 (5) VerG: at least two auditors.</summary>
    public const int Minimum = 2;

    /// <summary>A gap up to this long between two terms still counts as consecutive (the assembly meets a little later).</summary>
    private const int ConsecutiveGapDays = 366;

    /// <summary>
    /// Last day of the term: the planned end, an earlier drop-out, or for a provisional selection the first general
    /// assembly held after it.
    /// </summary>
    /// <param name="assemblies">Days of general assemblies that were held.</param>
    public static DateOnly LastDay(AuditorTerm t, IEnumerable<DateOnly> assemblies)
    {
        var last = t.EndedOn ?? t.PlannedEnd;
        if (t.Appointment == AuditorAppointment.Provisional
            && assemblies.Where(a => a > t.AppointedOn).Select(a => (DateOnly?)a).Min() is { } next && next < last)
            last = next;
        return last;
    }

    /// <summary>Last fiscal year the term covers. The assembly that ends a provisional selection discusses the years before it.</summary>
    public static int LastYear(AuditorTerm t, IEnumerable<DateOnly> assemblies)
    {
        var days = assemblies as IReadOnlyCollection<DateOnly> ?? assemblies.ToList();
        var end = LastDay(t, days);
        return end < (t.EndedOn ?? t.PlannedEnd) ? Math.Min(t.LastFiscalYear, end.Year - 1) : t.LastFiscalYear;
    }

    public static bool InForce(AuditorTerm t, DateOnly day, IEnumerable<DateOnly> assemblies) =>
        t.StartsOn <= day && day <= LastDay(t, assemblies);

    public static bool Covers(AuditorTerm t, int year, IEnumerable<DateOnly> assemblies) =>
        t.FirstFiscalYear <= year && year <= LastYear(t, assemblies);

    /// <summary>Elected terms in a row up to and including this one; provisional selections bridge but do not count.</summary>
    public static int ConsecutiveTerms(AuditorTerm term, IEnumerable<AuditorTerm> all, IReadOnlyCollection<DateOnly> assemblies)
    {
        var count = 0;
        var start = term.StartsOn;
        foreach (var t in all.Where(t => t.PersonKey == term.PersonKey && t.StartsOn <= term.StartsOn).OrderByDescending(t => t.StartsOn))
        {
            if (t.Id != term.Id && LastDay(t, assemblies).AddDays(ConsecutiveGapDays) < start) break;
            if (t.Appointment == AuditorAppointment.Elected) count++;
            start = t.StartsOn;
        }
        return count;
    }
}

/// <summary>§ 21 VerG: statement within five months after year-end, audit within four months after the statement.</summary>
public sealed record AuditDeadlines(int Year, DateOnly StatementDue, DateOnly? StatementOn, DateOnly AuditDue, DateOnly? AuditedOn)
{
    public static AuditDeadlines For(int year, DateOnly? statementOn, DateOnly? auditedOn)
    {
        var statementDue = new DateOnly(year, 12, 31).AddMonths(5);
        // Without a statement the latest lawful date is shown.
        return new(year, statementDue, statementOn, (statementOn ?? statementDue).AddMonths(4), auditedOn);
    }

    public bool StatementOverdue(DateOnly today) => StatementOn is null && today > StatementDue;
    public bool AuditOverdue(DateOnly today) => AuditedOn is null && today > AuditDue;
}
