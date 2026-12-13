using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.CircularMails;

/// <summary>
/// The link to switch mails off without login. It carries the kind of mail and the members, encrypted and signed, so it keeps
/// working after the recipient list was deleted and nothing has to be stored. It can only switch off, never on, and shows no data.
/// </summary>
public sealed class MailPreferenceLinks(IDataProtectionProvider protection)
{
    private readonly IDataProtector protector = protection.CreateProtector("Vereinsmeier.CircularMails.Preferences.v1");

    public string Create(CircularMailKind kind, IReadOnlyCollection<Guid> memberIds)
    {
        var data = new byte[1 + memberIds.Count * 16];
        data[0] = (byte)kind;
        foreach (var (i, id) in memberIds.Index()) id.TryWriteBytes(data.AsSpan(1 + i * 16));
        return Base64Url.EncodeToString(protector.Protect(data));
    }

    /// <summary>Null for anything that is not a link of this app.</summary>
    public (CircularMailKind Kind, List<Guid> MemberIds)? Read(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4000) return null;
        try
        {
            var data = protector.Unprotect(Base64Url.DecodeFromChars(token.Trim()));
            if (data.Length < 17 || (data.Length - 1) % 16 != 0 || !Enum.IsDefined((CircularMailKind)data[0])) return null;
            return ((CircularMailKind)data[0], data.Skip(1).Chunk(16).Select(b => new Guid(b)).ToList());
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>Placeholders and the fixed parts of a circular mail. The result is plain text; <see cref="MailHtml"/> escapes it for the HTML part.</summary>
public static partial class CircularMailText
{
    public const string StopPath = "/abmelden";
    public const string SettingsPath = "/mein-bereich";
    public const string TestLink = "[im Testversand ohne Funktion]";
    public static readonly string[] BodyPlaceholders = ["vorname", "verein"];
    /// <summary>No names in the subject: it stays in the mail log.</summary>
    public static readonly string[] SubjectPlaceholders = ["verein"];

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex Braces();

    /// <summary>Everything in braces that is no placeholder, also "{Vorname}" or "{ vorname }".</summary>
    public static List<string> Unknown(string text, IReadOnlyCollection<string> allowed) =>
        Braces().Matches(text).Select(m => m.Value).Where(v => !allowed.Contains(v[1..^1])).Distinct().ToList();

    public static string Subject(string template, ClubOptions club) =>
        OneLine(MailTemplate.Render(template, new Dictionary<string, string> { ["verein"] = club.Name }));

    /// <param name="settingsUrl">Page with the mail settings, with login.</param>
    /// <param name="stopLink">Link to switch such mails off without login.</param>
    public static string Body(CircularMail c, IReadOnlyCollection<string> firstNames, ClubOptions club, string replyTo, string settingsUrl, string stopLink)
    {
        var names = firstNames.Select(OneLine).Where(n => n != "").ToList();
        var name = names.Count < 2 ? string.Concat(names) : string.Join(", ", names.SkipLast(1)) + " und " + names[^1];
        var text = MailTemplate.Render(c.Body, new Dictionary<string, string> { ["vorname"] = name, ["verein"] = club.Name });
        return c.Kind == CircularMailKind.Advertising
            // § 6 ECG: advertising has to be recognisable as such.
            ? $"Werbung von {club.Name}\n\n{text}\n\n--\nDu bekommst diese Werbung von {club.Name}, weil du eingewilligt hast. Antworten gehen an {replyTo}.\n"
                + $"Einwilligung ohne Anmeldung widerrufen: {stopLink}\nEinstellungen für E-Mails (mit Anmeldung): {settingsUrl}"
            : $"{text}\n\n--\nDiese Vereinsinformation bekommst du als Mitglied von {club.Name}. Antworten gehen an {replyTo}.\n"
                + $"Vereinsinformationen ohne Anmeldung abbestellen: {stopLink}\nEinstellungen für E-Mails (mit Anmeldung): {settingsUrl}\n"
                + "Einladungen zur Generalversammlung, Beitragsvorschreibungen und andere notwendige Mitteilungen bekommst du auch nach dem Abbestellen.";
    }

    /// <summary>Control characters would end a mail header; invisible ones could disguise a file name.</summary>
    public static string OneLine(string s) =>
        string.Join(' ', new string(s.Select(c => IsHidden(c) ? ' ' : c).ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static bool IsHidden(char c) => char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format
        or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    /// <summary>The last part of the name, without characters that mean something to a mail program or file system, with the extension of the real type.</summary>
    public static string FileName(string? name, string contentType)
    {
        var last = OneLine((name ?? "").Replace('\\', '/').Split('/')[^1]);
        var clean = new StringBuilder();
        foreach (var ch in Path.GetFileNameWithoutExtension(last)) clean.Append("\"<>:|?*;%".Contains(ch) ? '_' : ch);
        var stem = clean.ToString().Trim(' ', '.');
        if (stem.Length > 100) stem = stem[..(char.IsHighSurrogate(stem[99]) ? 99 : 100)].TrimEnd();
        return (stem == "" ? "Anhang" : stem) + contentType switch { "application/pdf" => ".pdf", "image/png" => ".png", _ => ".jpg" };
    }
}
