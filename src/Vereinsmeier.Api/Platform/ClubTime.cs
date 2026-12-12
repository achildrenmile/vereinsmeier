using System.Globalization;

namespace Vereinsmeier.Api.Platform;

/// <summary>
/// Local time of the club. Every business date (resolutions, terms, fees, deadlines) comes from here, so it does not
/// depend on the time zone of the server. The zone is set once at startup from <c>Club:TimeZone</c>.
/// </summary>
public static class ClubTime
{
    public const string DefaultZone = "Europe/Vienna";

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    public static TimeZoneInfo Zone { get; private set; } = Find(DefaultZone);

    /// <summary>Only for startup: the zone applies to the whole process.</summary>
    public static void UseZone(string? id) => Zone = Find(id);

    /// <summary>An unknown zone, or an image without time zone data, stops the start instead of giving wrong dates.</summary>
    public static TimeZoneInfo Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) id = DefaultZone;
        return TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out var zone)
            ? zone
            : throw new InvalidOperationException($"Club:TimeZone: time zone '{id}' is unknown or the time zone data is missing on this system.");
    }

    public static DateTimeOffset Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, Zone);

    public static DateTimeOffset Now(TimeProvider clock) => Local(clock.GetUtcNow());

    public static DateOnly Date(DateTimeOffset t) => DateOnly.FromDateTime(Local(t).DateTime);

    public static DateOnly Today(TimeProvider clock) => Date(clock.GetUtcNow());

    /// <summary>The instant at which a local day begins, in UTC. Days have 23 or 25 hours when the clock changes.</summary>
    public static DateTimeOffset StartOfDay(DateOnly day)
    {
        var start = day.ToDateTime(TimeOnly.MinValue);
        // Some zones change the clock at midnight: a missing midnight begins later, a doubled one counts from the first.
        while (Zone.IsInvalidTime(start)) start = start.AddMinutes(15);
        var offset = Zone.IsAmbiguousTime(start) ? Zone.GetAmbiguousTimeOffsets(start).Max() : Zone.GetUtcOffset(start);
        return new DateTimeOffset(start, offset).ToUniversalTime();
    }

    public static string Text(DateTimeOffset t) => Local(t).ToString("dd.MM.yyyy, HH:mm 'Uhr'", De);
}
