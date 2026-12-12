using MigraDoc.DocumentObjectModel;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;
using static Vereinsmeier.Api.Documents.ReportLayout;

namespace Vereinsmeier.Api.Documents;

/// <summary>A completed yearly review of data protection (UC-P-06): checklist with the facts of that day, test of the restore, assessment with reasons.</summary>
public static class PrivacyReviewPdf
{
    public static byte[] Render(ClubOptions club, ReviewDto r) => ReportLayout.Render(Build(club, r));

    public static string PlainText(ClubOptions club, ReviewDto r) => ReportLayout.PlainText(Build(club, r));

    private static Document Build(ClubOptions club, ReviewDto r)
    {
        var (doc, section) = Create("Jahresprüfung Datenschutz", club,
            $"Prüfung Nr. {r.Number} · abgeschlossen am {(r.CompletedOn is { } on ? ClubTime.Text(on) : "–")} von {r.CompletedBy ?? "–"} · gültig bis {(r.ValidUntil is { } v ? ClubTime.Text(v) : "–")}");

        Heading(section, "Checkliste");
        var t = Table(section, ("Punkt", 5.2, false), ("Stand der App am Tag der Prüfung", 6.4, false), ("Abgehakt", 5, false));
        foreach (var i in r.Items)
        {
            var row = Row(t, false, i.Title);
            foreach (var f in i.Facts) row.Cells[1].AddParagraph((f.Attention ? "Achtung: " : "") + f.Text);
            row.Cells[2].AddParagraph(i.Done ? $"{(i.DoneAt is { } at ? ClubTime.Text(at) : "")}, {i.DoneBy}" : "nein");
            if (!string.IsNullOrWhiteSpace(i.Note)) row.Cells[2].AddParagraph("Notiz: " + i.Note);
        }

        Heading(section, "Test der Datenwiederherstellung");
        Text(section, r.BackupTestedOn is { } d ? $"Getestet am {ClubTime.Text(d)}." : "Kein Datum eingetragen.");
        if (!string.IsNullOrWhiteSpace(r.BackupNote)) Text(section, r.BackupNote);

        Heading(section, "Einschätzung");
        var a = Table(section, ("Frage", 5.2, false), ("Entscheidung", 3.2, false), ("Begründung", 8.2, false));
        foreach (var x in r.Assessments)
            Row(a, false, x.Subject is null ? x.Label : $"{x.Label}: {x.Subject}", x.Decision switch { "Needed" => "nötig", "NotNeeded" => "nicht nötig", _ => "offen" }, x.Reason);

        if (!string.IsNullOrWhiteSpace(r.Summary))
        {
            Heading(section, "Zusammenfassung");
            Text(section, r.Summary);
        }
        var note = section.AddParagraph("Die App schlägt vor und erinnert. Die Entscheidung trifft eine Person; sie ersetzt keine Rechtsberatung.");
        note.Format.Font.Size = 8;
        note.Format.SpaceBefore = Unit.FromCentimeter(0.6);
        return doc;
    }
}
