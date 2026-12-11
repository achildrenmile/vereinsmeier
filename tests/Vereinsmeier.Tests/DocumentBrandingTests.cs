using QRCoder;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class DocumentBrandingTests
{
    private static readonly Member Anna = new() { FirstName = "Anna", LastName = "Musterfrau", Street = "Hauptplatz 1", PostalCode = "9800", City = "Spittal" };
    private static readonly FeeClaim Claim = new() { Year = 2027, Amount = 30m, DueDate = new DateOnly(2026, 12, 11), Reference = "MV-2027-0001" };

    /// <summary>A generated dummy logo (a QR pattern as 1160 px palette PNG); no real club logo lives in the repo.</summary>
    internal static string DummyLogo()
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode("dummy logo", QRCodeGenerator.ECCLevel.L);
        var path = Path.Combine(Directory.CreateTempSubdirectory("vm-logo").FullName, "logo.png");
        File.WriteAllBytes(path, new PngByteQRCode(data).GetGraphic(40, [29, 78, 216, 255], [255, 255, 255, 0]));
        return path;
    }

    private static int ImageCount(byte[] pdf) =>
        System.Text.RegularExpressions.Regex.Matches(System.Text.Encoding.Latin1.GetString(pdf), @"/Subtype\s*/Image").Count;

    [Fact]
    public void Fee_notice_with_logo_embeds_one_more_image()
    {
        var plain = new ClubOptions { Name = "Musterverein", Iban = "AT611904300234573201" };
        var branded = new ClubOptions { Name = "Musterverein", Iban = "AT611904300234573201", LogoPath = DummyLogo(), PrimaryColor = "#1d4ed8" };

        var without = FeeNoticePdf.Render(plain, Anna, Claim, new DateOnly(2026, 12, 7), null);
        var with = FeeNoticePdf.Render(branded, Anna, Claim, new DateOnly(2026, 12, 7), null);
        if (Environment.GetEnvironmentVariable("VM_DEBUG_PDF") is { } path) File.WriteAllBytes(path.Replace(".pdf", "-logo.pdf"), with);

        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(with, 0, 4));
        // The logo adds an image (plus its alpha mask, as it is transparent).
        Assert.True(ImageCount(with) > ImageCount(without));
        Assert.DoesNotContain("no valid type", System.Text.Encoding.Latin1.GetString(with));
        var reminder = FeeNoticePdf.Render(branded, Anna, Claim, new DateOnly(2026, 12, 25), branded.DunningLevels[0]);
        Assert.Equal(ImageCount(with), ImageCount(reminder));
    }

    [Theory]
    [InlineData("/does/not/exist.png", "#zzzzzz")]
    [InlineData("", "")]
    [InlineData(null, "rot")]
    [InlineData("/etc/hostname", "#12345")]
    public void Invalid_logo_or_colour_falls_back_without_crashing(string? logo, string? color)
    {
        var club = new ClubOptions { Name = "Musterverein", Iban = "AT611904300234573201", LogoPath = logo, PrimaryColor = color };
        var plain = FeeNoticePdf.Render(new ClubOptions { Name = "Musterverein", Iban = "AT611904300234573201" }, Anna, Claim, new DateOnly(2026, 12, 7), null);
        var pdf = FeeNoticePdf.Render(club, Anna, Claim, new DateOnly(2026, 12, 7), null);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Equal(ImageCount(plain), ImageCount(pdf));
        Assert.Equal(DocumentBranding.Neutral, DocumentBranding.PrimaryColor(club));
    }

    [Fact]
    public void Corrupt_png_is_ignored()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("vm-logo").FullName, "broken.png");
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5]);
        Assert.Null(DocumentBranding.LoadLogo(path));
        Assert.NotNull(DocumentBranding.LoadLogo(DummyLogo()));
    }

    [Theory]
    [InlineData("#1d4ed8", 0x1d, 0x4e, 0xd8)]
    [InlineData("1D4ED8", 0x1d, 0x4e, 0xd8)]
    [InlineData(" #fa0 ", 0xff, 0xaa, 0x00)]
    public void Parses_hex_colours(string hex, byte r, byte g, byte b)
    {
        var c = DocumentBranding.ParseColor(hex);
        Assert.NotNull(c);
        Assert.Equal((r, g, b), (c.Value.R, c.Value.G, c.Value.B));
    }

    [Fact]
    public void New_documents_get_the_header_with_one_call()
    {
        var club = new ClubOptions { Name = "Musterverein", LogoPath = DummyLogo(), PrimaryColor = "#0a7" };
        var (doc, section) = DocumentBranding.NewDocument(club, "Testdokument");
        section.AddParagraph("Inhalt");
        var pdf = DocumentBranding.Render(doc);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.True(ImageCount(pdf) >= 1);
    }
}
