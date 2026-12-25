using System.Globalization;
using MigraDoc.DocumentObjectModel;
using PdfSharp.Fonts;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Documents;

/// <summary>Fee notice or reminder as PDF with EPC QR code. Fonts are embedded (Liberation Sans, OFL).</summary>
public static class FeeNoticePdf
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    public static byte[] Render(ClubOptions club, Member member, FeeClaim claim, DateOnly date, DunningLevelOption? level)
    {
        var (doc, section) = DocumentBranding.NewDocument(club,
            level is null ? $"Beitragsvorschreibung {claim.Year}" : $"{level.Label} {claim.Year}");
        AddLetter(section, club, member, claim, date, level);
        return DocumentBranding.Render(doc);
    }

    /// <summary>The notices of several members in one file for printing; each starts on a new page.</summary>
    public static byte[] RenderAll(ClubOptions club, IReadOnlyList<(Member Member, FeeClaim Claim)> letters, int year, DateOnly date) =>
        RenderAll(club, letters.Select(l => (l.Member, l.Claim, (DunningLevelOption?)null)).ToList(), $"Beitragsvorschreibungen {year}", date);

    /// <param name="letters">With a level: a reminder.</param>
    public static byte[] RenderAll(ClubOptions club, IReadOnlyList<(Member Member, FeeClaim Claim, DunningLevelOption? Level)> letters, string title, DateOnly date)
    {
        var (doc, first) = DocumentBranding.NewDocument(club, title);
        for (var i = 0; i < letters.Count; i++)
            AddLetter(i == 0 ? first : DocumentBranding.AddSection(doc, club), club, letters[i].Member, letters[i].Claim, date, letters[i].Level);
        return DocumentBranding.Render(doc);
    }

    private static void AddLetter(Section section, ClubOptions club, Member member, FeeClaim claim, DateOnly date, DunningLevelOption? level)
    {
        if (!BankDetails.IsValidIban(BankDetails.NormalizeIban(club.Iban))) throw new DomainException(BankDetails.InvalidIban);
        var address = section.AddParagraph();
        address.AddText(member.FullName);
        if (!string.IsNullOrWhiteSpace(member.Street)) { address.AddLineBreak(); address.AddText(member.Street); }
        if (!string.IsNullOrWhiteSpace(member.City)) { address.AddLineBreak(); address.AddText($"{member.PostalCode} {member.City}".Trim()); }
        address.Format.SpaceAfter = Unit.FromCentimeter(1);

        var dateLine = section.AddParagraph(date.ToString("d. MMMM yyyy", De));
        dateLine.Format.Alignment = ParagraphAlignment.Right;
        dateLine.Format.SpaceAfter = Unit.FromCentimeter(0.8);

        var title = section.AddParagraph(level is null ? $"Mitgliedsbeitrag {claim.Year}" : $"{level.Label}: Mitgliedsbeitrag {claim.Year}");
        title.Format.Font.Size = 13;
        title.Format.Font.Bold = true;
        title.Format.Font.Color = DocumentBranding.PrimaryColor(club);
        title.Format.SpaceAfter = Unit.FromCentimeter(0.5);

        section.AddParagraph($"Liebe/r {member.FirstName},").Format.SpaceAfter = Unit.FromPoint(8);
        section.AddParagraph(level is null
            ? $"danke für deine Mitgliedschaft! Wir ersuchen um Überweisung des Mitgliedsbeitrags {claim.Year} bis {claim.DueDate.ToString("dd.MM.yyyy", De)}."
            : $"leider konnten wir bis heute keinen Zahlungseingang für den Mitgliedsbeitrag {claim.Year} (fällig am {claim.DueDate.ToString("dd.MM.yyyy", De)}) finden. "
              + "Bitte überweise den offenen Betrag in den nächsten Tagen. Falls du schon bezahlt hast, betrachte dieses Schreiben bitte als gegenstandslos.")
            .Format.SpaceAfter = Unit.FromPoint(12);

        var table = section.AddTable();
        table.AddColumn(Unit.FromCentimeter(4.5));
        table.AddColumn(Unit.FromCentimeter(7));
        void Row(string k, string v, bool bold = false)
        {
            var r = table.AddRow();
            r.Cells[0].AddParagraph(k);
            var p = r.Cells[1].AddParagraph(v);
            p.Format.Font.Bold = bold;
            r.BottomPadding = Unit.FromPoint(3);
        }
        Row("Betrag", claim.Outstanding.ToString("0.00", De) + " €", true);
        Row("Empfänger", club.Name);
        Row("IBAN", FormatIban(club.Iban));
        if (!string.IsNullOrWhiteSpace(club.Bic)) Row("BIC", club.Bic);
        Row("Verwendungszweck", claim.Reference, true);

        if (claim.Outstanding > 0)
        {
            var payload = EpcQr.Payload(club.Name, club.Iban, club.Bic, claim.Outstanding, $"Mitgliedsbeitrag {claim.Year} {claim.Reference}");
            var bmp = EpcQr.Bmp(payload, 8);
            var qr = section.AddParagraph();
            qr.Format.SpaceBefore = Unit.FromCentimeter(0.8);
            var img = qr.AddImage("base64:" + Convert.ToBase64String(bmp));
            img.Width = Unit.FromCentimeter(4);
            section.AddParagraph("QR-Code mit der Banking-App scannen (\"Zahlschein scannen\").").Format.Font.Size = 8.5;
        }
        else
        {
            var paid = section.AddParagraph(claim.Status == ClaimStatus.Cancelled
                ? "Für diesen Beitrag ist nichts mehr zu bezahlen." : "Dieser Beitrag ist bereits bezahlt. Danke!");
            paid.Format.SpaceBefore = Unit.FromCentimeter(0.8);
            paid.Format.Font.Bold = true;
        }

        var bye = section.AddParagraph($"Vielen Dank!\nDas Präsidium von {club.Name}");
        bye.Format.SpaceBefore = Unit.FromCentimeter(1);
    }

    public static string FormatIban(string iban)
    {
        var clean = iban.Replace(" ", "").ToUpperInvariant();
        return string.Join(' ', Enumerable.Range(0, (clean.Length + 3) / 4).Select(i => clean.Substring(i * 4, Math.Min(4, clean.Length - i * 4))));
    }
}

internal sealed class EmbeddedFonts : IFontResolver
{
    public const string Family = "Liberation Sans";

    public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic) =>
        new(bold ? "LiberationSans-Bold" : "LiberationSans-Regular", false, italic);

    public byte[]? GetFont(string faceName)
    {
        using var s = typeof(EmbeddedFonts).Assembly.GetManifestResourceStream($"Vereinsmeier.Api.Documents.Fonts.{faceName}.ttf")
            ?? throw new InvalidOperationException($"Font {faceName} not embedded.");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
