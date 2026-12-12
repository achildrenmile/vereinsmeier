using System.Text.RegularExpressions;
using MimeKit;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public sealed record ProofInput(string? FileName, string? ContentBase64);

public sealed record HouseholdPersonInput(string? FirstName, string? LastName, DateOnly? BirthDate, string? Email, string? Phone, string? CallSign);

/// <summary>Body of the public form; the paper entry uses the same without challenge and nonce.</summary>
public sealed record ApplicationForm(
    string? FirstName, string? LastName, string? Email, string? Phone, string? CallSign, DateOnly? BirthDate,
    string? Street, string? PostalCode, string? City, string? FeeCategory, ProofInput? Proof, List<HouseholdPersonInput?>? Household,
    bool Course, string? GuardianName, string? GuardianEmail, bool StatutesAccepted, bool PrivacyAccepted, bool PhotoConsent,
    string? TextVersion, string? Challenge = null, long? Nonce = null, string? Website = null, int? PrivacyInformation = null);

public sealed record ProofFile(byte[] Content, string ContentType)
{
    public string Extension => ContentType switch { "application/pdf" => ".pdf", "image/jpeg" => ".jpg", _ => ".png" };
}

/// <summary>A validated form: the unsaved application and the decoded proof.</summary>
public sealed record ApplicationDraft(MembershipApplication Application, ProofFile? Proof);

/// <summary>Validation of the application form. Reports every problem at once, in German.</summary>
public static partial class ApplicationRules
{
    public const string FamilyCategory = "family";
    public const int AdultAge = 18;
    public const string FormChanged = "Das Formular wurde inzwischen geändert. Bitte lade die Seite neu und fülle es noch einmal aus.";
    public const int MaxHousehold = 12;
    public const int MaxProofBytes = 5 * 1024 * 1024;
    /// <summary>Request limit: the proof as Base64 (4/3) plus the other fields.</summary>
    public const long MaxRequestBytes = 8 * 1024 * 1024;

    // Names end up in mails to third parties (guardian): no web addresses or markup.
    [GeneratedRegex(@"^(?!.*\.\p{L}{2})[\p{L}\p{M}][\p{L}\p{M} .,'’´`()\-]*$")]
    private static partial Regex NameFormat();

    [GeneratedRegex(@"^[^\s@<>()\[\],;:\\""]+@[^\s@<>()\[\],;:\\""]+\.[^\s@<>()\[\],;:\\"".]{2,}$")]
    private static partial Regex EmailFormat();

    [GeneratedRegex(@"^\+?[0-9 ()/.\-]+$")]
    private static partial Regex PhoneFormat();

    public static ApplicationDraft Validate(ApplicationForm f, ClubOptions club, DateOnly today, DateTimeOffset now, bool paper)
    {
        var o = club.Application;
        if (f.TextVersion != o.TextVersion)
            throw new DomainException(FormChanged);

        var errors = new List<string>();
        var app = new MembershipApplication
        {
            Paper = paper,
            SubmittedAt = now,
            FirstName = Name(f.FirstName, "Vorname", errors),
            LastName = Name(f.LastName, "Nachname", errors),
            Email = Email(f.Email, "E-Mail-Adresse", errors) ?? "",
            Phone = Phone(f.Phone, "Telefonnummer", errors) ?? "",
            CallSign = CallSign(f.CallSign, errors),
            Street = Text(f.Street, "Straße", 200, errors) ?? "",
            PostalCode = Text(f.PostalCode, "Postleitzahl", 10, errors) ?? "",
            City = Text(f.City, "Ort", 100, errors) ?? "",
        };
        if (app.Email == "" && string.IsNullOrWhiteSpace(f.Email)) errors.Add("E-Mail-Adresse fehlt.");
        if (app.Phone == "" && string.IsNullOrWhiteSpace(f.Phone)) errors.Add("Telefonnummer fehlt.");
        if (string.IsNullOrWhiteSpace(f.Street)) errors.Add("Straße fehlt.");
        if (string.IsNullOrWhiteSpace(f.PostalCode)) errors.Add("Postleitzahl fehlt.");
        if (string.IsNullOrWhiteSpace(f.City)) errors.Add("Ort fehlt.");
        var birth = BirthDate(f.BirthDate, "Geburtsdatum", today, errors);
        app.BirthDate = birth ?? default;

        var category = club.FeeCategories.FirstOrDefault(c => c.Key == f.FeeCategory);
        ProofFile? proof = null;
        if (category is null) errors.Add("Bitte wähle eine gültige Beitragskategorie.");
        else
        {
            app.FeeCategory = category.Key;
            if (category.MaxAge is { } max && birth is { } b && FeeRules.Age(b, today) > max)
                errors.Add($"Die Kategorie „{category.Label}“ gilt nur bis {max} Jahre.");
            // A proof sent for another category is not needed and therefore not kept.
            if (category.RequiresProof) proof = Proof(f.Proof, category, errors);
        }

        Household(f, app, today, errors);

        if (birth is { } bd && FeeRules.Age(bd, today) < AdultAge)
        {
            app.GuardianName = Name(f.GuardianName, "Name der erziehungsberechtigten Person", errors);
            app.GuardianEmail = Email(f.GuardianEmail, "E-Mail-Adresse der erziehungsberechtigten Person", errors);
            if (string.IsNullOrWhiteSpace(f.GuardianEmail)) errors.Add("E-Mail-Adresse der erziehungsberechtigten Person fehlt.");
            else if (app.GuardianEmail is not null && app.GuardianEmail == app.Email)
                errors.Add("Die erziehungsberechtigte Person braucht eine andere E-Mail-Adresse als du.");
        }

        if (f.Course)
        {
            if (club.Course is { } course)
            {
                app.CourseName = course.Name;
                app.CourseFee = course.Fee;
            }
            else errors.Add("Derzeit ist kein Kurs zur Anmeldung offen.");
        }

        if (!f.StatutesAccepted) errors.Add("Bitte bestätige die Anerkennung der Statuten.");
        if (!f.PrivacyAccepted) errors.Add("Bitte bestätige die Datenschutzinformation.");
        if (errors.Count > 0) throw new DomainException(string.Join(" ", errors));

        void Declare(DeclarationKind kind, string text) =>
            app.Declarations.Add(new Declaration { Kind = kind, Text = text, TextVersion = o.TextVersion, GivenAt = now });
        Declare(DeclarationKind.Statutes, o.StatutesText);
        Declare(DeclarationKind.Privacy, o.PrivacyText);
        // On paper nobody knows which published version the person had.
        if (!paper) app.Declarations[^1].PrivacyInformationNumber = f.PrivacyInformation;
        if (f.PhotoConsent) Declare(DeclarationKind.Photo, o.PhotoText);
        return new(app, proof);
    }

