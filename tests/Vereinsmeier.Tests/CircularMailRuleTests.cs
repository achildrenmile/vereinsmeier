using Microsoft.AspNetCore.DataProtection;
using MimeKit;
using Vereinsmeier.Api.CircularMails;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>Who receives a circular mail and what it says (UC-N-01).</summary>
public class CircularMailRuleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private static Member Person(string first, string email, Member? payer = null) =>
        new() { FirstName = first, LastName = "Beispiel", Email = email, Status = MemberStatus.Active, HouseholdHeadId = payer?.Id };

    private static AudienceResult Resolve(CircularMailKind kind, Member[] active, Member[]? chosen = null, params Member[] consents) =>
        CircularMailAudience.Resolve(kind, active, (chosen ?? active).Select(m => m.Id).ToHashSet(), consents.Select(m => m.Id).ToHashSet());

    private static string[] Addresses(AudienceResult r) => r.Mails.Select(m => m.Address).ToArray();

    [Fact]
    public void One_mail_per_address_and_the_household_is_reached_through_the_paying_member()
    {
        var anna = Person("Anna", "Familie@Example.org ");
        var bert = Person("Bert", "familie@example.org");
        var child = Person("Cara", "", anna);
        var dora = Person("Dora", "dora@example.org", anna);
        var alone = Person("Emil", "");
        var broken = Person("Fritz", "fritz@");
        var injected = Person("Gerda", "gerda@example.org\r\nBcc: x@example.org");
        var r = Resolve(CircularMailKind.Information, [anna, bert, child, dora, alone, broken, injected]);

        Assert.Equal(["familie@example.org", "dora@example.org"], Addresses(r));
        Assert.Equal(["Anna", "Bert", "Cara"], r.Mails[0].Members.Select(m => m.FirstName));
        Assert.Equal((4, 0), (r.Persons, r.LeftOut));
        Assert.Equal([("Emil", CircularMailAudience.NoAddress), ("Fritz", CircularMailAudience.InvalidAddress), ("Gerda", CircularMailAudience.InvalidAddress)],
            r.Unreachable.Select(u => (u.Member.FirstName, u.Reason)));

        // Only the child is chosen: the mail goes to the paying member, for the child.
        r = Resolve(CircularMailKind.Information, [anna, bert, child], [child]);
        Assert.Equal(["Cara"], Assert.Single(r.Mails).Members.Select(m => m.FirstName));
        // The paying member has left: nobody to reach the child through.
        Assert.Equal("Cara", Assert.Single(Resolve(CircularMailKind.Information, [child]).Unreachable).Member.FirstName);
    }

    [Fact]
    public void Switched_off_information_is_counted_and_not_sent()
    {
        var anna = Person("Anna", "anna@example.org");
        var child = Person("Cara", "", anna);
        var bert = Person("Bert", "bert@example.org");
        bert.InformationMailsOffAt = Now;
        var r = Resolve(CircularMailKind.Information, [anna, child, bert]);
        Assert.Equal(["anna@example.org"], Addresses(r));
        Assert.Equal(1, r.LeftOut);

        // The paying member does not want such mails, also not those for others.
        anna.InformationMailsOffAt = Now;
        r = Resolve(CircularMailKind.Information, [anna, child, bert]);
        Assert.Empty(r.Mails);
        Assert.Equal(3, r.LeftOut);
    }

    [Fact]
    public void Advertising_needs_the_consent_of_everybody_who_reads_the_address()
    {
        var anna = Person("Anna", "familie@example.org");
        var bert = Person("Bert", "familie@example.org");
        var child = Person("Cara", "", anna);
        var dora = Person("Dora", "dora@example.org");
        Member[] all = [anna, bert, child, dora];

        Assert.Empty(Resolve(CircularMailKind.Advertising, all).Mails);
        Assert.Equal(["dora@example.org"], Addresses(Resolve(CircularMailKind.Advertising, all, null, anna, dora)));
        var r = Resolve(CircularMailKind.Advertising, all, null, anna, bert, dora);
        Assert.Equal(["familie@example.org", "dora@example.org"], Addresses(r));
        Assert.Equal((3, 1), (r.Persons, r.LeftOut)); // Cara did not consent herself
        // The consent of the child is not enough for the mailbox of the parents.
        Assert.Empty(Resolve(CircularMailKind.Advertising, all, [child], child).Mails);
        // Advertising has its own switch: switched-off information does not change the consent.
        dora.InformationMailsOffAt = Now;
        Assert.Single(Resolve(CircularMailKind.Advertising, all, [dora], dora).Mails);
    }

    [Fact]
    public void Text_names_the_club_and_the_links_and_escapes_everything_in_the_html_part()
    {
        var club = new ClubOptions { Name = "Musterverein" };
        var c = new CircularMail { Subject = "Neues von {verein}", Body = "Hallo {vorname},\n<script>alert(1)</script> & mehr" };
        var text = CircularMailText.Body(c, ["Anna", "Bert\r\nBcc: x", "Cara"], club, "antwort@example.org", "https://app.example.org/mein-bereich", "https://app.example.org/abmelden#abc");
        Assert.StartsWith("Hallo Anna, Bert Bcc: x und Cara,", text);
        foreach (var part in new[] { "als Mitglied von Musterverein", "antwort@example.org", "https://app.example.org/mein-bereich", "https://app.example.org/abmelden#abc", "Generalversammlung" })
            Assert.Contains(part, text);
        var html = MailHtml.Render("Neues", text, club, null);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);

        c.Kind = CircularMailKind.Advertising;
        Assert.StartsWith("Werbung von Musterverein\n", CircularMailText.Body(c, ["Anna"], club, "a@example.org", "https://x", "https://y"));
        Assert.Equal("Neues von Musterverein", CircularMailText.Subject(c.Subject, club));
    }

    [Theory]
    [InlineData("Hallo {vorname}", "")]
    [InlineData("Hallo {Vorname} {vorname }", "{Vorname},{vorname }")]
    [InlineData("{iban} {iban}", "{iban}")]
    public void Unknown_placeholders_are_found_however_they_are_written(string text, string unknown) =>
        Assert.Equal(unknown, string.Join(',', CircularMailText.Unknown(text, CircularMailText.BodyPlaceholders)));

    [Theory]
    [InlineData("Einladung.pdf", "application/pdf", "Einladung.pdf")]
    [InlineData("../../etc/rechnung.exe", "application/pdf", "rechnung.pdf")]
    [InlineData("C:\\temp\\bild.PNG", "image/png", "bild.png")]
    [InlineData("a\r\nBcc: x\".pdf", "application/pdf", "a Bcc_ x_.pdf")]
    [InlineData("gpj.\u202Efdp", "image/jpeg", "gpj.jpg")]
    [InlineData(null, "image/jpeg", "Anhang.jpg")]
    public void File_names_are_harmless_and_fit_the_content(string? name, string type, string expected) =>
        Assert.Equal(expected, CircularMailText.FileName(name, type));

    [Fact]
    public void Links_carry_kind_and_members_and_cannot_be_forged()
    {
        var links = new MailPreferenceLinks(new EphemeralDataProtectionProvider());
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        var token = links.Create(CircularMailKind.Advertising, ids);
        var read = links.Read(token)!.Value;
        Assert.Equal(CircularMailKind.Advertising, read.Kind);
        Assert.Equal(ids, read.MemberIds);
        Assert.DoesNotContain('=', token);
        foreach (var bad in new[] { null, "", "x", "ä", token[..^2], "A" + token[1..] + "A", new string('a', 5000) }) Assert.Null(links.Read(bad));
        Assert.Null(new MailPreferenceLinks(new EphemeralDataProtectionProvider()).Read(token));
    }

    [Fact]
    public void Sender_is_the_club_and_answers_go_to_the_reply_address()
    {
        var mail = OutboxMailSender.Compose("anna@example.org", "Neues\r\nBcc: x@example.org", "Text", Now, new MailOptions { FromAddress = "app@example.org" });
        mail.ReplyTo = "praesidium@example.org";
        var msg = MailOutbox.Build(mail, new MailOptions { FromAddress = "app@example.org" }, new ClubOptions { Name = "Musterverein" },
            [new OutboxAttachment { Name = "plan.pdf", ContentType = "application/pdf", Content = "%PDF-1.4"u8.ToArray() }]);
        Assert.Equal(("Musterverein", "app@example.org"), (msg.From.Mailboxes.Single().Name, msg.From.Mailboxes.Single().Address));
        Assert.Equal("praesidium@example.org", msg.ReplyTo.Mailboxes.Single().Address);
        Assert.Equal("anna@example.org", Assert.Single(msg.To.Mailboxes).Address);
        Assert.Equal("plan.pdf", Assert.IsType<MimePart>(Assert.Single(msg.Attachments), exactMatch: false).FileName);
        using var ms = new MemoryStream();
        msg.WriteTo(ms);
        ms.Position = 0;
        Assert.Empty(MimeMessage.Load(ms).Bcc);
    }
}
