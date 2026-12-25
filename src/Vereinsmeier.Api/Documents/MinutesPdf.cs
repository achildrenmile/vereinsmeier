using System.Globalization;
using MigraDoc.DocumentObjectModel;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Documents;

/// <summary>Minutes of a Präsidium meeting or general assembly (UC-B-01, UC-B-04): attendance, agenda, motions, resolutions, minutes text.</summary>
public static class MinutesPdf
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    public static byte[] Render(ClubOptions club, Meeting m, IReadOnlyList<MinutesPerson> present, IReadOnlyList<Motion> motions,
        IReadOnlyList<Resolution> resolutions, DateOnly printedOn, IReadOnlyList<string>? agenda = null) => ResolutionPdf.Save(Build(club, m, present, motions, resolutions, printedOn, agenda));

    public static string PlainText(ClubOptions club, Meeting m, IReadOnlyList<MinutesPerson> present, IReadOnlyList<Motion> motions,
        IReadOnlyList<Resolution> resolutions, DateOnly printedOn, IReadOnlyList<string>? agenda = null) => ReportLayout.PlainText(Build(club, m, present, motions, resolutions, printedOn, agenda));

    private static Document Build(ClubOptions club, Meeting m, IReadOnlyList<MinutesPerson> present, IReadOnlyList<Motion> motions,
        IReadOnlyList<Resolution> resolutions, DateOnly printedOn, IReadOnlyList<string>? agenda)
    {
        var voting = club.VotingTypes(m);
        var ga = m.Body == ResolutionBody.GeneralAssembly;
        var kind = ga ? "Generalversammlung" : "Präsidiumssitzung";
        var (doc, section) = ResolutionPdf.NewDocument(club, $"Protokoll {kind}");
        var starts = ClubTime.Local(m.StartsAt);
        ResolutionPdf.Heading(section, $"Protokoll der {kind} am {starts.ToString("dd.MM.yyyy", De)}");

        var facts = section.AddParagraph();
        facts.AddText($"Beginn: {starts.ToString("dddd, dd.MM.yyyy, HH:mm", De)} Uhr");
        if (!string.IsNullOrWhiteSpace(m.Location)) { facts.AddLineBreak(); facts.AddText($"Ort: {m.Location}"); }
        if (!string.IsNullOrWhiteSpace(m.OnlineLink)) { facts.AddLineBreak(); facts.AddText("Online-Teilnahme möglich"); }
        if (m.InvitationSentAt is { } inv)
        {
            facts.AddLineBreak();
            facts.AddText($"Einladung versandt am {ClubTime.Local(inv).ToString("dd.MM.yyyy", De)} an {m.InvitedCount} Personen"
                + (m.NotInvitedCount is > 0 and var missing ? $"; ohne vermerkte Einladung: {missing}" : ""));
        }
        facts.Format.SpaceAfter = Unit.FromPoint(8);

        Sub(section, $"Anwesenheitsliste ({present.Count})");
        var t = section.AddTable();
        t.Borders.Bottom.Width = 0.5;
        t.AddColumn(Unit.FromCentimeter(1.6));
        t.AddColumn(Unit.FromCentimeter(7));
        t.AddColumn(Unit.FromCentimeter(4.5));
        if (ga) t.AddColumn(Unit.FromCentimeter(3.5));
        foreach (var p in present.OrderBy(p => p.Number))
        {
            var row = t.AddRow();
            row.Cells[0].AddParagraph(p.Number?.ToString(De) ?? "");
            row.Cells[1].AddParagraph(p.Name);
            row.Cells[2].AddParagraph(p.Function ?? MemberTypes.Label(p.Type));
            if (ga) row.Cells[3].AddParagraph(voting.Contains(p.Type) ? "stimmberechtigt" : "nicht stimmberechtigt");
        }
        if (ga)
            section.AddParagraph($"Stimmberechtigt ({MemberTypes.PluralLabels(voting)}) anwesend: {present.Count(p => voting.Contains(p.Type))}").Format.SpaceBefore = Unit.FromPoint(4);

        Sub(section, "Tagesordnung");
        var items = agenda ?? m.Agenda;
        for (var i = 0; i < items.Count; i++) section.AddParagraph($"{i + 1}. {items[i]}");

        if (motions.Count > 0)
        {
            Sub(section, "Eingelangte Anträge");
            foreach (var mo in motions)
            {
                section.AddParagraph($"{mo.Title} (eingelangt {ClubTime.Local(mo.SubmittedAt).ToString("dd.MM.yyyy", De)})").Format.Font.Bold = true;
                if (!string.IsNullOrWhiteSpace(mo.Text)) section.AddParagraph(mo.Text);
            }
        }

        Sub(section, "Beschlüsse");
        if (resolutions.Count == 0) section.AddParagraph("Keine Beschlüsse.");
        foreach (var r in resolutions)
        {
            var p = section.AddParagraph($"{r.Label}: {r.Title} – {ResolutionPdf.OutcomeText(r.Outcome)} (Ja {r.Yes}, Nein {r.No}, Enthaltung {r.Abstain}"
                + (r.CastingVoteUsed ? ", Dirimierung" : "") + (r.ConflictedMemberIds.Count > 0 ? $", {r.ConflictedMemberIds.Count} befangen" : "") + (Majorities.Text(r) is { } text ? $"; {text}" : "") + ")");
            p.Format.SpaceAfter = Unit.FromPoint(3);
            if (r.EnteredLaterOn is { } entered) section.AddParagraph($"Eingetragen am {entered.ToString("dd.MM.yyyy", De)}").Format.LeftIndent = Unit.FromCentimeter(0.6);
            if (r.QuorumNote is not null) section.AddParagraph($"Hinweis zur Beschlussfähigkeit: {r.QuorumNote}").Format.LeftIndent = Unit.FromCentimeter(0.6);
            if (!string.IsNullOrWhiteSpace(r.Text)) section.AddParagraph(r.Text).Format.LeftIndent = Unit.FromCentimeter(0.6);
        }

        Sub(section, "Protokoll");
        if (string.IsNullOrWhiteSpace(m.Minutes)) section.AddParagraph("(noch kein Protokolltext)").Format.Font.Italic = true;
        else foreach (var line in m.Minutes.Replace("\r", "").Split('\n')) section.AddParagraph(line);

        // Tab stop: repeated spaces are printed as one, which moved both names under the first line.
        var sign = section.AddParagraph("\n\n______________________________\t______________________________\nVorsitz\tProtokoll");
        sign.Format.AddTabStop(Unit.FromCentimeter(8.5));
        sign.Format.SpaceBefore = Unit.FromCentimeter(1);
        sign.Format.Font.Size = 9;
        var foot = section.AddParagraph(m.ClosedAt is { } closed
            ? $"Sitzung abgeschlossen am {ClubTime.Local(closed).ToString("dd.MM.yyyy", De)}. Ausdruck vom {printedOn.ToString("dd.MM.yyyy", De)}."
            : $"Entwurf – Sitzung noch nicht abgeschlossen. Ausdruck vom {printedOn.ToString("dd.MM.yyyy", De)}.");
        foot.Format.SpaceBefore = Unit.FromCentimeter(0.6);
        foot.Format.Font.Size = 8;
        return doc;
    }

    private static void Sub(Section s, string text)
    {
        var p = s.AddParagraph(text);
        p.Format.Font.Bold = true;
        p.Format.Font.Size = 11;
        p.Format.SpaceBefore = Unit.FromPoint(12);
        p.Format.SpaceAfter = Unit.FromPoint(4);
    }
}