    private static void Household(ApplicationForm f, MembershipApplication app, DateOnly today, List<string> errors)
    {
        var persons = f.Household ?? [];
        if (f.FeeCategory != FamilyCategory)
        {
            if (persons.Count > 0) errors.Add("Weitere Personen sind nur in der Familienkategorie möglich.");
            return;
        }
        if (persons.Count == 0) errors.Add("Bitte gib mindestens eine weitere Person im Haushalt an.");
        if (persons.Count > MaxHousehold)
        {
            errors.Add($"Höchstens {MaxHousehold} weitere Personen sind möglich.");
            return;
        }
        for (var i = 0; i < persons.Count; i++)
        {
            var p = persons[i] ?? new(null, null, null, null, null, null);
            var own = new List<string>();
            app.Household.Add(new ApplicationPerson
            {
                FirstName = Name(p.FirstName, "Vorname", own),
                LastName = Name(p.LastName, "Nachname", own),
                BirthDate = BirthDate(p.BirthDate, "Geburtsdatum", today, own) ?? default,
                Email = Email(p.Email, "E-Mail-Adresse", own),
                Phone = Phone(p.Phone, "Telefonnummer", own),
                CallSign = CallSign(p.CallSign, own),
            });
            errors.AddRange(own.Select(e => $"Person {i + 2}: {e}"));
        }
    }

    /// <summary>Trimmed text or null; too long texts and control characters are errors.</summary>
    internal static string? Text(string? value, string label, int max, List<string> errors)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        if (v.Length > max) errors.Add($"{label}: höchstens {max} Zeichen.");
        else if (v.Any(char.IsControl)) errors.Add($"{label} enthält ungültige Zeichen.");
        else return v;
        return null;
    }

    internal static string Name(string? value, string label, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value)) errors.Add($"{label} fehlt.");
        else if (Text(value, label, 100, errors) is { } v)
        {
            if (NameFormat().IsMatch(v)) return v;
            errors.Add($"{label} enthält ungültige Zeichen.");
        }
        return "";
    }

    internal static string? Email(string? value, string label, List<string> errors)
    {
        if (Text(value, label, 254, errors)?.ToLowerInvariant() is not { } v) return null;
        // The mail queue parses with MimeKit; what it would change or reject is not a plain address.
        if (EmailFormat().IsMatch(v) && MailboxAddress.TryParse(v, out var parsed) && parsed.Address == v) return v;
        errors.Add($"{label} ist ungültig.");
        return null;
    }

    internal static string? Phone(string? value, string label, List<string> errors)
    {
        if (Text(value, label, 40, errors) is not { } v) return null;
        if (PhoneFormat().IsMatch(v) && v.Count(char.IsAsciiDigit) is >= 6 and <= 15) return v;
        errors.Add($"{label} ist ungültig.");
        return null;
    }

    internal static string? CallSign(string? value, List<string> errors) => Text(value, "Rufzeichen", 20, errors)?.ToUpperInvariant();

    internal static DateOnly? BirthDate(DateOnly? value, string label, DateOnly today, List<string> errors)
    {
        if (value is null) errors.Add($"{label} fehlt.");
        else if (value > today || value < today.AddYears(-120)) errors.Add($"{label} ist ungültig.");
        else return value;
        return null;
    }

    private static ProofFile? Proof(ProofInput? input, FeeCategoryOption category, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(input?.ContentBase64))
        {
            errors.Add($"Die Kategorie „{category.Label}“ braucht einen Nachweis (PDF, JPEG oder PNG).");
            return null;
        }
        var buffer = new byte[input.ContentBase64.Length / 4 * 3 + 3];
        if (!Convert.TryFromBase64String(input.ContentBase64, buffer, out var length) || length == 0)
            errors.Add("Der Nachweis konnte nicht gelesen werden.");
        else if (length > MaxProofBytes) errors.Add("Der Nachweis darf höchstens 5 MB groß sein.");
        else if (Sniff(buffer.AsSpan(0, length)) is { } type) return new(buffer[..length], type);
        else errors.Add("Der Nachweis muss eine PDF-, JPEG- oder PNG-Datei sein.");
        return null;
    }

    /// <summary>The type comes from the content, never from the file name or the client.</summary>
    public static string? Sniff(ReadOnlySpan<byte> b) =>
        b.StartsWith("%PDF-"u8) ? "application/pdf"
        : DocumentBranding.IsJpeg(b) ? "image/jpeg"
        : DocumentBranding.IsPng(b) ? "image/png"
        : null;
}
