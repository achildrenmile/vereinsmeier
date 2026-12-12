using Vereinsmeier.Api.Platform;
using System.Globalization;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace Vereinsmeier.Api.Documents;

/// <summary>Shared layout for the A4 finance reports (year statement, audit report). Fonts are embedded (Liberation Sans, OFL).</summary>
internal static class ReportLayout
{
    public static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");
    private static readonly Color Line = new(0xFF, 0xC8, 0xCF, 0xD8);
    private static readonly Color Head = new(0xFF, 0xEE, 0xF1, 0xF5);

    static ReportLayout()
    {
        if (GlobalFontSettings.FontResolver is not EmbeddedFonts)
            GlobalFontSettings.FontResolver = new EmbeddedFonts();
    }

    public static string Eur(decimal v) => v.ToString("#,##0.00", De) + " €";

    public static (Document Doc, Section Section) Create(string title, ClubOptions clubOptions, string subtitle)
    {
        var doc = new Document();
        doc.Info.Title = title;
        doc.Info.Subject = title;
        doc.Info.Author = clubOptions.Name;
        var style = doc.Styles[StyleNames.Normal]!;
        style.Font.Name = EmbeddedFonts.Family;
        style.Font.Size = 9.5;

        var section = doc.AddSection();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.LeftMargin = Unit.FromCentimeter(2.2);
        section.PageSetup.RightMargin = Unit.FromCentimeter(2);
        section.PageSetup.TopMargin = Unit.FromCentimeter(2);
        section.PageSetup.BottomMargin = Unit.FromCentimeter(2);

        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Font.Size = 8;
        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.AddText($"{clubOptions.Name} · {title} · Seite ");
        footer.AddPageField();
        footer.AddText(" von ");
        footer.AddNumPagesField();

        DocumentBranding.AddHeader(section, clubOptions);
        var head = section.AddParagraph(title);
        head.Format.Font.Size = 13;
        head.Format.Font.Bold = true;
        head.Format.SpaceBefore = Unit.FromPoint(6);
        var sub = section.AddParagraph(subtitle);
        sub.Format.Font.Size = 8.5;
        sub.Format.SpaceAfter = Unit.FromCentimeter(0.6);
        return (doc, section);
    }

    public static void Heading(Section section, string text)
    {
        var p = section.AddParagraph(text);
        p.Format.Font.Size = 11;
        p.Format.Font.Bold = true;
        p.Format.SpaceBefore = Unit.FromCentimeter(0.5);
        p.Format.SpaceAfter = Unit.FromPoint(4);
        p.Format.KeepWithNext = true;
    }

    public static Paragraph Text(Section section, string text, bool bold = false)
    {
        var p = section.AddParagraph(text);
        p.Format.Font.Bold = bold;
        p.Format.SpaceAfter = Unit.FromPoint(4);
        return p;
    }

    /// <summary>Table with a header row; columns are (title, width in cm, right-aligned).</summary>
    public static Table Table(Section section, params (string Title, double Cm, bool Right)[] columns)
    {
        var t = section.AddTable();
        t.Borders.Bottom.Width = 0.5;
        t.Borders.Bottom.Color = Line;
        foreach (var c in columns)
            t.AddColumn(Unit.FromCentimeter(c.Cm)).Format.Alignment = c.Right ? ParagraphAlignment.Right : ParagraphAlignment.Left;
        var head = t.AddRow();
        head.HeadingFormat = true;
        head.Shading.Color = Head;
        head.Format.Font.Bold = true;
        for (var i = 0; i < columns.Length; i++) head.Cells[i].AddParagraph(columns[i].Title);
        return t;
    }

    public static Row Row(Table t, bool bold, params string[] values)
    {
        var r = t.AddRow();
        r.TopPadding = Unit.FromPoint(2);
        r.BottomPadding = Unit.FromPoint(2);
        r.Format.Font.Bold = bold;
        for (var i = 0; i < values.Length; i++) r.Cells[i].AddParagraph(values[i]);
        return r;
    }

    public static byte[] Render(Document doc)
    {
        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var ms = new MemoryStream();
        renderer.PdfDocument.Save(ms, false);
        return ms.ToArray();
    }

    /// <summary>All paragraph text of the document, for tests and plain-text previews.</summary>
    public static string PlainText(Document doc)
    {
        var sb = new System.Text.StringBuilder();
        void Walk(DocumentObject? o)
        {
            switch (o)
            {
                case Paragraph p:
                    foreach (var e in p.Elements) if (e is MigraDoc.DocumentObjectModel.Text t) sb.Append(t.Content);
                    sb.Append('\n');
                    break;
                case Table t:
                    for (var r = 0; r < t.Rows.Count; r++)
                        for (var c = 0; c < t.Columns.Count; c++)
                            foreach (var e in t[r, c].Elements) Walk(e as DocumentObject);
                    break;
            }
        }
        foreach (var s in doc.Sections.OfType<Section>())
            foreach (var e in s.Elements) Walk(e as DocumentObject);
        return sb.ToString();
    }
}
