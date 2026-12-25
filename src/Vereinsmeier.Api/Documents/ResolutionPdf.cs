using System.Globalization;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Documents;

/// <summary>Names for the ids a resolution refers to (members, cash entries, votes of a circular resolution).</summary>
public sealed record ResolutionContext(
    IReadOnlyDictionary<Guid, string> MemberNames,
    IReadOnlyDictionary<Guid, string> CashEntryLabels,
    IReadOnlyList<(string Member, VoteChoice Choice, DateTimeOffset At)>? CircularVotes = null,
    string? Origin = null);

/// <summary>Resolution register (all or filtered) and single resolutions as PDF (UC-B-03).</summary>
public static class ResolutionPdf
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    static ResolutionPdf()
    {
        if (GlobalFontSettings.FontResolver is not EmbeddedFonts)
            GlobalFontSettings.FontResolver = new EmbeddedFonts();
    }

    public static string BodyText(ResolutionBody b) => b == ResolutionBody.Praesidium ? "Präsidium" : "Generalversammlung";
    public static string OutcomeText(ResolutionOutcome o) => o == ResolutionOutcome.Adopted ? "angenommen" : "abgelehnt";
    public static string ChoiceText(VoteChoice c) => c switch { VoteChoice.Yes => "Ja", VoteChoice.No => "Nein", _ => "Enthaltung" };

    /// <summary>Register as a table; <paramref name="filter"/> describes the applied search (null = complete register).</summary>
    public static byte[] RenderRegister(ClubOptions club, IReadOnlyList<Resolution> resolutions, string? filter, DateOnly printedOn)
    {
        var (doc, section) = NewDocument(club, "Beschlussregister");
        section.PageSetup.Orientation = Orientation.Landscape;
        Heading(section, "Beschlussregister");
        var info = section.AddParagraph($"{(filter is null ? "Vollständiges Register" : "Auswahl: " + filter)} · {resolutions.Count} Beschlüsse · Stand {printedOn.ToString("dd.MM.yyyy", De)}");
        info.Format.Font.Size = 9;
        info.Format.SpaceAfter = Unit.FromPoint(10);

        var table = section.AddTable();
        table.Borders.Bottom.Width = 0.5;
        foreach (var cm in new[] { 2.8, 2.2, 3.2, 10.5, 3.0, 2.8 }) table.AddColumn(Unit.FromCentimeter(cm));
        var head = table.AddRow();
        head.HeadingFormat = true;
        head.Format.Font.Bold = true;
        head.Shading.Color = Colors.LightGray;
        string[] titles = ["Nr.", "Datum", "Organ", "Gegenstand", "Ja/Nein/Enth.", "Ergebnis"];
        for (var i = 0; i < titles.Length; i++) head.Cells[i].AddParagraph(titles[i]);
        foreach (var r in resolutions)
        {
            var row = table.AddRow();
            row.TopPadding = Unit.FromPoint(2);
            row.BottomPadding = Unit.FromPoint(2);
            row.Cells[0].AddParagraph(r.Label);
            row.Cells[1].AddParagraph(r.Date.ToString("dd.MM.yyyy", De));
            if (r.EnteredLaterOn is { } entered) row.Cells[1].AddParagraph($"eingetragen {entered.ToString("dd.MM.yyyy", De)}").Format.Font.Size = 7.5;
            row.Cells[2].AddParagraph(BodyText(r.Body) + (r.CircularId is not null ? " (Umlauf)" : r.WithoutMeetingReason is not null ? $" ({DirectResolutionService.Mark})" : "") + (r.Historic ? " (übernommen)" : ""));
            var subject = row.Cells[3].AddParagraph(r.Title);
            subject.Format.Font.Bold = true;
            if (Majorities.Text(r) is { } kind) row.Cells[3].AddParagraph(kind).Format.Font.Size = 8.5;
            if (r.QuorumNote is not null) row.Cells[3].AddParagraph($"Hinweis zur Beschlussfähigkeit: {r.QuorumNote}").Format.Font.Size = 8.5;
            if (!string.IsNullOrWhiteSpace(r.Text))
            {
                var text = row.Cells[3].AddParagraph(Shorten(r.Text, 400));
                text.Format.Font.Size = 8.5;
            }
            row.Cells[4].AddParagraph($"{r.Yes}/{r.No}/{r.Abstain}" + (r.CastingVoteUsed ? " (D)" : ""));
            row.Cells[5].AddParagraph(OutcomeText(r.Outcome));
        }
        if (resolutions.Any(r => r.CastingVoteUsed))
            section.AddParagraph("(D) = bei Stimmengleichheit durch die Stimme des Präsidenten entschieden (Dirimierung).").Format.Font.Size = 8;
        return Save(doc);
    }

    /// <summary>One resolution with full text, votes, conflicts and links (Beschlussausfertigung).</summary>
    public static byte[] RenderSingle(ClubOptions club, Resolution r, ResolutionContext ctx, DateOnly printedOn)
    {
        var (doc, section) = NewDocument(club, $"Beschluss {r.Label}");
        Heading(section, $"Beschluss {r.Label}");

        var table = section.AddTable();
        table.AddColumn(Unit.FromCentimeter(4.5));
        table.AddColumn(Unit.FromCentimeter(12));
        void Row(string k, string v, bool bold = false)
        {
            var row = table.AddRow();
            row.Cells[0].AddParagraph(k);
            row.Cells[1].AddParagraph(v).Format.Font.Bold = bold;
            row.BottomPadding = Unit.FromPoint(3);
        }
        Row("Gegenstand", r.Title, true);
        Row("Organ", BodyText(r.Body));
        Row("Datum der Beschlussfassung", r.Date.ToString("dd.MM.yyyy", De));
        if (r.EnteredLaterOn is not null) Row("Eingetragen", ClubTime.Text(r.EnteredAt!.Value));
        if (r.Historic)
            Row("Übernommen", $"Aus dem Papierarchiv, eingetragen am {ClubTime.Text(r.EnteredAt!.Value)}{(r.OriginalNumber is null ? "" : $", Nummer auf dem Papier: {r.OriginalNumber}")}");
        if (ctx.Origin is not null) Row("Zustandekommen", ctx.Origin);
        if (Majorities.Text(r) is { } kind) Row("Art des Beschlusses", kind);
        if (r.QuorumNote is not null) Row("Hinweis zur Beschlussfähigkeit", r.QuorumNote);
        Row("Stimmen", $"Ja {r.Yes}, Nein {r.No}, Enthaltung {r.Abstain}");
        Row("Ergebnis", OutcomeText(r.Outcome) + (r.CastingVoteUsed ? " (Dirimierung durch den Präsidenten)" : ""), true);
        if (r.RequiresAllPraesidium) Row("Erfordernis", "Zustimmung aller Präsidiumsmitglieder ohne Befangenheit (§ 15.3 Statuten)");
        if (r.ConflictedMemberIds.Count > 0)
            Row("Befangen (nicht stimmberechtigt)", string.Join(", ", r.ConflictedMemberIds.Select(id => Name(ctx.MemberNames, id))));
        if (r.MemberIds.Count > 0) Row("Betrifft Mitglieder", string.Join(", ", r.MemberIds.Select(id => Name(ctx.MemberNames, id))));
        if (r.CashEntryIds.Count > 0)
            Row("Betrifft Buchungen", string.Join("\n", r.CashEntryIds.Select(id => ctx.CashEntryLabels.TryGetValue(id, out var l) ? l : id.ToString())));

        if (!string.IsNullOrWhiteSpace(r.Text))
        {
            var h = section.AddParagraph("Wortlaut");
            h.Format.Font.Bold = true;
            h.Format.SpaceBefore = Unit.FromCentimeter(0.6);
            h.Format.SpaceAfter = Unit.FromPoint(4);
            foreach (var line in r.Text.Replace("\r", "").Split('\n')) section.AddParagraph(line);
        }

        if (ctx.CircularVotes is { Count: > 0 } votes)
        {
            var h = section.AddParagraph("Stimmabgaben (Umlaufbeschluss)");
            h.Format.Font.Bold = true;
            h.Format.SpaceBefore = Unit.FromCentimeter(0.6);
            h.Format.SpaceAfter = Unit.FromPoint(4);
            var vt = section.AddTable();
            vt.AddColumn(Unit.FromCentimeter(7));
            vt.AddColumn(Unit.FromCentimeter(3));
            vt.AddColumn(Unit.FromCentimeter(5));
            foreach (var (member, choice, at) in votes)
            {
                var row = vt.AddRow();
                row.Cells[0].AddParagraph(member);
                row.Cells[1].AddParagraph(ChoiceText(choice));
                row.Cells[2].AddParagraph(ClubTime.Local(at).ToString("dd.MM.yyyy HH:mm", De) + " Uhr");
            }
        }

        var foot = section.AddParagraph($"Auszug aus dem Beschlussregister von {club.Name}, erstellt am {printedOn.ToString("dd.MM.yyyy", De)}.");
        foot.Format.SpaceBefore = Unit.FromCentimeter(1);
        foot.Format.Font.Size = 8.5;
        return Save(doc);
    }

    internal static (Document Doc, Section Section) NewDocument(ClubOptions club, string title)
    {
        var doc = new Document();
        doc.Info.Title = title;
        doc.Info.Author = club.Name;
        var style = doc.Styles[StyleNames.Normal]!;
        style.Font.Name = EmbeddedFonts.Family;
        style.Font.Size = 10;
        var section = doc.AddSection();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.LeftMargin = Unit.FromCentimeter(2);
        section.PageSetup.RightMargin = Unit.FromCentimeter(2);
        section.PageSetup.TopMargin = Unit.FromCentimeter(2);
        DocumentBranding.AddHeader(section, club);
        var page = section.Footers.Primary.AddParagraph();
        page.Format.Alignment = ParagraphAlignment.Right;
        page.Format.Font.Size = 8;
        page.AddText("Seite ");
        page.AddPageField();
        page.AddText(" von ");
        page.AddNumPagesField();
        return (doc, section);
    }

    internal static void Heading(Section section, string text)
    {
        var p = section.AddParagraph(text);
        p.Format.Font.Size = 13;
        p.Format.Font.Bold = true;
        p.Format.SpaceAfter = Unit.FromPoint(8);
    }

    internal static byte[] Save(Document doc)
    {
        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var ms = new MemoryStream();
        renderer.PdfDocument.Save(ms, false);
        return ms.ToArray();
    }

    private static string Name(IReadOnlyDictionary<Guid, string> names, Guid id) => names.TryGetValue(id, out var n) ? n : "(unbekannt)";

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd() + " …";
}
