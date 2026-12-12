using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>Invented form data.</summary>
internal static class ApplicationForms
{
    public static readonly byte[] Pdf = "%PDF-1.4 invented proof"u8.ToArray();

    public static ApplicationForm Adult(string email = "mia@example.org") => new(
        "Mia", "Probemann", email, "+43 660 1234567", "oe8xyz", new DateOnly(1990, 5, 6),
        "Testgasse 7", "9999", "Musterdorf", "single", null, [], false, null, null, true, true, false, "1");

    public static ApplicationForm Minor() => Adult("kind@example.org") with
    {
        BirthDate = new DateOnly(2012, 3, 4), FeeCategory = "youth", GuardianName = "Vera Vormund", GuardianEmail = "vera@example.org",
    };

    public static ApplicationForm Student() => Adult("student@example.org") with { FeeCategory = "student", Proof = Proof(Pdf) };

    public static ApplicationForm Family() => Adult("familie@example.org") with
    {
        FeeCategory = "family",
        Household = [new("Tom", "Probemann", new DateOnly(2015, 7, 8), null, null, null), new("Eva", "Beispiel", new DateOnly(1991, 1, 2), "eva@example.org", "0660 7654321", "oe8abc")],
    };

    public static ProofInput Proof(byte[] content) => new("nachweis.pdf", Convert.ToBase64String(content));
}

