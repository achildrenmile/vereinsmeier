using System.Globalization;
using System.Text;
using Vereinsmeier.Api.Cash;

namespace Vereinsmeier.Api.Members;

/// <summary>Member list for the Präsidium (semicolon, UTF-8 with BOM for Excel), with the member type in words.</summary>
public static class MemberCsv
{
    public static byte[] Render(IEnumerable<Member> members)
    {
        var de = CultureInfo.GetCultureInfo("de-AT");
        string Date(DateOnly? d) => d?.ToString("dd.MM.yyyy", de) ?? "";
        var sb = new StringBuilder("Nummer;Vorname;Nachname;Mitgliedsart;Status;Beitragskategorie;E-Mail;Telefon;Rufzeichen;Straße;PLZ;Ort;Eintritt;Austritt\n");
        foreach (var m in members)
            sb.AppendJoin(';', m.Number?.ToString(CultureInfo.InvariantCulture), CashService.Csv(m.FirstName), CashService.Csv(m.LastName), MemberTypes.Label(m.Type),
                StatusLabel(m.Status), CashService.Csv(m.FeeCategory), CashService.Csv(m.Email), CashService.Csv(m.Phone), CashService.Csv(m.CallSign),
                CashService.Csv(m.Street), CashService.Csv(m.PostalCode), CashService.Csv(m.City), m.EntryDate is null && m.Status is (MemberStatus.Active or MemberStatus.Left) ? "unbekannt" : Date(m.EntryDate), Date(m.ExitDate)).Append('\n');
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    /// <summary>The search of the member list (Members.tsx). In memory, because Postgres does not fold umlauts in every collation. A null number contributes nothing.</summary>
    public static bool Matches(Member m, string? q) => string.IsNullOrEmpty(q)
        || $"{m.FirstName} {m.LastName} {m.Email} {m.CallSign} {m.Number?.ToString(CultureInfo.InvariantCulture)}".Contains(q, StringComparison.OrdinalIgnoreCase);

    private static string StatusLabel(MemberStatus s) => s switch
    {
        MemberStatus.Applied => "Antrag",
        MemberStatus.Active => "aktiv",
        MemberStatus.Left => "ausgetreten",
        _ => "abgelehnt",
    };
}
