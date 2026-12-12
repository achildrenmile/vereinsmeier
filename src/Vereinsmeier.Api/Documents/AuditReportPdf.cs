using Vereinsmeier.Api.Platform;
using MigraDoc.DocumentObjectModel;
using Vereinsmeier.Api.Cash;
using static Vereinsmeier.Api.Documents.ReportLayout;

namespace Vereinsmeier.Api.Documents;

/// <summary>Prüfbericht of the auditors for the general assembly: result, findings and the recommendation on discharge.</summary>
public static class AuditReportPdf
{
    /// <param name="note">See <see cref="AuditService.ReportNoteAsync"/>.</param>
    public static byte[] Render(ClubOptions club, AuditReport report, YearStatement s, IReadOnlyList<FindingDto> findings, string? note = null) =>
        ReportLayout.Render(Build(club, report, s, findings, note));

    public static string PlainText(ClubOptions club, AuditReport report, YearStatement s, IReadOnlyList<FindingDto> findings, string? note = null) =>
        ReportLayout.PlainText(Build(club, report, s, findings, note));

    public static string RecommendationText(DischargeRecommendation r) => r == DischargeRecommendation.Recommended
        ? "Die Rechnungsprüfer empfehlen der Generalversammlung die Entlastung des Kassiers und des Präsidiums."
        : "Die Rechnungsprüfer empfehlen der Generalversammlung, die Entlastung nicht zu erteilen.";

    private static Document Build(ClubOptions club, AuditReport report, YearStatement s, IReadOnlyList<FindingDto> findings, string? note = null)
    {
        var (doc, section) = Create($"Prüfbericht {report.Year}", club,
            $"Prüfung der Finanzgebarung {report.Year} · Prüfdatum {report.Date.ToString("dd.MM.yyyy", De)}");

        var facts = Table(section, ("Angabe", 4.5, false), ("", 11.8, false));
        Row(facts, false, "Rechnungsprüfer", report.Auditors);
        Row(facts, false, "Geprüfter Zeitraum", $"01.01.{report.Year} – 31.12.{report.Year}");
        Row(facts, false, "Einnahmen", Eur(s.Income));
        Row(facts, false, "Ausgaben", Eur(s.Expense));
        Row(facts, false, s.Result >= 0 ? "Überschuss" : "Fehlbetrag", Eur(Math.Abs(s.Result)));
        Row(facts, false, "Endbestand aller Konten", Eur(s.Closing));

        if (note is not null)
        {
            var warning = Text(section, $"Achtung: {note}", true);
            warning.Format.SpaceBefore = Unit.FromPoint(8);
            warning.Format.Borders.Width = 1;
            warning.Format.Borders.Distance = Unit.FromPoint(4);
        }

        Heading(section, "Prüfergebnis");
        foreach (var line in report.Result.Split('\n')) Text(section, line.TrimEnd());

        Heading(section, "Prüfbefunde");
        if (findings.Count == 0) Text(section, "Keine Befunde.");
        var n = 0;
        foreach (var f in findings)
        {
            n++;
            var head = Text(section, $"{n}. {(f.Status == FindingStatus.Resolved ? "erledigt" : "offen")}", true);
            head.Format.KeepWithNext = true;
            if (f.Entry is { } e)
                Text(section, $"Buchung {e.Date.ToString("dd.MM.yyyy", De)} · {Eur(e.Amount)} · {e.Category} · {e.Counterparty} {e.Text}".TrimEnd())
                    .Format.Font.Size = 8.5;
            Text(section, f.Text);
            if (f.Response is not null)
                Text(section, $"Stellungnahme ({f.RespondedBy}): {f.Response}").Format.LeftIndent = Unit.FromCentimeter(0.6);
        }

        Heading(section, "Empfehlung");
        Text(section, RecommendationText(report.Recommendation), true);
        if (report.Remarks is not null) Text(section, report.Remarks);

        section.AddParagraph().Format.SpaceBefore = Unit.FromCentimeter(1.8);
        var sign = section.AddTable();
        sign.AddColumn(Unit.FromCentimeter(7));
        sign.AddColumn(Unit.FromCentimeter(2));
        sign.AddColumn(Unit.FromCentimeter(7));
        var row = sign.AddRow();
        foreach (var i in new[] { 0, 2 })
        {
            row.Cells[i].Borders.Top.Width = 0.75;
            row.Cells[i].AddParagraph("Datum, Unterschrift Rechnungsprüfer/in").Format.Font.Size = 8.5;
        }
        return doc;
    }
}
