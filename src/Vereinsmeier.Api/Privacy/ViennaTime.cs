using System.Globalization;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

/// <summary>Deadlines count in local time, whatever time zone the server runs in.</summary>
public static class ViennaTime
{
    public static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");

    public static DateTimeOffset Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, Zone);

    public static DateOnly Today(TimeProvider clock) => DateOnly.FromDateTime(Local(clock.GetUtcNow()).DateTime);

    public static string Text(DateTimeOffset t) => Local(t).ToString("dd.MM.yyyy, HH:mm 'Uhr'", De);

    public static string Text(DateOnly d) => d.ToString("dd.MM.yyyy", De);

    /// <summary>
    /// A wall clock time entered by a person as an instant. The hour that exists twice in autumn counts as the first
    /// one, so a deadline is never too late; the hour that does not exist in spring is refused.
    /// </summary>
    public static DateTimeOffset FromLocal(DateTime local)
    {
        if (local.Kind != DateTimeKind.Unspecified) return new DateTimeOffset(local.ToUniversalTime());
        if (Zone.IsInvalidTime(local)) throw new DomainException("Diese Uhrzeit gibt es wegen der Umstellung auf Sommerzeit nicht.");
        var offset = Zone.IsAmbiguousTime(local) ? Zone.GetAmbiguousTimeOffsets(local).Max() : Zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}

/// <summary>Legal deadlines of the GDPR.</summary>
public static class PrivacyDeadlines
{
    public const int ReminderDays = 7;
    public const int MaxExtensionMonths = 2;

    /// <summary>One month after receipt, plus the extension (Art. 12(3)). A missing day becomes the last day of the month.</summary>
    public static DateOnly RequestDue(DateOnly receivedOn, int extensionMonths = 0) => receivedOn.AddMonths(1 + extensionMonths);

    /// <summary>72 real hours after the breach became known (Art. 33(1)), also across a change of the clock.</summary>
    public static DateTimeOffset BreachDue(DateTimeOffset knownAt) => knownAt.AddHours(72);

    /// <summary>For information only, the deadline itself does not move: "Sonntag", "Feiertag (Staatsfeiertag)" or null.</summary>
    public static string? NonWorkingDay(DateOnly d) =>
        Holiday(d) is { } name ? $"Feiertag ({name})"
        : d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? ViennaTime.De.DateTimeFormat.GetDayName(d.DayOfWeek)
        : null;

    /// <summary>Public holidays in Austria (§ 7 ARG).</summary>
    public static string? Holiday(DateOnly d)
    {
        var easter = Easter(d.Year);
        return (d.Month, d.Day) switch
        {
            (1, 1) => "Neujahr",
            (1, 6) => "Heilige Drei Könige",
            (5, 1) => "Staatsfeiertag",
            (8, 15) => "Mariä Himmelfahrt",
            (10, 26) => "Nationalfeiertag",
            (11, 1) => "Allerheiligen",
            (12, 8) => "Mariä Empfängnis",
            (12, 25) => "Christtag",
            (12, 26) => "Stefanitag",
            _ => (d.DayNumber - easter.DayNumber) switch
            {
                1 => "Ostermontag",
                39 => "Christi Himmelfahrt",
                50 => "Pfingstmontag",
                60 => "Fronleichnam",
                _ => null,
            },
        };
    }

    /// <summary>Easter Sunday in the Gregorian calendar (Meeus/Jones/Butcher).</summary>
    public static DateOnly Easter(int year)
    {
        int a = year % 19, b = year / 100, c = year % 100;
        int d = b / 4, e = b % 4, f = (b + 8) / 25, g = (b - f + 1) / 3;
        int h = (19 * a + b - d - g + 15) % 30, i = c / 4, k = c % 4;
        int l = (32 + 2 * e + 2 * i - h - k) % 7, m = (a + 11 * h + 22 * l) / 451;
        var n = h + l - 7 * m + 114;
        return new DateOnly(year, n / 31, n % 31 + 1);
    }
}
