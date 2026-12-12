using System.Globalization;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

/// <summary>
/// The application as PDF. It has no signature field on purpose: the confirmed address, the declaration
/// texts with version and the times are the record (UC-M-01).
/// </summary>
public static class ApplicationPdf
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");
    private static readonly TimeZoneInfo Vienna = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");

    public static byte[] Render(ClubOptions club, MembershipApplication app, IEnumerable<Declaration> declarations) =>
        DocumentBranding.Render(Build(club, app, declarations.ToList()));

    /// <param name="declarations">Passed separately: after the admission they belong to the member.</param>
    public static Document Build(ClubOptions club, MembershipApplication app, IReadOnlyList<Declaration> declarations)
    {
        var (doc, section) = DocumentBranding.NewDocument(club, "Antrag auf Mitgliedschaft");
        var title = section.AddParagraph("Antrag auf Mitgliedschaft");
        title.Format.Font.Size = 13;
        title.Format.Font.Bold = true;
        title.Format.SpaceAfter = Unit.FromCentimeter(0.4);

        var category = club.FeeCategories.FirstOrDefault(c => c.Key == app.FeeCategory);
        var data = Table(section);
        Row(data, "Name", app.FullName);
        Row(data, "Geburtsdatum", Date(app.BirthDate));
        Row(data, "Adresse", $"{app.Street}, {app.PostalCode} {app.City}");
        Row(data, "E-Mail", app.Email);
        Row(data, "Telefon", app.Phone);
        Row(data, "Rufzeichen", app.CallSign ?? "–");
        Row(data, "Beitragskategorie", category?.Label ?? app.FeeCategory);
        if (app.ProofStorageKey is not null) Row(data, "Nachweis", "liegt bei");
        Row(data, "Kurs", app.CourseName ?? "–");
        if (app.GuardianName is not null) Row(data, "Erziehungsberechtigt", $"{app.GuardianName}, {app.GuardianEmail}");

        if (app.Household.Count > 0)
        {
            Heading(section, "Weitere Personen im Haushalt");
            foreach (var p in app.Household)
            {
                var details = new[] { $"geboren am {Date(p.BirthDate)}", p.Email, p.Phone, p.CallSign }.Where(x => !string.IsNullOrEmpty(x));
                section.AddParagraph($"{p.FirstName} {p.LastName}: {string.Join(", ", details)}").Format.SpaceAfter = Unit.FromPoint(3);
            }
        }

        Heading(section, "Erklärungen");
        foreach (var d in declarations.OrderBy(d => d.Kind))
        {
            var text = section.AddParagraph(d.Text);
            text.Format.KeepWithNext = true;
            var note = section.AddParagraph($"Textversion {d.TextVersion}, abgegeben am {Time(d.GivenAt)}"
                + (d.RevokedAt is { } revoked ? $", widerrufen am {Time(revoked)}" : ""));
            note.Format.Font.Size = 8.5;
            note.Format.SpaceAfter = Unit.FromPoint(7);
        }
        if (declarations.All(d => d.Kind != DeclarationKind.Photo))
            section.AddParagraph("Eine Einwilligung zur Veröffentlichung von Fotos wurde nicht erteilt.");

        Heading(section, "Eingang und Bestätigung");
        var times = Table(section);
        Row(times, app.Paper ? "Vom Papierantrag erfasst" : "Online eingereicht", Time(app.SubmittedAt));
        if (!app.Paper) Row(times, "E-Mail-Adresse bestätigt", Time(app.ConfirmedAt));
        if (!app.Paper && app.GuardianEmail is not null) Row(times, "Erziehungsberechtigt bestätigt", Time(app.GuardianConfirmedAt));
        return doc;
    }

    private static Table Table(Section section)
    {
        var t = section.AddTable();
        t.AddColumn(Unit.FromCentimeter(5.5));
        t.AddColumn(Unit.FromCentimeter(11));
        return t;
    }

    private static void Row(Table t, string label, string value)
    {
        var r = t.AddRow();
        r.TopPadding = r.BottomPadding = Unit.FromPoint(1.5);
        r.Cells[0].AddParagraph(label).Format.Font.Bold = true;
        r.Cells[1].AddParagraph(value);
    }

    private static void Heading(Section section, string text)
    {
        var p = section.AddParagraph(text);
        p.Format.Font.Bold = true;
        p.Format.Font.Size = 11.5;
        p.Format.SpaceBefore = Unit.FromCentimeter(0.6);
        p.Format.SpaceAfter = Unit.FromPoint(4);
        p.Format.KeepWithNext = true;
    }

    private static string Date(DateOnly d) => d.ToString("dd.MM.yyyy", De);

    private static string Time(DateTimeOffset? t) =>
        t is null ? "noch offen" : TimeZoneInfo.ConvertTime(t.Value, Vienna).ToString("dd.MM.yyyy, HH:mm 'Uhr'", De);
}
