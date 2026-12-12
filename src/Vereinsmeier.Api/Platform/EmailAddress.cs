using System.Text.RegularExpressions;
using MimeKit;

namespace Vereinsmeier.Api.Platform;

/// <summary>The one rule for mail addresses that are entered, imported or changed.</summary>
public static partial class EmailAddress
{
    public const int MaxLength = 254;

    [GeneratedRegex(@"^[^\s@<>()\[\],;:\\""]+@[^\s@<>()\[\],;:\\""]+\.[^\s@<>()\[\],;:\\"".]{2,}$")]
    private static partial Regex Format();

    /// <summary>The plain address in lower case, or null if it is not valid.</summary>
    public static string? Normalize(string? value)
    {
        if (value?.Trim().ToLowerInvariant() is not { Length: > 0 and <= MaxLength } v || v.Any(char.IsControl)) return null;
        // The mail queue parses with MimeKit; what it would change or reject is not a plain address.
        return Format().IsMatch(v) && MailboxAddress.TryParse(v, out var parsed) && parsed.Address == v ? v : null;
    }

    /// <summary>
    /// Key of the mailbox behind an address, for limits only: "name+anything@" arrives at "name@", and Gmail ignores dots.
    /// </summary>
    public static string Mailbox(string address)
    {
        var v = address.Trim().ToLowerInvariant();
        var at = v.LastIndexOf('@');
        if (at <= 0) return v;
        var (name, domain) = (v[..at], v[(at + 1)..]);
        if (name.IndexOf('+') is > 0 and var plus) name = name[..plus];
        if (domain is "gmail.com" or "googlemail.com") (name, domain) = (name.Replace(".", ""), "gmail.com");
        return name + "@" + domain;
    }
}
