using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Offices;

public enum OfficeAppointment
{
    /// <summary>Elected by the general assembly.</summary>
    Elected,
    /// <summary>Co-opted by the Präsidium; the next general assembly has to confirm it.</summary>
    Coopted,
}

public enum OfficeEndReason { EndOfTerm, Resignation, Removal, Death }

/// <summary>
/// Term of one member in a function of the representative body (UC-G-01). A re-election is a new term; the old one stays.
/// The name comes from the member record, so anonymising the member removes it here as well.
/// </summary>
public sealed class OfficeTerm : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MemberId { get; set; }
    public string Function { get; set; } = "";

    public OfficeAppointment Appointment { get; set; }
    /// <summary>Real date of the election or co-option; never changed or backdated.</summary>
    public DateOnly AppointedOn { get; set; }
    /// <summary>Null only for an appointment from before the resolution register existed (<see cref="RecordedLater"/>).</summary>
    public Guid? ResolutionId { get; set; }
    public bool RecordedLater { get; set; }

    public DateOnly StartsOn { get; set; }
    /// <summary>Planned end. Nothing happens on that day: the holder stays until a person records the outcome.</summary>
    public DateOnly PlannedEnd { get; set; }

    /// <summary>Co-option only: day of the general assembly that confirmed it; null: still open.</summary>
    public DateOnly? ConfirmedOn { get; set; }
    public Guid? ConfirmationResolutionId { get; set; }

    /// <summary>Day on which the club received the declaration of resignation.</summary>
    public DateOnly? ResignationReceivedOn { get; set; }

    /// <summary>
    /// First day without the function. Lies in the future only if a person recorded a successor who starts later or a
    /// resignation with a later effective date.
    /// </summary>
    public DateOnly? EndedOn { get; set; }
    public OfficeEndReason? EndReason { get; set; }
    public Guid? EndResolutionId { get; set; }
    [AuditRedacted] public string? EndNote { get; set; }
    /// <summary>The term was already over when it was recorded, as club history; it says nothing about today.</summary>
    public bool EndedWhenRecorded { get; set; }

    public DateTimeOffset RecordedAt { get; set; }
    public string RecordedBy { get; set; } = "";
    /// <summary>When the end was entered; an earlier <see cref="EndedOn"/> is marked as entered with effect for the past.</summary>
    public DateTimeOffset? EndRecordedAt { get; set; }

    /// <summary>Latest change by a person, one of <see cref="OfficeChange"/>; null: unchanged since it was recorded.</summary>
    public string? LastChange { get; set; }
    public DateTimeOffset? ChangedAt { get; set; }
    public string? ChangedBy { get; set; }
    public DateTimeOffset? ReminderSentAt { get; set; }
    public DateTimeOffset? ConfirmationReminderSentAt { get; set; }

    /// <summary>Noted by a person after changing the role in the identity provider; the app never changes roles.</summary>
    public DateTimeOffset? RoleGrantedAt { get; set; }
    public string? RoleGrantedBy { get; set; }
    public DateTimeOffset? RoleWithdrawnAt { get; set; }
    public string? RoleWithdrawnBy { get; set; }
}

/// <summary>What a person did to a term. Stored as text, so the audit log says it in words.</summary>
public static class OfficeChange
{
    public const string Confirmed = nameof(Confirmed), Resigned = nameof(Resigned), Ended = nameof(Ended), Replaced = nameof(Replaced),
        ResignationUndone = nameof(ResignationUndone), EndUndone = nameof(EndUndone),
        /// <summary>The end of a term recorded as club history was taken back: from now on it counts as running.</summary>
        HistoryReopened = nameof(HistoryReopened), RoleGranted = nameof(RoleGranted), RoleWithdrawn = nameof(RoleWithdrawn);
}

/// <summary>Who holds a function on a day. Pure rules.</summary>
public static class OfficeRules
{
    /// <summary>§ 5 (3) VerG: the representative body has at least two persons.</summary>
    public const int MinimumPersons = 2;
    /// <summary>§ 5 (2) VerG: the general assembly is convened at least every five years.</summary>
    public const int MaxAssemblyYears = 5;

    /// <summary>No real date is further away; this also keeps every calculation inside the calendar.</summary>
    private const int MaxYearsAway = 100;

    public static void RequirePlausible(DateOnly today, params DateOnly?[] dates)
    {
        if (dates.Any(d => d < today.AddYears(-MaxYearsAway) || d > today.AddYears(MaxYearsAway)))
            throw new DomainException($"Das Datum liegt mehr als {MaxYearsAway} Jahre entfernt. Bitte das Jahr prüfen.");
    }

    /// <summary>The date lies before the day on which somebody entered it.</summary>
    public static bool Backdated(DateOnly? date, DateTimeOffset? recordedAt) => recordedAt is { } at && date < ClubTime.Date(at);

    /// <summary>The function is held until a person records its end, also after the planned end.</summary>
    public static bool HoldsOn(OfficeTerm t, DateOnly day) => t.StartsOn <= day && (t.EndedOn is not { } end || day < end);

    /// <summary>In office at the start of the day: somebody elected that day is not yet, whoever is replaced that day still is.</summary>
    public static bool HeldBefore(OfficeTerm t, DateOnly day) => HoldsOn(t, day.AddDays(-1));

    public static bool Expired(OfficeTerm t, DateOnly today) => t.EndedOn is null && t.PlannedEnd < today;

    /// <summary>First day on which the seat is free: the recorded end, else the planned one, but never before tomorrow while nobody recorded the outcome.</summary>
    public static DateOnly OccupiedUntil(OfficeTerm t, DateOnly today) => t.EndedOn ?? (t.PlannedEnd > today ? t.PlannedEnd : today.AddDays(1));

    /// <summary>The seat is also taken for <paramref name="t"/>: some day of it finds <paramref name="seats"/> other terms of the function.</summary>
    public static bool SeatsTaken(OfficeTerm t, IEnumerable<OfficeTerm> sameFunction, int seats, DateOnly today)
    {
        var until = OccupiedUntil(t, today);
        var others = sameFunction.Where(o => o.Id != t.Id && o.StartsOn < until && OccupiedUntil(o, today) > t.StartsOn).ToList();
        // The number of holders only grows on a first day.
        return others.Select(o => o.StartsOn > t.StartsOn ? o.StartsOn : t.StartsOn).Distinct()
            .Any(day => others.Count(o => o.StartsOn <= day && OccupiedUntil(o, today) > day) >= seats);
    }

    /// <summary>
    /// How many persons the general assembly has to elect so that a function has as many holders on <paramref name="day"/> as
    /// today, at least one. Terms that are over by then or resigned do not count, successors already recorded do.
    /// </summary>
    public static int ToElect(IReadOnlyCollection<OfficeTerm> sameFunction, int seats, DateOnly today, DateOnly day)
    {
        var holders = sameFunction.Where(t => HoldsOn(t, today)).Select(t => t.MemberId).Distinct().Count();
        var staying = sameFunction.Where(t => HoldsOn(t, day) && t.PlannedEnd > day && t.ResignationReceivedOn is null).Select(t => t.MemberId).Distinct().Count();
        return Math.Max(0, Math.Min(seats, Math.Max(1, holders)) - staying);
    }
}
