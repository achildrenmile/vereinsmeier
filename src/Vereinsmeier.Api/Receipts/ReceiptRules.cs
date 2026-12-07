using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Vereinsmeier.Api.Fees;

namespace Vereinsmeier.Api.Receipts;

public sealed record Suggestion(DateOnly? Date, decimal? Amount, string? Supplier);

public static partial class ReceiptRules
{
    public static readonly string[] AllowedContentTypes =
        ["image/jpeg", "image/png", "image/heic", "image/heif", "application/pdf"];

    public static bool IsAllowed(string contentType, string fileName)
    {
        if (AllowedContentTypes.Contains(contentType.ToLowerInvariant())) return true;
        // Phones sometimes send HEIC as application/octet-stream.
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".heic" or ".heif" or ".pdf";
    }

    /// <summary>Sender whitelist; comparison ignores case. "*@domain" allows a whole domain.</summary>
    public static bool IsWhitelisted(string? sender, IEnumerable<string> whitelist)
    {
        if (string.IsNullOrWhiteSpace(sender)) return false;
        var s = sender.Trim().ToLowerInvariant();
        foreach (var raw in whitelist)
        {
            var w = raw.Trim().ToLowerInvariant();
            if (w.Length == 0) continue;
            if (w.StartsWith("*@") ? s.EndsWith(w[1..]) : s == w) return true;
        }
        return false;
    }

    /// <summary>
    /// Reads a hint from the mail subject or upload note, e.g. "Baumarkt 12,90" or "12.90 EUR Kabel 3.12.".
    /// Amount: last number with two decimals; date: d.m. or d.m.yyyy; supplier: remaining words.
    /// </summary>
    public static Suggestion FromText(string? text, DateOnly received)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(null, null, null);
        var rest = text;

        DateOnly? date = null;
        var dm = DateRegex().Match(rest);
        if (dm.Success)
        {
            var day = int.Parse(dm.Groups["d"].Value, CultureInfo.InvariantCulture);
            var month = int.Parse(dm.Groups["m"].Value, CultureInfo.InvariantCulture);
            var year = dm.Groups["y"].Success ? int.Parse(dm.Groups["y"].Value, CultureInfo.InvariantCulture) : received.Year;
            if (year < 100) year += 2000;
            if (month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month))
            {
                var d = new DateOnly(year, month, day);
                if (!dm.Groups["y"].Success && d > received) d = d.AddYears(-1);
                date = d;
                rest = rest.Remove(dm.Index, dm.Length);
            }
        }

        decimal? amount = null;
        var am = AmountRegex().Matches(rest).LastOrDefault();
        if (am is not null)
        {
            var raw = am.Groups["v"].Value;
            // "1.234,50" and "12,90" use a decimal comma; "12.90" a decimal point.
            var normalized = raw.Contains(',') ? raw.Replace(".", "").Replace(',', '.') : raw;
            if (decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var v))
            {
                amount = v;
                rest = rest.Remove(am.Index, am.Length);
            }
        }

        var supplier = NoiseRegex().Replace(rest, " ");
        supplier = Regex.Replace(supplier, @"\s+", " ").Trim(' ', '-', ',', ':');
        return new(date, amount, supplier.Length > 0 ? supplier : null);
    }

    /// <summary>Unique debit with the same amount within 10 days of the receipt date.</summary>
    public static BankTransaction? MatchBankLine(IEnumerable<BankTransaction> debits, DateOnly? date, decimal? amount)
    {
        if (amount is null) return null;
        var candidates = debits.Where(t => t.Amount == -amount.Value
            && (date is null || Math.Abs(t.BookingDate.DayNumber - date.Value.DayNumber) <= 10)).ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>Filing name: YYYY/YYYY-MM-DD_supplier_12-90.ext (ASCII, safe for any file system).</summary>
    public static string FiledName(DateOnly date, string supplier, decimal amount, string originalFileName)
    {
        var ext = Path.GetExtension(originalFileName).ToLowerInvariant();
        if (ext.Length is 0 or > 6) ext = ".bin";
        var slug = Slug(supplier);
        var a = amount.ToString("0.00", CultureInfo.InvariantCulture).Replace('.', '-');
        return $"{date:yyyy}/{date:yyyy-MM-dd}_{slug}_{a}{ext}";
    }

    public static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("Ä", "Ae").Replace("Ö", "Oe").Replace("Ü", "Ue").Replace("ß", "ss")
                     .Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > 40) slug = slug[..40].Trim('-');
        return slug.Length == 0 ? "beleg" : slug;
    }

    [GeneratedRegex(@"(?<!\d)(?<d>\d{1,2})\.(?<m>\d{1,2})\.(?<y>\d{2,4})?(?![\d,])")]
    private static partial Regex DateRegex();

    [GeneratedRegex(@"(?<!\d)(?<v>\d{1,3}(?:\.\d{3})*,\d{2}|\d+[.,]\d{2})(?!\d)\s*(?:€|eur|euro)?", RegexOptions.IgnoreCase)]
    private static partial Regex AmountRegex();

    [GeneratedRegex(@"(?i)\b(fwd?|wg|aw|re|beleg|rechnung|eur|euro)\b:?|€")]
    private static partial Regex NoiseRegex();
}
