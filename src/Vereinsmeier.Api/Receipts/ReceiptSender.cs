using MimeKit;
using MimeKit.Cryptography;

namespace Vereinsmeier.Api.Receipts;

/// <summary>
/// Who a receipt mail is from. Everybody can write any address into "From"; only the own mail server knows whether the
/// sending domain confirmed it, and says so in the header "Authentication-Results" (RFC 8601).
/// </summary>
public static class ReceiptSender
{
    /// <summary>The address in "From" if there is exactly one; several would leave open which one counts.</summary>
    public static string? From(HeaderList headers)
    {
        var from = headers.Where(h => h.Id == HeaderId.From).ToList();
        if (from.Count != 1 || !InternetAddressList.TryParse(from[0].Value, out var list)) return null;
        var mailboxes = list.Mailboxes.Take(2).ToList();
        return mailboxes.Count == 1 && mailboxes[0].Address is { Length: <= 254 } address ? address.Trim().ToLowerInvariant() : null;
    }

    /// <summary>Vacation notices, bounces and the like (RFC 3834); answering them could start an endless exchange.</summary>
    public static bool IsAutomatic(HeaderList headers) =>
        headers["Auto-Submitted"]?.Trim() is { Length: > 0 } auto && !auto.StartsWith("no", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the own mail server confirmed the domain of the sender. Only its topmost header counts: a server adds its
    /// result above everything that came with the mail, so whatever is below may have been written by the sender.
    /// </summary>
    public static bool IsConfirmed(HeaderList headers, string from, string ownServer)
    {
        var domain = from[(from.LastIndexOf('@') + 1)..];
        foreach (var header in headers.Where(h => h.Id == HeaderId.AuthenticationResults))
        {
            if (!AuthenticationResults.TryParse(header.RawValue, out var parsed)) continue;
            if (!string.Equals(parsed.AuthenticationServiceIdentifier, ownServer.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            var dmarc = parsed.Results.Where(r => Is(r.Method, "dmarc")).ToList();
            if (dmarc.Count > 0) return dmarc.All(r => Is(r.Result, "pass") && Values(r, "header", "from").All(d => Is(d, domain)));
            return parsed.Results.Any(r => Is(r.Result, "pass")
                && ((Is(r.Method, "dkim") && Values(r, "header", "d").Any(d => Covers(d, domain)))
                    || (Is(r.Method, "spf") && Values(r, "smtp", "mailfrom").Any(m => Covers(m[(m.LastIndexOf('@') + 1)..], domain)))));
        }
        return false;
    }

    private static bool Is(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The same domain or a parent of it.</summary>
    private static bool Covers(string confirmed, string domain) =>
        confirmed.Contains('.') && (Is(confirmed, domain) || domain.EndsWith("." + confirmed, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> Values(AuthenticationMethodResult r, string type, string property) =>
        r.Properties.Where(p => Is(p.PropertyType, type) && Is(p.Property, property)).Select(p => p.Value.Trim('"'));
}
