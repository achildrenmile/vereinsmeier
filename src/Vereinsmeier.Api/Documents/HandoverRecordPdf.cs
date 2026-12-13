using MigraDoc.DocumentObjectModel;
using Vereinsmeier.Api.Handover;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Documents;

/// <summary>Record of a handover (UC-G-03) for both sides: the club and the departing person.</summary>
public static class HandoverRecordPdf
{
    public static byte[] Render(ClubOptions club, ChecklistDto c, DateOnly printedOn) => ResolutionPdf.Save(Build(club, c, printedOn));

    public static string PlainText(ClubOptions club, ChecklistDto c, DateOnly printedOn) => ReportLayout.PlainText(Build(club, c, printedOn));

    public static string Reason(string reason) => reason switch
    {
        nameof(HandoverReason.FunctionEnded) => "Funktion beendet",
        nameof(HandoverReason.ResignationDeclared) => "Rücktritt erklärt",
        nameof(HandoverReason.MemberLeft) => "Austritt aus dem Verein",
        _ => "Übergabe auf Wunsch",
    };

    private static string State(ItemDto i) => i.State switch
    {
        "Done" => $"übergeben am {ClubTime.Text(i.DoneOn!.Value)}",
        "Noted" => "nicht übergeben",
        _ => "offen",
    };

    private static Document Build(ClubOptions club, ChecklistDto c, DateOnly printedOn)
    {
        var (doc, section) = ResolutionPdf.NewDocument(club, "Übergabeprotokoll");
        ResolutionPdf.Heading(section, "Übergabeprotokoll");
        var facts = section.AddParagraph();
        facts.AddText($"Person: {c.Name}");
        facts.AddLineBreak();
        facts.AddText($"Anlass: {Reason(c.Reason)}" + (c.Function is null ? "" : $" ({c.Function})"));
        if (c.EndsOn is { } end) { facts.AddLineBreak(); facts.AddText($"Ende: {ClubTime.Text(end)}"); }
        facts.AddLineBreak();
        facts.AddText($"Begonnen am {ClubTime.Text(c.StartedOn)}");
        facts.Format.SpaceAfter = Unit.FromPoint(8);

        var t = ReportLayout.Table(section, ("Punkt", 6.2, false), ("Nachfolge", 3.2, false), ("Stand", 3.4, false), ("Vermerk", 4.2, false));
        foreach (var i in c.Items)
            ReportLayout.Row(t, false, i.Title, i.Successor?.Name ?? "", State(i), i.Note ?? "");
        if (c.Items.Count == 0) section.AddParagraph("Keine Punkte.");

        var sum = section.AddParagraph($"Übergeben: {c.Done}, nicht übergeben mit Vermerk: {c.Noted}, offen: {c.Open}.");
        sum.Format.SpaceBefore = Unit.FromPoint(8);
        var note = section.AddParagraph("Passwörter, PINs und Wiederherstellungscodes stehen nicht in diesem Protokoll und nicht in der App. Der Verein ändert Zugänge bei der Bank, bei Anbietern und im Anmeldedienst selbst; die App entzieht nichts.");
        note.Format.Font.Size = 8.5;
        note.Format.SpaceBefore = Unit.FromPoint(6);

        var sign = section.AddParagraph("\n\n______________________________\t______________________________\nPerson\tPräsidium");
        sign.Format.AddTabStop(Unit.FromCentimeter(8.5));
        sign.Format.SpaceBefore = Unit.FromCentimeter(1);
        sign.Format.Font.Size = 9;
        var foot = section.AddParagraph(c.Status == nameof(HandoverStatus.Closed)
            ? $"Abgeschlossen am {ClubTime.Text(c.ClosedOn!.Value)}" + (c.ClosedByName is null ? "" : $" von {c.ClosedByName}") + $". Ausdruck vom {ClubTime.Text(printedOn)}."
            : $"Entwurf – Übergabe noch nicht abgeschlossen. Ausdruck vom {ClubTime.Text(printedOn)}.");
        foot.Format.SpaceBefore = Unit.FromCentimeter(0.6);
        foot.Format.Font.Size = 8;
        return doc;
    }
}
