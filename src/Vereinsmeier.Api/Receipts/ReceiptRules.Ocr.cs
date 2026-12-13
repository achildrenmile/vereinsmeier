using System.Globalization;
using System.Text.RegularExpressions;

namespace Vereinsmeier.Api.Receipts;

public static partial class ReceiptRules
{
    /// <summary>
    /// Reads date, total and supplier from the recognised text of an Austrian receipt.
    /// Amount: the largest amount on a total line ("SUMME", "Gesamt", "zu zahlen", …), else the largest amount on a
    /// line with "EUR"/"€"; tax, net, given and change lines never count. Date: dd.mm.yyyy (or dd.mm.yy, also with
    /// "/" or "-"), not in the future and at most two years old, preferring a line with "Datum". Supplier: the first
    /// line near the top that looks like a name rather than an address, number or document title.
    /// Each value is only a suggestion; a Kassier confirms.
    /// </summary>
    public static Suggestion FromOcrText(string? text, DateOnly received)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(null, null, null);
        var lines = text.Split('\n').Select(l => Regex.Replace(l, @"\s+", " ").Trim()).Where(l => l.Length > 0).ToList();
        return new(OcrDate(lines, received), OcrAmount(lines), OcrSupplier(lines));
    }

    private static decimal? OcrAmount(List<string> lines)
    {
        var totals = new List<decimal>();
        var withCurrency = new List<decimal>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (ExcludedAmountLineRegex().IsMatch(line)) continue;
            var amounts = OcrAmounts(line);
            if (TotalLineRegex().IsMatch(line))
            {
                // "SUMME" alone on a line, the amount on the next one.
                if (amounts.Count == 0 && i + 1 < lines.Count && !ExcludedAmountLineRegex().IsMatch(lines[i + 1]))
                    amounts = OcrAmounts(lines[i + 1]);
                if (amounts.Count > 0) totals.Add(amounts[^1]);
            }
            else if (CurrencyRegex().IsMatch(line) && amounts.Count > 0)
                withCurrency.Add(amounts[^1]);
        }
        var pick = totals.Count > 0 ? totals : withCurrency;
        return pick.Count > 0 ? pick.Max() : null;
    }

    private static List<decimal> OcrAmounts(string line)
    {
        var result = new List<decimal>();
        foreach (Match m in OcrAmountRegex().Matches(line))
        {
            var integer = m.Groups["i"].Value.Replace(".", "");
            if (decimal.TryParse($"{integer}.{m.Groups["d"].Value}", NumberStyles.Number, CultureInfo.InvariantCulture, out var v)
                && v is > 0 and < 1_000_000)
                result.Add(v);
        }
        return result;
    }

    private static DateOnly? OcrDate(List<string> lines, DateOnly received)
    {
        DateOnly? first = null;
        foreach (var line in lines)
        {
            foreach (Match m in OcrDateRegex().Matches(line))
            {
                var day = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
                var month = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
                var year = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
                if (year < 100) year += 2000;
                if (month is < 1 or > 12 || year < 1900 || day < 1 || day > DateTime.DaysInMonth(year, month)) continue;
                var d = new DateOnly(year, month, day);
                if (d > received || d < received.AddYears(-2)) continue;
                if (line.Contains("datum", StringComparison.OrdinalIgnoreCase)) return d;
                first ??= d;
            }
        }
        return first;
    }

    private static string? OcrSupplier(List<string> lines)
    {
        foreach (var raw in lines.Take(8))
        {
            var line = raw.Trim(' ', '*', '-', '=', '_', '.', ',', ':', '|', '#', '~');
            if (line.Length < 3) continue;
            var letters = line.Count(char.IsLetter);
            if (letters < 3 || letters < line.Length / 2) continue;
            if (SupplierNoiseRegex().IsMatch(line)) continue;
            return line.Length > 60 ? line[..60].Trim() : line;
        }
        return null;
    }

    // 12,90 / 12.90 / 1.234,50 / "12, 90" (OCR gap); not part of a date like 12.03.2026.
    [GeneratedRegex(@"(?<![0-9.,])(?<i>[0-9]{1,3}(?:\.[0-9]{3})+|[0-9]{1,6}) ?[,.] ?(?<d>[0-9]{2})(?![0-9]|[.,][0-9])")]
    private static partial Regex OcrAmountRegex();

    [GeneratedRegex(@"(?<![0-9])(?<d>[0-9]{1,2})[./-](?<m>[0-9]{1,2})[./-](?<y>[0-9]{4}|[0-9]{2})(?![0-9])")]
    private static partial Regex OcrDateRegex();

    [GeneratedRegex(@"(?i)\b(summe|gesamt\w*|total|zu ?zahlen|zahlbetrag|endbetrag|rechnungsbetrag|brutto)\b")]
    private static partial Regex TotalLineRegex();

    [GeneratedRegex(@"(?i)(netto|mwst|ust\b|u\.?st\.|steuer|\btax\b|r[üu]ckgeld|wechselgeld|gegeben|retour|zwischensumme|rabatt|ersparnis|pfand)")]
    private static partial Regex ExcludedAmountLineRegex();

    [GeneratedRegex(@"(?i)(€|\beur\b|\beuro\b)")]
    private static partial Regex CurrencyRegex();

    [GeneratedRegex(@"(?i)(rechnung|kassenbon|kassabon|\bbon\b|beleg|quittung|\buid\b|atu ?\d|\btel\b|telefon|\bfax\b|www\.|https?:|@|stra(ß|ss)e|str\.|gasse|platz\b|\bweg\b|\b\d{4} [a-zäöü]|datum|uhrzeit|filiale|kasse\b|willkommen|danke)")]
    private static partial Regex SupplierNoiseRegex();
}
