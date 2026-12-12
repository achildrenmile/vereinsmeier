using MigraDoc.DocumentObjectModel;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;
using static Vereinsmeier.Api.Documents.ReportLayout;

namespace Vereinsmeier.Api.Documents;

/// <summary>An approved version of the record of processing activities (Art. 30(1) GDPR).</summary>
public static class ProcessingRecordPdf
{
    public static byte[] Render(ClubOptions club, RecordVersion v, RecordSnapshot s) => ReportLayout.Render(Build(club, v, s));

    public static string PlainText(ClubOptions club, RecordVersion v, RecordSnapshot s) => ReportLayout.PlainText(Build(club, v, s));

    private static Document Build(ClubOptions club, RecordVersion v, RecordSnapshot s)
    {
        // The name of the time of the approval; logo and colour are those of today.
        var branding = new ClubOptions { Name = s.Controller, LogoPath = club.LogoPath, PrimaryColor = club.PrimaryColor };
        var (doc, section) = Create("Verzeichnis von Verarbeitungstätigkeiten", branding,
            $"Art. 30 Abs. 1 DSGVO · Version {v.Number} · freigegeben am {ViennaTime.Text(v.ApprovedOn)}");

        void Rows(params (string Label, string Value)[] rows)
        {
            var t = Table(section, ("Angabe", 4.2, false), ("Inhalt", 12.4, false));
            foreach (var (label, value) in rows)
            {
                var r = Row(t, false, label);
                foreach (var line in value.Split('\n')) r.Cells[1].AddParagraph(line);
            }
        }

        Rows(("Version", $"{v.Number}"), ("Freigegeben am", ViennaTime.Text(v.ApprovedOn)), ("Freigegeben von", v.ApprovedBy),
            ("Beschluss", v.ResolutionLabel ?? "–"),
            ("Verantwortlicher", s.Controller + "\n" + s.ControllerDetails),
            ("Kontaktperson", string.Join("\n", new[] { s.ContactName, s.ContactEmail, s.ContactPhone }.Where(x => !string.IsNullOrEmpty(x)))));

        var n = 0;
        foreach (var e in s.Entries)
        {
            Heading(section, $"{++n}. {e.Title}");
            Rows(("Zweck", e.Purpose), ("Rechtsgrundlage", e.LegalBasis), ("Betroffene Personen", e.PersonCategories), ("Datenkategorien", e.DataCategories),
                ("Empfänger", e.Recipients + string.Concat(e.Processors.Select(p => "\n" + Describe(p)))),
                ("Drittländer", e.ThirdCountries), ("Löschfristen", e.ErasurePeriods), ("Sicherheitsmaßnahmen", e.SecurityMeasures));
        }
        return doc;
    }

    private static string Describe(SnapshotProcessor p) =>
        $"{p.Name} ({(p.Kind == ProcessorKind.Processor ? "Auftragsverarbeiter" : "Empfänger")}): {p.Purpose}; Ort: {p.Place}"
        + (p.ThirdCountry == true ? $"; Drittland, Garantien: {p.Safeguards}" : "")
        + (p.AgreementDate is { } d ? $"; Vertrag vom {ViennaTime.Text(d)}" : "");
}
