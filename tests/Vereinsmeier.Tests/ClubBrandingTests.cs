using System.Text;
using QRCoder;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>The one branding source (UC-D-01): Club__BrandingPath with config.json and logo; the old settings still win.</summary>
public class ClubBrandingTests
{
    // An invented club with its own colours; the logo is a generated pattern.
    internal const string ConfigJson = """
        {
          "clubName": "Segelclub Seewinkel",
          "authority": "https://login.seewinkel.example/realms/seewinkel",
          "clientId": "vereinsmeier-web",
          "branding": { "logo": "/club/logo.png", "emblem": "/club/emblem.png", "colors": { "brand": "#0b7285", "accent": "#e8590c" } },
          "imprintUrl": "https://seewinkel.example/impressum",
          "privacyUrl": "https://seewinkel.example/datenschutz"
        }
        """;

    internal static byte[] Png(int pixelsPerModule, string text = "seewinkel") =>
        new PngByteQRCode(new QRCodeGenerator().CreateQrCode(text, QRCodeGenerator.ECCLevel.L)).GetGraphic(pixelsPerModule, [11, 114, 133, 255], [255, 255, 255, 0]);

    /// <summary>A branding directory of the invented club; <paramref name="config"/> replaces the default config.json.</summary>
    internal static string Directory(string? config = ConfigJson, byte[]? logo = null, string logoName = "logo.png")
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("vm-branding").FullName;
        if (config is not null) File.WriteAllText(Path.Combine(dir, "config.json"), config);
        File.WriteAllBytes(Path.Combine(dir, logoName), logo ?? Png(40));
        File.WriteAllBytes(Path.Combine(dir, "emblem.png"), Png(24, "emblem"));
        return dir;
    }

    private static ClubOptions Applied(string? dir, string? logoPath = null, string? color = null, string? emblemPath = null)
    {
        var o = new ClubOptions { BrandingPath = dir, LogoPath = logoPath, PrimaryColor = color, EmblemPath = emblemPath };
        ClubBranding.Apply(o);
        return o;
    }

    private static readonly Member Anna = new() { FirstName = "Anna", LastName = "Muster", Street = "Hauptplatz 1", PostalCode = "9800", City = "Spittal" };
    private static readonly FeeClaim Claim = new() { Year = 2027, Amount = 30m, DueDate = new DateOnly(2026, 12, 11), Reference = "SW-2027-0001" };

    private static int ImageCount(byte[] pdf) =>
        System.Text.RegularExpressions.Regex.Matches(Encoding.Latin1.GetString(pdf), @"/Subtype\s*/Image").Count;

    [Fact]
    public void Branding_directory_gives_logo_colour_name_and_privacy_link()
    {
        var dir = Directory();
        var o = Applied(dir);
        Assert.Equal(Path.Combine(dir, "logo.png"), o.LogoPath);
        Assert.Equal(Path.Combine(dir, "emblem.png"), o.EmblemPath);
        Assert.Equal("#0b7285", o.PrimaryColor);
        Assert.Equal("Segelclub Seewinkel", o.Name);
        Assert.Equal("https://seewinkel.example/datenschutz", o.Application.PrivacyUrl);
        var status = ClubBranding.Inspect(o);
        Assert.Equal(("branding", "branding", LogoState.Ok), (status.LogoSource, status.ColorSource, status.Logo));
        Assert.Empty(status.Problems);
    }

    [Fact]
    public void Pdf_and_mail_use_the_branding_directory()
    {
        var plain = new ClubOptions { Iban = "AT611904300234573201" };
        var club = Applied(Directory());
        club.Iban = plain.Iban;

        var without = FeeNoticePdf.Render(plain, Anna, Claim, new DateOnly(2026, 12, 7), null);
        var with = FeeNoticePdf.Render(club, Anna, Claim, new DateOnly(2026, 12, 7), null);
        Assert.True(ImageCount(with) > ImageCount(without));
        Assert.Equal(new MigraDoc.DocumentObjectModel.Color(0x0b, 0x72, 0x85), DocumentBranding.PrimaryColor(club));

        var message = MailOutbox.Build(new OutboxMail { To = "anna@example.org", Subject = "Hallo", Body = "Text", MessageId = "x@seewinkel.example" },
            new MailOptions { FromAddress = "verwaltung@seewinkel.example" }, club);
        Assert.Contains("#0b7285", message.HtmlBody);
        Assert.Contains("Segelclub Seewinkel", message.HtmlBody);
        Assert.Contains("cid:", message.HtmlBody);
        Assert.Equal("Segelclub Seewinkel", message.From.Mailboxes.Single().Name);
    }

    [Fact]
    public void Without_branding_the_mail_sender_name_is_still_the_club_name()
    {
        var message = MailOutbox.Build(new OutboxMail { To = "anna@example.org", Subject = "Hallo", Body = "Text", MessageId = "x@club.example" },
            new MailOptions { FromAddress = "verwaltung@club.example", FromName = "" }, new ClubOptions { Name = "Segelclub Seewinkel" });
        Assert.Equal("Segelclub Seewinkel", message.From.Mailboxes.Single().Name);
        var named = MailOutbox.Build(new OutboxMail { To = "anna@example.org", Subject = "Hallo", Body = "Text", MessageId = "x@club.example" },
            new MailOptions { FromAddress = "verwaltung@club.example", FromName = "Präsidium" }, new ClubOptions { Name = "Segelclub Seewinkel" });
        Assert.Equal("Präsidium", named.From.Mailboxes.Single().Name);
    }

    [Fact]
    public void Old_settings_win_over_the_branding_directory()
    {
        var other = Path.Combine(Directory(), "other.png");
        File.WriteAllBytes(other, Png(30));
        var o = Applied(Directory(), other, "#112233");
        o.Name = "Alpenrunde"; // set explicitly: not the neutral default
        Assert.Equal(other, o.LogoPath);
        Assert.Equal("#112233", o.PrimaryColor);
        var status = ClubBranding.Inspect(o);
        Assert.Equal(("settings", "settings"), (status.LogoSource, status.ColorSource));

        var named = new ClubOptions { Name = "Alpenrunde", BrandingPath = Directory() };
        ClubBranding.Apply(named);
        Assert.Equal("Alpenrunde", named.Name);
    }

    [Fact]
    public void Nothing_set_changes_nothing()
    {
        var o = Applied(null);
        Assert.Null(o.LogoPath);
        Assert.Null(o.PrimaryColor);
        Assert.Equal("Musterverein", o.Name);
        Assert.Equal("none", ClubBranding.Inspect(o).LogoSource);
    }

    [Fact]
    public void Missing_or_broken_config_is_ignored_and_reported()
    {
        var o = Applied(Directory(config: null));
        Assert.Null(o.LogoPath);
        Assert.Contains("config.json", Assert.Single(ClubBranding.Inspect(o).Problems));

        o = Applied(Directory(config: "{ this is not json"));
        Assert.Null(o.PrimaryColor);
        Assert.Contains("cannot be read", Assert.Single(ClubBranding.Inspect(o).Problems));

        o = Applied(Directory(config: """{ "clubName": 5, "branding": "x" }"""));
        Assert.Null(o.LogoPath);
        Assert.Equal("Musterverein", o.Name);
    }

    [Theory]
    [InlineData("""{ "clubName": "Segelclub Seewinkel" }""", true)]
    [InlineData("""{ "imprintUrl": " " }""", true)]
    [InlineData("""{ "imprintUrl": "javascript:alert(1)" }""", true)]
    [InlineData("""{ "imprintUrl": "https://seewinkel.example/impressum" }""", false)]
    public async Task A_missing_imprint_is_a_problem_and_in_the_log_at_start(string config, bool missing)
    {
        var o = Applied(Directory(config: config));
        Assert.Equal(missing, ClubBranding.Inspect(o).Problems.Contains(ClubBranding.MissingImprint));
        var log = new WarningLog();
        await new BrandingCheck(Microsoft.Extensions.Options.Options.Create(o), log).StartAsync(default);
        Assert.Equal(missing, log.Lines.Any(l => l.Contains("Impressum fehlt")));
    }

    private sealed class WarningLog : Microsoft.Extensions.Logging.ILogger<BrandingCheck>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? ex, Func<TState, Exception?, string> text)
        {
            if (level == Microsoft.Extensions.Logging.LogLevel.Warning) Lines.Add(text(state, ex));
        }
    }

    [Fact]
    public void Missing_logo_is_reported_and_the_pdf_and_mail_still_work()
    {
        var dir = Directory();
        File.Delete(Path.Combine(dir, "logo.png"));
        var o = Applied(dir);
        o.Iban = "AT611904300234573201";
        var status = ClubBranding.Inspect(o);
        Assert.Equal(LogoState.Missing, status.Logo);
        Assert.Single(status.Problems);

        var pdf = FeeNoticePdf.Render(o, Anna, Claim, new DateOnly(2026, 12, 7), null);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        var message = MailOutbox.Build(new OutboxMail { To = "anna@example.org", Subject = "Hallo", Body = "Text", MessageId = "x@seewinkel.example" },
            new MailOptions { FromAddress = "verwaltung@seewinkel.example" }, o);
        Assert.DoesNotContain("cid:logo", message.HtmlBody);
    }

    [Fact]
    public void Broken_logo_is_reported_and_the_pdf_still_works()
    {
        var dir = Directory(logo: Encoding.ASCII.GetBytes("this is not an image"));
        File.Delete(Path.Combine(dir, "emblem.png"));
        var o = Applied(dir);
        o.Iban = "AT611904300234573201";
        Assert.Equal(LogoState.Unreadable, ClubBranding.Inspect(o).Logo);
        var pdf = FeeNoticePdf.Render(o, Anna, Claim, new DateOnly(2026, 12, 7), null);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Equal(ImageCount(FeeNoticePdf.Render(new ClubOptions { Iban = o.Iban }, Anna, Claim, new DateOnly(2026, 12, 7), null)), ImageCount(pdf));
    }

    [Fact]
    public void Small_logo_is_a_warning_but_still_used()
    {
        var o = Applied(Directory(logo: Png(8, "x")));
        var status = ClubBranding.Inspect(o);
        Assert.Equal(LogoState.TooSmall, status.Logo);
        Assert.True(status.LogoWidth < ClubBranding.MinLogoPixels);
        Assert.Contains("1024 px recommended", Assert.Single(status.Problems));
        Assert.NotNull(o.LogoPath);
        Assert.NotNull(DocumentBranding.LoadLogo(o.LogoPath));
    }

    [Theory]
    [InlineData("/club/../secret.png")]
    [InlineData("../secret.png")]
    [InlineData("https://evil.example/logo.png")]
    [InlineData("//evil.example/logo.png")]
    [InlineData("..\\secret.png")]
    public void Logo_path_outside_the_directory_is_refused(string logo)
    {
        var dir = Directory(config: ConfigJson.Replace("/club/logo.png", logo.Replace("\\", "\\\\")));
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(dir)!, "secret.png"), Png(40));
        var o = Applied(dir);
        Assert.Null(o.LogoPath);
        Assert.Equal(LogoState.OutsideDirectory, ClubBranding.Inspect(o).Logo);
    }

    [Fact]
    public void An_absolute_path_is_a_web_path_below_the_directory_never_a_file_of_the_host()
    {
        var dir = Directory(config: ConfigJson.Replace("/club/logo.png", "/etc/hostname"));
        var o = Applied(dir);
        Assert.Equal(Path.Combine(dir, "etc", "hostname"), o.LogoPath);
        Assert.Equal(LogoState.Missing, ClubBranding.Inspect(o).Logo);
    }

    [Fact]
    public void A_link_that_leads_out_of_the_directory_is_refused()
    {
        var dir = Directory(logoName: "real.png");
        var secret = Path.Combine(System.IO.Directory.CreateTempSubdirectory("vm-secret").FullName, "secret.png");
        File.WriteAllBytes(secret, Png(40));
        File.CreateSymbolicLink(Path.Combine(dir, "logo.png"), secret);
        File.CreateSymbolicLink(Path.Combine(dir, "inside.png"), Path.Combine(dir, "real.png"));

        Assert.Null(ClubBranding.ResolveInside(dir, "/club/logo.png"));
        Assert.NotNull(ClubBranding.ResolveInside(dir, "/club/inside.png"));
        Assert.Null(Applied(dir).LogoPath);
    }

    [Fact]
    public void Nested_files_and_plain_names_resolve_inside_the_directory()
    {
        var dir = Directory();
        Assert.Equal(Path.Combine(dir, "logo.png"), ClubBranding.ResolveInside(dir, "logo.png"));
        Assert.Equal(Path.Combine(dir, "img", "logo.png"), ClubBranding.ResolveInside(dir, "/club/img/logo.png"));
    }

    [Fact]
    public void Logo_of_1024_is_not_needed_but_256_is()
    {
        Assert.Equal(LogoState.Ok, ClubBranding.Inspect(Applied(Directory(logo: Png(16, "x")))).Logo); // about 460 px: sharp enough, no warning
        Assert.Equal(LogoState.TooSmall, ClubBranding.Inspect(Applied(Directory(logo: Png(8, "x")))).Logo); // about 230 px
    }

    [Fact]
    public void Emblem_goes_right_of_the_name_in_pdf_and_mail()
    {
        var club = Applied(Directory());
        club.Iban = "AT611904300234573201";
        var withoutEmblem = Applied(Directory());
        withoutEmblem.EmblemPath = null;
        withoutEmblem.Iban = club.Iban;
        Assert.True(ImageCount(FeeNoticePdf.Render(club, Anna, Claim, new DateOnly(2026, 12, 7), null)) > ImageCount(FeeNoticePdf.Render(withoutEmblem, Anna, Claim, new DateOnly(2026, 12, 7), null)));

        var message = MailOutbox.Build(new OutboxMail { To = "anna@example.org", Subject = "Hallo", Body = "Text", MessageId = "x@seewinkel.example" },
            new MailOptions { FromAddress = "verwaltung@seewinkel.example" }, club);
        var html = message.HtmlBody!;
        var (logoAt, nameAt, emblemAt) = (html.IndexOf("cid:logo@", StringComparison.Ordinal), html.IndexOf(">Segelclub Seewinkel</td>", StringComparison.Ordinal), html.IndexOf("cid:emblem@", StringComparison.Ordinal));
        Assert.True(logoAt > 0 && logoAt < nameAt && nameAt < emblemAt, "order logo, name, emblem");
        Assert.Equal(2, html.Split("alt=\"\"").Length - 1); // both decorative
        Assert.Equal(2, message.BodyParts.Count(p => p.ContentType.MediaType == "image"));
        // The name takes the free width, the emblem sits at the right edge (attributes and style, for mail clients).
        Assert.Matches("""<td width="100%" align="center"[^>]*width:100%""", html);
        Assert.Matches("""<td width="1" align="right"[^>]*text-align:right[^>]*><img src="cid:emblem@""", html);

        var single = MailOutbox.Build(new OutboxMail { To = "anna@example.org", Subject = "Hallo", Body = "Text", MessageId = "x@seewinkel.example" },
            new MailOptions { FromAddress = "verwaltung@seewinkel.example" }, withoutEmblem);
        Assert.DoesNotContain("cid:emblem", single.HtmlBody);
        Assert.Contains("text-align:left", single.HtmlBody);
    }

    [Fact]
    public void Emblem_only_pdf_still_renders_and_a_broken_emblem_is_ignored()
    {
        var club = new ClubOptions { Iban = "AT611904300234573201", EmblemPath = Path.Combine(Directory(), "emblem.png") };
        Assert.Equal("%PDF", Encoding.ASCII.GetString(FeeNoticePdf.Render(club, Anna, Claim, new DateOnly(2026, 12, 7), null), 0, 4));
        club.EmblemPath = Path.Combine(Directory(), "config.json");
        var pdf = FeeNoticePdf.Render(club, Anna, Claim, new DateOnly(2026, 12, 7), null);
        Assert.Equal(ImageCount(FeeNoticePdf.Render(new ClubOptions { Iban = club.Iban }, Anna, Claim, new DateOnly(2026, 12, 7), null)), ImageCount(pdf));
    }

    [Fact]
    public void Emblem_path_outside_missing_or_in_a_wrong_format_is_reported()
    {
        var outside = Applied(Directory(config: ConfigJson.Replace("/club/emblem.png", "../secret.png")));
        Assert.Null(outside.EmblemPath);
        Assert.Equal(LogoState.OutsideDirectory, ClubBranding.Inspect(outside).Emblem.State);

        var dir = Directory();
        File.Delete(Path.Combine(dir, "emblem.png"));
        Assert.Equal(LogoState.Missing, ClubBranding.Inspect(Applied(dir)).Emblem.State);

        File.WriteAllBytes(Path.Combine(dir, "emblem.png"), Encoding.ASCII.GetBytes("RIFF\0\0\0\0WEBPVP8 ........"));
        var webp = ClubBranding.Inspect(Applied(dir));
        Assert.Equal(LogoState.WrongFormat, webp.Emblem.State);
        Assert.Contains("WEBP", Assert.Single(webp.Problems));
        Assert.Equal(LogoState.Ok, webp.Logo); // the logo is not affected
    }

    [Fact]
    public void Old_emblem_setting_wins_and_a_large_image_stays_out_of_mails()
    {
        var other = Path.Combine(Directory(), "other.png");
        File.WriteAllBytes(other, Png(12));
        var o = Applied(Directory(), emblemPath: other);
        Assert.Equal(other, o.EmblemPath);
        Assert.Equal("settings", ClubBranding.Inspect(o).Emblem.Source);

        var big = Directory(logo: Png(40));
        File.WriteAllBytes(Path.Combine(big, "logo.png"), [.. Png(40), .. new byte[ClubBranding.MaxMailImageBytes]]); // valid PNG followed by padding
        var club = Applied(big);
        var status = ClubBranding.Inspect(club);
        Assert.True(status.LogoMailTooLarge);
        var message = MailOutbox.Build(new OutboxMail { To = "anna@example.org", Subject = "Hallo", Body = "Text", MessageId = "x@seewinkel.example" },
            new MailOptions { FromAddress = "verwaltung@seewinkel.example" }, club);
        Assert.DoesNotContain("cid:logo", message.HtmlBody);
        Assert.Contains("cid:emblem", message.HtmlBody);
        Assert.Contains("Segelclub Seewinkel", message.HtmlBody);
    }
}
