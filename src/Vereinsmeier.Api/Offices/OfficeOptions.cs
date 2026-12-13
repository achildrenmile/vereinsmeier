using System.Globalization;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Offices;

/// <summary>
/// Functions and terms of the representative body (UC-G-01). Lengths and functions follow the statutes. The minimum of two
/// persons, the five years for the general assembly and the four weeks for reports are law and not configurable.
/// </summary>
public sealed class OfficeOptions
{
    public List<OfficeFunctionOption> Functions { get; set; } =
    [
        new() { Name = "Präsident", Role = Roles.Praesident },
        new() { Name = "Vizepräsident", Role = Roles.Vizepraesident },
        new() { Name = "Schriftführer" },
        new() { Name = "Kassier", Role = Roles.Kassier },
    ];
    public int TermYears { get; set; } = 5;
    /// <summary>The Präsidium is reminded this long before a term ends or a general assembly is due, in time for the agenda.</summary>
    public int ReminderDays { get; set; } = 120;
    /// <summary>Years between two general assemblies according to the statutes; at most <see cref="OfficeRules.MaxAssemblyYears"/>.</summary>
    public int AssemblyYears { get; set; } = OfficeRules.MaxAssemblyYears;
    /// <summary>A resignation takes effect only with a successor. False: it has an effective date of its own.</summary>
    public bool ResignationNeedsSuccessor { get; set; } = true;
    /// <summary>Place of birth, birth date and address entered for a report are deleted after this time even if the report is still open.</summary>
    public int ReportDetailMonths { get; set; } = 6;
    /// <summary>Number in the central register of associations (ZVR-Zahl), used in reports to the authority.</summary>
    public string? RegisterNumber { get; set; }
}

public sealed class OfficeFunctionOption
{
    public string Name { get; set; } = "";
    /// <summary>How many persons can hold the function at the same time.</summary>
    public int Seats { get; set; } = 1;
    /// <summary>Login role that goes with the function; null: none. Only suggested, a person changes it (ADR 0009).</summary>
    public string? Role { get; set; }
}

/// <summary>Several functions of one person are kept in <see cref="Members.Member.PraesidiumFunction"/> separated by a comma.</summary>
public static class OfficeFunctions
{
    private const char Separator = ',';

    public static readonly string[] AssignableRoles = [Roles.Praesident, Roles.Vizepraesident, Roles.Kassier];

    /// <summary>German name of a role, for texts.</summary>
    public static string RoleName(string role) =>
        role switch { Roles.Praesident => "Präsident", Roles.Vizepraesident => "Vizepräsident", Roles.Kassier => "Kassier", _ => role };

    public static bool Same(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    public static string? Join(IEnumerable<string> functions) => string.Join(", ", functions) is { Length: > 0 } s ? s : null;

    public static string[] Split(string? held) => (held ?? "").Split(Separator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public static bool Has(string? held, string function) => held is not null && held.Split(Separator).Any(f => Same(f, function));

    public static List<string> Validate(OfficeOptions o)
    {
        var errors = new List<string>();
        var functions = o.Functions ?? [];
        if (functions.Count is 0 or > 20) errors.Add("Für das Präsidium sind 1 bis 20 Funktionen nötig.");
        if (functions.Any(f => string.IsNullOrWhiteSpace(f.Name) || f.Name.Trim().Length > 100 || f.Name.Contains(Separator)))
            errors.Add("Jede Funktion im Präsidium braucht eine Bezeichnung ohne Beistrich (höchstens 100 Zeichen).");
        if (functions.Any(f => f.Name is not null && f.Name.Trim().Any(Invisible))) errors.Add("Die Bezeichnung einer Funktion im Präsidium enthält unsichtbare Zeichen. Bitte neu eintippen.");
        if (functions.GroupBy(f => f.Name?.Trim().ToLowerInvariant()).Any(g => g.Count() > 1)) errors.Add("Die Funktionen im Präsidium müssen eindeutig sein.");
        if (functions.Any(f => f.Seats is < 1 or > 20)) errors.Add("Eine Funktion können 1 bis 20 Personen gleichzeitig haben.");
        if (functions.Any(f => !string.IsNullOrEmpty(f.Role) && !AssignableRoles.Contains(f.Role))) errors.Add("Unbekannte Rolle bei einer Funktion im Präsidium.");
        if (o.TermYears is < 1 or > 20) errors.Add("Die Funktionsperiode des Präsidiums muss zwischen 1 und 20 Jahren liegen.");
        if (o.ReminderDays is < 1 or > 365) errors.Add("Die Erinnerung vor dem Ende einer Funktionsperiode im Präsidium muss zwischen 1 und 365 Tagen liegen.");
        if (o.ReportDetailMonths is < 1 or > 24) errors.Add("Angaben zu offenen Meldungen müssen nach 1 bis 24 Monaten gelöscht werden.");
        if (o.AssemblyYears is < 1 or > OfficeRules.MaxAssemblyYears)
            errors.Add($"Der Abstand der Generalversammlungen muss zwischen 1 und {OfficeRules.MaxAssemblyYears} Jahren liegen (§ 5 Abs. 2 VerG).");
        if (!string.IsNullOrWhiteSpace(o.RegisterNumber) && (o.RegisterNumber.Trim().Length > 12 || !o.RegisterNumber.Trim().All(char.IsAsciiDigit)))
            errors.Add("Die ZVR-Zahl besteht nur aus Ziffern (höchstens 12).");
        return errors;
    }

    /// <summary>Control and formatting characters and line breaks: they break mails and documents, or make two names look the same.</summary>
    private static bool Invisible(char c) => char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    public static OfficeOptions Clean(OfficeOptions o) => new()
    {
        Functions = o.Functions.Select(f => new OfficeFunctionOption { Name = f.Name.Trim(), Seats = f.Seats, Role = string.IsNullOrEmpty(f.Role) ? null : f.Role }).ToList(),
        TermYears = o.TermYears, ReminderDays = o.ReminderDays, AssemblyYears = o.AssemblyYears, ResignationNeedsSuccessor = o.ResignationNeedsSuccessor, ReportDetailMonths = o.ReportDetailMonths,
        RegisterNumber = string.IsNullOrWhiteSpace(o.RegisterNumber) ? null : o.RegisterNumber.Trim(),
    };
}
