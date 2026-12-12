using System.Globalization;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Documents;

/// <summary>
/// Club branding for every PDF (UC-D-01): logo and primary colour from the club configuration
/// (<see cref="ClubOptions.LogoPath"/>, <see cref="ClubOptions.PrimaryColor"/>). Without a usable logo
/// or colour the header falls back to the club name in neutral dark grey; it never throws.
/// </summary>
/// <remarks>
/// New documents call <see cref="NewDocument"/> (or <see cref="AddHeader"/> for an existing section) once:
/// <code>
/// var (doc, section) = DocumentBranding.NewDocument(club, "Protokoll");
/// section.AddParagraph("…");
/// return DocumentBranding.Render(doc);
/// </code>
/// </remarks>
public static class DocumentBranding
{
    /// <summary>Neutral fallback colour (dark grey).</summary>
    public static readonly Color Neutral = new(0x33, 0x33, 0x33);

    /// <summary>Logos above this size are ignored; the configured source is meant to be about 1024 × 1024 px.</summary>
    public const long MaxLogoBytes = 5 * 1024 * 1024;

    private static readonly Unit LogoHeight = Unit.FromCentimeter(1.8);

    static DocumentBranding() => EnsureFonts();

    /// <summary>Registers the embedded fonts once per process.</summary>
    public static void EnsureFonts()
    {
        if (GlobalFontSettings.FontResolver is not EmbeddedFonts)
            GlobalFontSettings.FontResolver = new EmbeddedFonts();
    }

    /// <summary>A4 document with embedded fonts, standard margins and the branded header on every page.</summary>
    public static (Document Document, Section Section) NewDocument(ClubOptions club, string title)
    {
        var doc = new Document();
        doc.Info.Title = title;
        doc.Info.Author = club.Name;
        var style = doc.Styles[StyleNames.Normal]!;
        style.Font.Name = EmbeddedFonts.Family;
        style.Font.Size = 10.5;

        return (doc, AddSection(doc, club));
    }

    /// <summary>A further part of the document that starts on a new page with the branded header.</summary>
    public static Section AddSection(Document doc, ClubOptions club)
    {
        var section = doc.AddSection();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.LeftMargin = Unit.FromCentimeter(2.5);
        section.PageSetup.RightMargin = Unit.FromCentimeter(2);
        AddHeader(section, club);
        return section;
    }

    /// <summary>
    /// Adds the branded page header (logo left, club name in the primary colour, coloured rule) to a section
    /// and makes room for it in the top margin.
    /// </summary>
    public static void AddHeader(Section section, ClubOptions club)
    {
        EnsureFonts();
        var color = PrimaryColor(club);
        section.PageSetup.HeaderDistance = Unit.FromCentimeter(1);
        if (section.PageSetup.TopMargin.Centimeter < 3.8) section.PageSetup.TopMargin = Unit.FromCentimeter(3.8);

        var header = section.Headers.Primary;
        var table = header.AddTable();
        table.Borders.Visible = false;
        var logo = LoadImage(club.LogoPath);
        var emblem = LoadImage(club.EmblemPath);
        // Logo left, name in the middle (centred only with an emblem), emblem right; the same height, proportions kept.
        const double total = 16.3, pad = 0.4;
        var logoCol = logo is null ? 0 : logo.Value.Width + pad;
        var emblemCol = emblem is null ? 0 : emblem.Value.Width + pad;
        var side = emblem is null ? logoCol : Math.Max(logoCol, emblemCol); // equal sides keep the name centred
        if (logo is not null || emblem is not null) table.AddColumn(Unit.FromCentimeter(emblem is null ? logoCol : side));
        table.AddColumn(Unit.FromCentimeter(total - (emblem is null ? logoCol : 2 * side)));
        if (emblem is not null) table.AddColumn(Unit.FromCentimeter(side));
        var row = table.AddRow();
        row.VerticalAlignment = VerticalAlignment.Center;
        row.Borders.Bottom.Color = color;
        row.Borders.Bottom.Width = Unit.FromPoint(1.5);
        row.BottomPadding = Unit.FromPoint(4);

        var col = 0;
        if (logo is not null || emblem is not null)
        {
            var cell = row.Cells[col++];
            if (logo is not null) AddImage(cell, logo.Value.Reference);
        }
        var name = row.Cells[col++].AddParagraph(club.Name);
        name.Format.Font.Size = 16;
        name.Format.Font.Bold = true;
        name.Format.Font.Color = color;
        if (emblem is not null)
        {
            name.Format.Alignment = ParagraphAlignment.Center;
            var cell = row.Cells[col];
            cell.Format.Alignment = ParagraphAlignment.Right;
            AddImage(cell, emblem.Value.Reference);
        }
    }

    private static void AddImage(Cell cell, string reference)
    {
        var img = cell.AddParagraph().AddImage(reference);
        img.Height = LogoHeight;
        img.LockAspectRatio = true;
    }

    /// <summary>The checked image as a MigraDoc reference and its width in cm at the header height; null if unusable.</summary>
    private static (string Reference, double Width)? LoadImage(string? path)
    {
        if (LoadLogoBytes(path) is not { } bytes) return null;
        try
        {
            using var img = XImage.FromStream(new MemoryStream(bytes));
            if (img.PixelHeight <= 0 || img.PixelWidth <= 0) return null;
            var width = Math.Min(LogoHeight.Centimeter * img.PixelWidth / img.PixelHeight, 3.5);
            return ("base64:" + Convert.ToBase64String(bytes), width);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Renders a MigraDoc document to PDF bytes.</summary>
    public static byte[] Render(Document doc)
    {
        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var ms = new MemoryStream();
        renderer.PdfDocument.Save(ms, false);
        return ms.ToArray();
    }

    /// <summary>Primary colour from the configuration, or <see cref="Neutral"/> if missing or invalid.</summary>
    public static Color PrimaryColor(ClubOptions club) => ParseColor(club.PrimaryColor) ?? Neutral;

    /// <summary>Parses "#RRGGBB", "RRGGBB" or "#RGB"; anything else yields null.</summary>
    public static Color? ParseColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var h = hex.Trim().TrimStart('#');
        if (h.Length == 3) h = string.Concat(h.Select(c => new string(c, 2)));
        if (h.Length != 6 || !uint.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)) return null;
        return new Color((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    /// <summary>
    /// Reads the logo as a MigraDoc image reference ("base64:…"). Returns null if the path is empty, missing,
    /// too large, not PNG/JPEG or cannot be decoded.
    /// </summary>
    public static string? LoadLogo(string? path) =>
        LoadLogoBytes(path) is { } bytes ? "base64:" + Convert.ToBase64String(bytes) : null;

    /// <summary>The checked logo file (PNG or JPEG); null under the same conditions as <see cref="LoadLogo"/>.</summary>
    public static byte[]? LoadLogoBytes(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var file = new FileInfo(path);
            if (!file.Exists || file.Length == 0 || file.Length > MaxLogoBytes) return null;
            var bytes = File.ReadAllBytes(file.FullName);
            if (!IsPng(bytes) && !IsJpeg(bytes)) return null;
            // Decode once so a broken file falls back here instead of failing while rendering.
            using (XImage.FromStream(new MemoryStream(bytes))) { }
            return bytes;
        }
        catch (Exception)
        {
            // Unreadable or undecodable logo: documents fall back to the neutral header.
            return null;
        }
    }

    internal static bool IsPng(ReadOnlySpan<byte> b) => b.Length > 8 && b[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

    internal static bool IsJpeg(ReadOnlySpan<byte> b) => b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;
}