public class ApplicationRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    private static readonly ClubOptions Club = new() { Course = new CourseOptions { Name = "Testkurs", Fee = 90m } };

    private static ApplicationDraft Validate(ApplicationForm f, ClubOptions? club = null) => ApplicationRules.Validate(f, club ?? Club, Today, Now, false);

    private static string Error(ApplicationForm f, ClubOptions? club = null) => Assert.Throws<DomainException>(() => Validate(f, club)).Message;

    [Fact]
    public void Valid_forms_are_normalised_and_keep_the_servers_declaration_texts()
    {
        var a = Validate(ApplicationForms.Adult(" Mia@Example.org ") with { Course = true, PhotoConsent = true }).Application;
        Assert.Equal(("mia@example.org", "OE8XYZ", "Testkurs", 90m), (a.Email, a.CallSign, a.CourseName, a.CourseFee));
        Assert.Equal([DeclarationKind.Statutes, DeclarationKind.Privacy, DeclarationKind.Photo], a.Declarations.Select(d => d.Kind));
        Assert.All(a.Declarations, d => Assert.Equal(("1", Now), (d.TextVersion, d.GivenAt)));
        Assert.Equal(Club.Application.StatutesText, a.Declarations[0].Text);

        Assert.Equal(2, Validate(ApplicationForms.Adult()).Application.Declarations.Count);
        Assert.Equal("vera@example.org", Validate(ApplicationForms.Minor()).Application.GuardianEmail);
        Assert.Equal(2, Validate(ApplicationForms.Family()).Application.Household.Count);
        Assert.Equal("application/pdf", Validate(ApplicationForms.Student()).Proof!.ContentType);
    }

    [Fact]
    public void Data_that_is_not_needed_is_not_kept()
    {
        var draft = Validate(ApplicationForms.Adult() with { Proof = ApplicationForms.Proof(ApplicationForms.Pdf), GuardianName = "Vera Vormund", GuardianEmail = "vera@example.org" });
        Assert.Null(draft.Proof);
        Assert.Null(draft.Application.GuardianName);
        Assert.Null(draft.Application.GuardianEmail);
    }

    [Fact]
    public void Missing_mandatory_fields_are_all_reported()
    {
        var e = Error(new ApplicationForm(null, " ", null, null, null, null, null, null, null, null, null, null, false, null, null, false, false, false, "1"));
        foreach (var part in new[] { "Vorname fehlt", "Nachname fehlt", "E-Mail-Adresse fehlt", "Telefonnummer fehlt", "Straße fehlt", "Postleitzahl fehlt",
            "Ort fehlt", "Geburtsdatum fehlt", "Beitragskategorie", "Statuten", "Datenschutz" })
            Assert.Contains(part, e);
    }

    [Fact]
    public void Implausible_values_are_rejected()
    {
        var f = ApplicationForms.Adult();
        Assert.Contains("neu", Error(f with { TextVersion = "0" }));
        Assert.Contains("höchstens 100", Error(f with { FirstName = new string('a', 101) }));
        Assert.Contains("höchstens 200", Error(f with { Street = new string('a', 201) }));
        Assert.Contains("ungültige Zeichen", Error(f with { City = "Dorf\nBcc: x" }));
        foreach (var name in new[] { "Gewinn unter https://spam.example", "spam.example", "<b>Mia</b>", "a@b" })
            Assert.Contains("Vorname enthält", Error(f with { FirstName = name }));
        foreach (var name in new[] { "Dr. Anna-Lena", "Zoë", "O'Neill", "Đorđe" })
            Validate(f with { FirstName = name });
        foreach (var email in new[] { "mia", "mia@example", "Mia <mia@example.org>", "a@example.org,b@example.org", "a b@example.org", "a@example..org" })
            Assert.Contains("E-Mail-Adresse ist ungültig", Error(f with { Email = email }));
        foreach (var phone in new[] { "12345", "keine", "+43 660 1234567 8901234567" })
            Assert.Contains("Telefonnummer ist ungültig", Error(f with { Phone = phone }));
        foreach (var birth in new[] { Today.AddDays(1), new DateOnly(1899, 1, 1) })
            Assert.Contains("Geburtsdatum ist ungültig", Error(f with { BirthDate = birth }));
        Assert.Contains("kein Kurs", Error(f with { Course = true }, new ClubOptions()));
    }

    [Fact]
    public void Category_rules()
    {
        Assert.Contains("gültige Beitragskategorie", Error(ApplicationForms.Adult() with { FeeCategory = "gratis" }));
        Assert.Contains("nur bis 17 Jahre", Error(ApplicationForms.Adult() with { FeeCategory = "youth" }));
        // 18th birthday today: no longer "under 18" and no guardian needed.
        Assert.Contains("nur bis 17 Jahre", Error(ApplicationForms.Minor() with { BirthDate = Today.AddYears(-18) }));
        Validate(ApplicationForms.Adult() with { BirthDate = Today.AddYears(-18) });
        Assert.Contains("erziehungsberechtigten", Error(ApplicationForms.Adult() with { BirthDate = Today.AddYears(-18).AddDays(1) }));

        var family = ApplicationForms.Family();
        Assert.Contains("mindestens eine weitere Person", Error(family with { Household = [] }));
        Assert.Contains("mindestens eine weitere Person", Error(family with { Household = null }));
        Assert.Contains("Person 2: Geburtsdatum fehlt", Error(family with { Household = [family.Household![0]! with { BirthDate = null }] }));
        Assert.Contains("Person 2: E-Mail-Adresse ist ungültig", Error(family with { Household = [family.Household![0]! with { Email = "x" }] }));
        Assert.Contains("Person 2: Vorname fehlt", Error(family with { Household = [null] }));
        Assert.Contains("nur in der Familienkategorie", Error(family with { FeeCategory = "single" }));
    }

    [Fact]
    public void Guardian_is_mandatory_under_18_with_an_own_address()
    {
        var e = Error(ApplicationForms.Minor() with { GuardianName = null, GuardianEmail = null });
        Assert.Contains("Name der erziehungsberechtigten Person fehlt", e);
        Assert.Contains("E-Mail-Adresse der erziehungsberechtigten Person fehlt", e);
        Assert.Contains("andere E-Mail-Adresse", Error(ApplicationForms.Minor() with { GuardianEmail = "KIND@example.org" }));
    }

    [Fact]
    public void Proof_is_checked_by_content_and_size()
    {
        var f = ApplicationForms.Student();
        Assert.Contains("braucht einen Nachweis", Error(f with { Proof = null }));
        Assert.Contains("nicht gelesen", Error(f with { Proof = new("a.pdf", "###") }));
        Assert.Contains("PDF-, JPEG- oder PNG", Error(f with { Proof = ApplicationForms.Proof("<html><script>"u8.ToArray()) }));

        byte[] Sized(int size) { var b = new byte[size]; ApplicationForms.Pdf.CopyTo(b, 0); return b; }
        Assert.Equal(ApplicationRules.MaxProofBytes, Validate(f with { Proof = ApplicationForms.Proof(Sized(ApplicationRules.MaxProofBytes)) }).Proof!.Content.Length);
        Assert.Contains("höchstens 5 MB", Error(f with { Proof = ApplicationForms.Proof(Sized(ApplicationRules.MaxProofBytes + 1)) }));

        Assert.Equal("image/jpeg", ApplicationRules.Sniff([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("image/png", ApplicationRules.Sniff([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]));
        Assert.Null(ApplicationRules.Sniff([]));
    }

    private static (ApplicationChallenge Challenge, FixedClock Clock) NewChallenge(int difficulty)
    {
        var clock = new FixedClock(Now);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Application:ChallengeDifficulty"] = $"{difficulty}" }).Build();
        return (new ApplicationChallenge(new EphemeralDataProtectionProvider(), clock, config), clock);
    }

    private static long Solve(ChallengeDto c, bool wrong = false)
    {
        // Independent of the server's bit count: compare the hash as written in the ADR.
        for (long n = 0; ; n++)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(c.Challenge + ":" + n));
            var bits = string.Concat(hash.Select(b => Convert.ToString(b, 2).PadLeft(8, '0')));
            if (bits.StartsWith(new string('0', c.Difficulty)) != wrong) return n;
        }
    }

    [Fact]
    public void Solved_challenge_is_accepted_once()
    {
        var (c, _) = NewChallenge(10);
        var issued = c.Issue();
        Assert.Equal(10, issued.Difficulty);
        var nonce = Solve(issued);
        c.Verify(issued.Challenge, nonce);
        var ticket = c.Verify(issued.Challenge, nonce); // checking does not use it up
        c.Consume(ticket);
        Assert.Throws<DomainException>(() => c.Verify(issued.Challenge, nonce));
        Assert.Throws<DomainException>(() => c.Consume(ticket));
    }

    [Fact]
    public void Wrong_nonce_foreign_or_expired_challenge_is_rejected()
    {
        var (c, clock) = NewChallenge(10);
        var issued = c.Issue();
        Assert.Throws<DomainException>(() => c.Verify(issued.Challenge, Solve(issued, wrong: true)));
        Assert.Throws<DomainException>(() => c.Verify(issued.Challenge, null));
        Assert.Throws<DomainException>(() => c.Verify(null, 1));
        Assert.Throws<DomainException>(() => c.Verify("made-up", 1));
        var foreign = NewChallenge(0).Challenge.Issue();
        Assert.Throws<DomainException>(() => c.Verify(foreign.Challenge, 0));

        var nonce = Solve(issued);
        clock.Now = Now.AddMinutes(29);
        c.Verify(issued.Challenge, nonce);
        clock.Now = Now.AddMinutes(30);
        Assert.Throws<DomainException>(() => c.Verify(issued.Challenge, nonce));
    }

    [Fact]
    public void Pdf_contains_all_data_without_a_signature_field()
    {
        var app = Validate(ApplicationForms.Family() with
        {
            BirthDate = new DateOnly(2010, 5, 6), GuardianName = "Vera Vormund", GuardianEmail = "vera@example.org", Course = true, PhotoConsent = true,
        }).Application;
        app.ConfirmedAt = Now.AddHours(1);
        app.GuardianConfirmedAt = Now.AddHours(2);

        var pdf = ApplicationPdf.Render(Club, app, app.Declarations);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        if (Environment.GetEnvironmentVariable("VM_DEBUG_PDF") is { } path) File.WriteAllBytes(path, pdf);

        var text = MigraDoc.DocumentObjectModel.IO.DdlWriter.WriteToString(ApplicationPdf.Build(Club, app, app.Declarations)).ReplaceLineEndings(" ");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
        foreach (var part in new[] { "Mia Probemann", "06.05.2010", "Testgasse 7, 9999 Musterdorf", "familie@example.org", "OE8XYZ", "Familie", "Testkurs", "Vera Vormund",
            "Tom Probemann", "08.07.2015", "eva@example.org", "Textversion 1", Club.Application.PrivacyText, "12.12.2026, 11:00", "12.12.2026, 12:00", "12.12.2026, 13:00" })
            Assert.Contains(part, text);
        Assert.DoesNotContain("Unterschrift", text);
    }

    [Fact]
    public void Suggested_bank_lines_need_the_reference_or_amount_and_name()
    {
        var a = new MembershipApplication { Status = ApplicationStatus.Accepted, LastName = "Probemann", Reference = "MV-A-2026-0007", MembershipFee = 30m };
        bool Suggested(decimal amount, string? name, string? text) =>
            ApplicationQueries.IsSuggested(a, new BankTransaction { Amount = amount, CounterpartyName = name, RemittanceInfo = text });
        Assert.True(Suggested(25m, null, "Beitrag MV-A-2026-0007"));
        Assert.True(Suggested(30m, "Mia Probemann", null));
        Assert.False(Suggested(25m, "Mia Probemann", null));
        Assert.False(Suggested(30m, "Jemand", null));
        a.Status = ApplicationStatus.Applied;
        Assert.False(Suggested(30m, "Mia Probemann", "MV-A-2026-0007"));
    }
}
