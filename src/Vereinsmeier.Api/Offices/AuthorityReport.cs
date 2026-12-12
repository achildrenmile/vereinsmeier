using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Offices;

public enum AuthorityReportKind
{
    /// <summary>New representative (§ 14 (2) VerG).</summary>
    Representative,
    /// <summary>Changed address for service of the club (§ 14 (3) VerG).</summary>
    ServiceAddress,
    /// <summary>Changed statutes, notified like a new foundation (§ 14 (1) VerG); no deadline of four weeks.</summary>
    Statutes,
    /// <summary>A representative left without a successor. The law does not name it; voluntary.</summary>
    Departure,
}

public enum AuthorityReportStatus { Open, Done, NotNeeded }

public enum ReportChannel { Online, Email, Post, InPerson }

/// <summary>
/// Something the club has to report to the association authority (UC-G-02). A person reports it outside the app and
/// records that. Place of birth, birth date and address are only kept while the report is open.
/// </summary>
public sealed class AuthorityReport : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public AuthorityReportKind Kind { get; set; }
    public AuthorityReportStatus Status { get; set; }
    public Guid? OfficeTermId { get; set; }
    /// <summary>Resolution that changed the statutes.</summary>
    public Guid? ResolutionId { get; set; }

    public string? Function { get; set; }
    /// <summary>Set when the report is closed; until then the name comes from the member record.</summary>
    [AuditRedacted] public string? PersonName { get; set; }
    /// <summary>Appointment, change of the address, resolution or end of the term; the deadline counts from here.</summary>
    public DateOnly EventOn { get; set; }
    /// <summary>Start (or end) of the power of representation.</summary>
    public DateOnly? EffectiveOn { get; set; }
    public DateOnly? DueOn { get; set; }

    /// <summary>Asked for this report only and deleted when it is closed.</summary>
    [AuditRedacted] public string? BirthPlace { get; set; }
    /// <summary>Only if the member record has none or another one is needed; deleted when the report is closed.</summary>
    [AuditRedacted] public DateOnly? BirthDate { get; set; }
    /// <summary>Address for service of the person, if it differs from the member record; deleted when the report is closed.</summary>
    [AuditRedacted] public string? Address { get; set; }

    /// <summary>When the first of these details was entered; they are deleted some months later, also while the report is open.</summary>
    public DateTimeOffset? DetailsSavedAt { get; set; }

    public DateOnly? ReportedOn { get; set; }
    public ReportChannel? Channel { get; set; }
    /// <summary>Reference number or a note on the answer of the authority.</summary>
    [AuditRedacted] public string? Confirmation { get; set; }
    [AuditRedacted] public string? NoReportReason { get; set; }
    /// <summary>Changed statutes: from this day the club may act on them, as noted by a person.</summary>
    public DateOnly? StatutesUsableFrom { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset? ClosedAt { get; set; }
    public string? ClosedBy { get; set; }
    public DateTimeOffset? FirstReminderSentAt { get; set; }
    public DateTimeOffset? SecondReminderSentAt { get; set; }

    public void ForgetDetails() => (BirthPlace, BirthDate, Address, DetailsSavedAt) = (null, null, null, null);
}

/// <summary>Address of the club for service by authorities (one row). Often a private address, so its value stays out of the audit log.</summary>
public sealed class ClubServiceAddress : IAudited
{
    public static readonly Guid SingletonId = new("00000000-0000-0000-0000-000000000001");

    public Guid Id { get; set; } = SingletonId;
    [AuditRedacted] public string Address { get; set; } = "";
    /// <summary>Real day from which it applies; null: not known, recorded for the first time.</summary>
    public DateOnly? ValidFrom { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

public static class AuthorityDeadlines
{
    public const int FirstReminderDays = 14;
    public const int SecondReminderDaysBefore = 7;

    /// <summary>§ 14 (2) and (3) VerG: four weeks after the appointment or the change. Weeks, so month ends do not matter.</summary>
    public static DateOnly Due(DateOnly eventOn) => eventOn.AddDays(28);

    public static DateOnly? DueFor(AuthorityReportKind kind, DateOnly eventOn) =>
        kind is AuthorityReportKind.Representative or AuthorityReportKind.ServiceAddress ? Due(eventOn) : null;

    /// <summary>Two weeks after the event; also for changed statutes, although they have no deadline. A voluntary report counts from the day somebody created it.</summary>
    public static bool FirstReminderDue(AuthorityReport r, DateOnly today) => r is { Status: AuthorityReportStatus.Open, FirstReminderSentAt: null }
        && (r.Kind == AuthorityReportKind.Departure ? ClubTime.Date(r.CreatedAt) : r.EventOn).AddDays(FirstReminderDays) <= today;

    /// <summary>Day on which the personal details are deleted; null: there are none.</summary>
    public static DateOnly? DetailsDeletedOn(AuthorityReport r, int months) => r.DetailsSavedAt is { } at ? ClubTime.Date(at).AddMonths(months) : null;

    public static bool SecondReminderDue(AuthorityReport r, DateOnly today) => r is { Status: AuthorityReportStatus.Open, SecondReminderSentAt: null, DueOn: { } due }
        && due.AddDays(-SecondReminderDaysBefore) <= today;

    public static bool Overdue(AuthorityReport r, DateOnly today) => r.Status == AuthorityReportStatus.Open && r.DueOn < today;
}
