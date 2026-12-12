using MimeKit;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class OnboardingMailHtmlTests
{
    private static readonly MailOptions Options = new() { FromAddress = "verwaltung@club.example", FromName = "Musterverein" };

    private static MimeMessage Build(string body, ClubOptions? club = null, params OutboxAttachment[] attachments)
    {
        var message = MailOutbox.Build(new OutboxMail { To = "anna@example.org", Subject = "Betreff <b>", Body = body, MessageId = "x@club.example", Attachments = [.. attachments] },
            Options, club ?? new ClubOptions { Name = "Muster & Verein" });
        // Through the wire format, as a mail client sees it.
        using var ms = new MemoryStream();
        message.WriteTo(ms);
        ms.Position = 0;
        return MimeMessage.Load(ms);
    }

    [Fact]
    public void Html_is_escaped_and_the_plain_text_unchanged()
    {
        const string body = "Liebe/r <script>alert(\"x\")</script>,\n\nZeile 1\nZeile 2 & mehr";
        var m = Build(body);
        Assert.Equal(body, m.TextBody!.ReplaceLineEndings("\n").TrimEnd('\n'));
        Assert.DoesNotContain("<script", m.HtmlBody);
        Assert.Contains("&lt;script&gt;alert(&quot;x&quot;)&lt;/script&gt;", m.HtmlBody);
        Assert.Matches(@"Zeile 1<br>\r?\nZeile 2 &amp; mehr", m.HtmlBody);
        Assert.Contains("Muster &amp; Verein", m.HtmlBody);
        Assert.Contains("<title>Betreff &lt;b&gt;</title>", m.HtmlBody);
        Assert.Contains("#333333", m.HtmlBody);
        Assert.DoesNotContain("<img", m.HtmlBody);
        Assert.IsType<MultipartAlternative>(m.Body);
    }

    [Theory]
    [InlineData("Siehe https://app.example.org/antrag#token=a_b-c. Danke", "https://app.example.org/antrag#token=a_b-c")]
    [InlineData("(http://example.org/a?x=1&y=2)", "http://example.org/a?x=1&amp;y=2")]
    [InlineData("https://example.org/a_(b)", "https://example.org/a_(b)")]
    public void Http_links_become_clickable(string body, string href) =>
        Assert.Contains($"<a href=\"{href}\" style=\"color:#333333;\">{href}</a>", Build(body).HtmlBody);

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://example.org")]
    public void Other_schemes_stay_text(string body) => Assert.DoesNotContain("<a ", Build(body).HtmlBody);

    [Fact]
    public void A_quote_cannot_break_out_of_the_link() =>
        Assert.DoesNotContain("onclick=\"", Build("https://example.org/\"onclick=\"x").HtmlBody);

    [Fact]
    public void The_logo_is_an_inline_part_and_attachments_stay()
    {
        var club = new ClubOptions { Name = "Musterverein", LogoPath = DocumentBrandingTests.DummyLogo(), PrimaryColor = "#1d4ed8" };
        var m = Build("Text", club, new OutboxAttachment { Name = "a.pdf", ContentType = "application/pdf", Content = "%PDF-1.4"u8.ToArray() });
        Assert.Equal("a.pdf", Assert.Single(m.Attachments).ContentDisposition?.FileName);
        var logo = Assert.Single(m.BodyParts.OfType<MimePart>(), p => p.ContentType.IsMimeType("image", "png"));
        Assert.False(logo.IsAttachment);
        Assert.Contains($"src=\"cid:{logo.ContentId}\"", m.HtmlBody);
        Assert.Contains("#1d4ed8", m.HtmlBody);
        Assert.DoesNotMatch("(src|background)=\"http", m.HtmlBody);
        Assert.Equal("Text", m.TextBody!.Trim());
    }

    [Fact]
    public void Unusable_branding_falls_back_and_light_colours_are_not_used_for_text()
    {
        var broken = Build("Text", new ClubOptions { Name = "Musterverein", LogoPath = "/does/not/exist.png", PrimaryColor = "red;}" });
        Assert.DoesNotContain("<img", broken.HtmlBody);
        Assert.DoesNotContain("red;}", broken.HtmlBody);
        var light = Build("Text", new ClubOptions { Name = "Musterverein", PrimaryColor = "#ffee00" });
        Assert.Contains("solid #ffee00", light.HtmlBody);
        Assert.DoesNotContain("color:#ffee00;\">", light.HtmlBody);
    }
}
