using System.Globalization;
using MigraDoc.DocumentObjectModel;
using MigraDoc.Rendering;
using PdfSharp.Fonts;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Documents;

/// <summary>
/// Letter that informs a member about the end of the membership by termination (arrears or expulsion).
/// It only documents a resolution that already decided; the tool never terminates on its own.
/// </summary>
public static class TerminationLetterPdf
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    static TerminationLetterPdf()
    {
        if (GlobalFontSettings.FontResolver is not EmbeddedFonts)
            GlobalFontSettings.FontResolver = new EmbeddedFonts();
    }

    public static byte[] Render(ClubOptions club, Member member, Resolution resolution, IReadOnlyList<FeeClaim> openClaims, DateOnly date, string? reason = null)
    {
        if (member.ExitReason is not (ExitReason.Arrears or ExitReason.Expelled) || member.ExitDate is null)
            throw new InvalidOperationException("Termination letters exist only for terminations with an exit date.");
        var arrears = member.ExitReason == ExitReason.Arrears;

        var clause = (arrears ? club.ArrearsTerminationClause : club.ExpulsionClause) is { } text && !string.IsNullOrWhiteSpace(text) ? $"{text.Trim()} der Statuten" : "den Statuten";
        var subject = arrears ? "Beendigung der Mitgliedschaft wegen Beitragsrückstand" : "Ausschluss aus dem Verein";

        var doc = new Document();
        doc.Info.Title = subject;
        doc.Info.Author = club.Name;
        var style = doc.Styles[StyleNames.Normal]!;
        style.Font.Name = EmbeddedFonts.Family;
        style.Font.Size = 10.5;

        var section = doc.AddSection();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.LeftMargin = Unit.FromCentimeter(2.5);
        section.PageSetup.RightMargin = Unit.FromCentimeter(2);
        section.PageSetup.TopMargin = Unit.FromCentimeter(2);

        DocumentBranding.AddHeader(section, club);

        var address = section.AddParagraph();
        address.AddText(member.FullName);
        if (!string.IsNullOrWhiteSpace(member.Street)) { address.AddLineBreak(); address.AddText(member.Street); }
        if (!string.IsNullOrWhiteSpace(member.City)) { address.AddLineBreak(); address.AddText($"{member.PostalCode} {member.City}".Trim()); }
        address.Format.SpaceAfter = Unit.FromCentimeter(1);

        var dateLine = section.AddParagraph(date.ToString("d. MMMM yyyy", De));
        dateLine.Format.Alignment = ParagraphAlignment.Right;
        dateLine.Format.SpaceAfter = Unit.FromCentimeter(0.8);

        var title = section.AddParagraph(subject);
        title.Format.Font.Size = 13;
        title.Format.Font.Bold = true;
        title.Format.SpaceAfter = Unit.FromCentimeter(0.5);

        var exit = member.ExitDate.Value.ToString("dd.MM.yyyy", De);
        var decided = $"Das Präsidium hat am {resolution.Date.ToString("dd.MM.yyyy", De)} mit Beschluss {resolution.Label}";
        section.AddParagraph($"Liebe/r {member.FirstName},").Format.SpaceAfter = Unit.FromPoint(8);
        section.AddParagraph(arrears
            ? $"{decided} gemäß {clause} beschlossen, deine Mitgliedschaft wegen Beitragsrückstands mit {exit} zu beenden. "
              + "Trotz Vorschreibung und Erinnerungen ist der Mitgliedsbeitrag bis heute offen."
            : $"{decided} gemäß {clause} beschlossen, dich mit {exit} aus dem Verein auszuschließen.")
            .Format.SpaceAfter = Unit.FromPoint(12);

        var table = section.AddTable();
        table.AddColumn(Unit.FromCentimeter(4.5));
        table.AddColumn(Unit.FromCentimeter(9));
        void Row(string k, string v, bool bold = false)
        {
            var r = table.AddRow();
            r.Cells[0].AddParagraph(k);
            var p = r.Cells[1].AddParagraph(v);
            p.Format.Font.Bold = bold;
            r.BottomPadding = Unit.FromPoint(3);
        }
        if (member.Number is { } number) Row("Mitgliedsnummer", number.ToString(De));
        Row("Beschluss", $"{resolution.Label} vom {resolution.Date.ToString("dd.MM.yyyy", De)}");
        Row("Grund", arrears ? $"Beitragsrückstand (gemäß {clause})" : $"Ausschluss (gemäß {clause})");
        Row("Ende der Mitgliedschaft", exit, true);

        if (!string.IsNullOrWhiteSpace(reason))
        {
            var heading = section.AddParagraph("Begründung:");
            heading.Format.SpaceBefore = Unit.FromCentimeter(0.6);
            heading.Format.Font.Bold = true;
            foreach (var line in reason.Split('\n')) section.AddParagraph(line);
        }

        if (arrears && openClaims.Count > 0)
        {
            var open = section.AddParagraph("Offene Beiträge:");
            open.Format.SpaceBefore = Unit.FromCentimeter(0.6);
            open.Format.Font.Bold = true;
            var claims = section.AddTable();
            claims.AddColumn(Unit.FromCentimeter(4.5));
            claims.AddColumn(Unit.FromCentimeter(5));
            claims.AddColumn(Unit.FromCentimeter(4));
            foreach (var c in openClaims)
            {
                var r = claims.AddRow();
                r.Cells[0].AddParagraph($"Mitgliedsbeitrag {c.Year}");
                r.Cells[1].AddParagraph(c.Reference);
                var amount = r.Cells[2].AddParagraph(c.Outstanding.ToString("0.00", De) + " €");
                amount.Format.Alignment = ParagraphAlignment.Right;
                r.BottomPadding = Unit.FromPoint(3);
            }
            section.AddParagraph("Die Beendigung der Mitgliedschaft hebt offene Beitragsforderungen nicht auf.")
                .Format.SpaceBefore = Unit.FromPoint(8);
        }

        if (!arrears && !string.IsNullOrWhiteSpace(club.ArbitrationText))
            section.AddParagraph(club.ArbitrationText.Trim()).Format.SpaceBefore = Unit.FromCentimeter(0.6);

        section.AddParagraph("Mit dem Ende der Mitgliedschaft enden alle Rechte aus der Mitgliedschaft. "
            + "Wenn du Fragen zu diesem Schreiben hast, melde dich bitte beim Präsidium.")
            .Format.SpaceBefore = Unit.FromCentimeter(0.6);

        var bye = section.AddParagraph($"Mit freundlichen Grüßen\nDas Präsidium von {club.Name}");
        bye.Format.SpaceBefore = Unit.FromCentimeter(1);

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var ms = new MemoryStream();
        renderer.PdfDocument.Save(ms, false);
        return ms.ToArray();
    }
}
