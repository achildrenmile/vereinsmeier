using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

/// <summary>
/// Column mapping for a bank's CSV export (UC-F-02 fallback to CAMT.053). Configured per club in
/// <c>Club:BankCsvFormats</c>; the web app can also adjust a format ad hoc before an import.
/// A column is given by its header text (case-insensitive) or by its 1-based number ("3").
/// </summary>
public sealed class BankCsvFormat
{
    public string Name { get; set; } = "";
    /// <summary>Field delimiter: ";", ",", "|" or "tab".</summary>
    public string Delimiter { get; set; } = ";";
    /// <summary>"," (de-AT) or ".".</summary>
    public string DecimalSeparator { get; set; } = ",";
    /// <summary>.NET date format, e.g. "dd.MM.yyyy" or "yyyy-MM-dd".</summary>
    public string DateFormat { get; set; } = "dd.MM.yyyy";
    /// <summary>"windows-1252" (typical for Austrian banks), "utf-8", "iso-8859-1" or "iso-8859-15". A UTF-8 BOM always wins.</summary>
    public string Encoding { get; set; } = "windows-1252";
    public bool HasHeader { get; set; } = true;
    /// <summary>Lines before the header (or the first data line), e.g. account info at the top of the export.</summary>
    public int SkipLines { get; set; }

    public string DateColumn { get; set; } = "";
    public string AmountColumn { get; set; } = "";
    public string? CounterpartyNameColumn { get; set; }
    public string? IbanColumn { get; set; }
    /// <summary>One or more columns joined to the remittance text (e.g. payment reference plus purpose).</summary>
    public List<string> ReferenceColumns { get; set; } = [];
    /// <summary>Bank's unique transaction id. Without it a stable hash of the row is used.</summary>
    public string? TransactionIdColumn { get; set; }
    /// <summary>Optional debit/credit indicator column for exports with unsigned amounts.</summary>
    public string? DebitCreditColumn { get; set; }
    /// <summary>Comma-separated values of <see cref="DebitCreditColumn"/> that mark a debit.</summary>
    public string DebitMarkers { get; set; } = "S,D,Soll,DBIT,Lastschrift";

    /// <summary>Used when the club configures no formats.</summary>
    public static IReadOnlyList<BankCsvFormat> Defaults =>
    [
        new()
        {
            Name = "Standard (Semikolon, Windows-1252)",
            DateColumn = "Buchungsdatum", AmountColumn = "Betrag", CounterpartyNameColumn = "Name",
            IbanColumn = "IBAN", ReferenceColumns = ["Zahlungsreferenz", "Verwendungszweck"],
        },
        new()
        {
            Name = "Standard (Komma, UTF-8, ISO-Datum)",
            Delimiter = ",", DecimalSeparator = ".", DateFormat = "yyyy-MM-dd", Encoding = "utf-8",
            DateColumn = "Date", AmountColumn = "Amount", CounterpartyNameColumn = "Name",
            IbanColumn = "IBAN", ReferenceColumns = ["Reference"],
        },
    ];
}

public sealed record CsvRowError(int Line, string Message);

public sealed record BankCsvResult(
    IReadOnlyList<string> Headers,
    IReadOnlyList<IReadOnlyList<string>> Rows,
    List<BankTransaction> Transactions,
    List<CsvRowError> Errors);

/// <summary>Reads bank CSV exports with a configurable <see cref="BankCsvFormat"/>.</summary>
public static class BankCsv
{
    public const int MaxRows = 10_000;
    public const int MaxColumns = 500;

    static BankCsv() => System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static Encoding GetEncoding(string name)
    {
        try { return System.Text.Encoding.GetEncoding(string.IsNullOrWhiteSpace(name) ? "windows-1252" : name.Trim()); }
        catch (ArgumentException) { throw new DomainException($"Unbekannte Zeichenkodierung „{name}“."); }
    }

    public static char Delimiter(string d) => d switch
    {
        "tab" or "\\t" or "\t" => '\t',
        { Length: 1 } => d[0],
        _ => throw new DomainException("Trennzeichen muss ein Zeichen oder „tab“ sein."),
    };

    public static string Decode(byte[] data, BankCsvFormat f)
    {
        var bom = System.Text.Encoding.UTF8.GetPreamble();
        if (data.AsSpan().StartsWith(bom)) return System.Text.Encoding.UTF8.GetString(data, bom.Length, data.Length - bom.Length);
        return GetEncoding(f.Encoding).GetString(data);
    }

    /// <summary>
    /// Splits CSV text into records (RFC 4180 quoting, quoted delimiters and line breaks, CRLF or LF). Stops with a
    /// message at <see cref="MaxRows"/> (plus the lines that a format may skip) and <see cref="MaxColumns"/>.
    /// </summary>
    public static List<List<string>> ReadRecords(string text, char delimiter)
    {
        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var fieldStarted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else field.Append(c);
                continue;
            }
            if (c == '"' && field.Length == 0 && !fieldStarted) { quoted = true; fieldStarted = true; }
            else if (c == delimiter)
            {
                if (record.Count >= MaxColumns - 1) throw new DomainException($"Die Datei hat mehr als {MaxColumns} Spalten. Bitte Trennzeichen prüfen.");
                record.Add(field.ToString());
                field.Clear();
                fieldStarted = false;
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                record.Add(field.ToString());
                if (records.Count > MaxRows + 100) throw new DomainException($"Die Datei hat mehr als {MaxRows} Zeilen. Bitte aufteilen.");
                records.Add(record);
                record = [];
                field.Clear();
                fieldStarted = false;
            }
            else { field.Append(c); fieldStarted = true; }
        }
        if (field.Length > 0 || record.Count > 0 || fieldStarted)
        {
            record.Add(field.ToString());
            records.Add(record);
        }
        return records;
    }

    public static void Validate(BankCsvFormat f)
    {
        _ = Delimiter(f.Delimiter);
        _ = GetEncoding(f.Encoding);
        if (f.DecimalSeparator is not ("," or ".")) throw new DomainException("Dezimaltrennzeichen muss „,“ oder „.“ sein.");
        if (string.IsNullOrWhiteSpace(f.DateFormat)) throw new DomainException("Datumsformat fehlt.");
        if (string.IsNullOrWhiteSpace(f.DateColumn)) throw new DomainException("Spalte für das Datum fehlt.");
        if (string.IsNullOrWhiteSpace(f.AmountColumn)) throw new DomainException("Spalte für den Betrag fehlt.");
        if (f.SkipLines is < 0 or > 100) throw new DomainException("Zu überspringende Zeilen: 0 bis 100.");
    }

    public static BankCsvResult Parse(byte[] data, BankCsvFormat f)
    {
        Validate(f);
        var records = ReadRecords(Decode(data, f), Delimiter(f.Delimiter));
        var lineNo = f.SkipLines;
        var body = records.Skip(f.SkipLines).ToList();
        IReadOnlyList<string> headers = [];
        if (f.HasHeader && body.Count > 0)
        {
            headers = body[0].Select(h => h.Trim()).ToList();
            body.RemoveAt(0);
            lineNo++;
        }

        int? Col(string? spec, bool required, string label)
        {
            if (string.IsNullOrWhiteSpace(spec)) return null;
            spec = spec.Trim();
            if (int.TryParse(spec, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1) return n - 1;
            var idx = headers.ToList().FindIndex(h => string.Equals(h, spec, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) return idx;
            if (required || f.HasHeader) throw new DomainException($"Spalte „{spec}“ ({label}) nicht gefunden.");
            return null;
        }

        var date = Col(f.DateColumn, true, "Datum")!.Value;
        var amount = Col(f.AmountColumn, true, "Betrag")!.Value;
        var name = Col(f.CounterpartyNameColumn, false, "Name");
        var iban = Col(f.IbanColumn, false, "IBAN");
        var refs = f.ReferenceColumns.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => Col(r, false, "Verwendungszweck")!.Value).ToList();
        var txId = Col(f.TransactionIdColumn, false, "Transaktions-ID");
        var dc = Col(f.DebitCreditColumn, false, "Soll/Haben");
        var debitMarkers = f.DebitMarkers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var rows = new List<IReadOnlyList<string>>();
        var txs = new List<BankTransaction>();
        var errors = new List<CsvRowError>();
        var occurrences = new Dictionary<string, int>();
        foreach (var raw in body)
        {
            lineNo++;
            var row = raw.Select(v => v.Replace("\0", "").Trim()).ToList();
            if (row.All(string.IsNullOrEmpty)) continue;
            rows.Add(row);
            string? Get(int? i) => i is { } x && x < row.Count && row[x].Length > 0 ? row[x] : null;

            var dateText = Get(date);
            var amountText = Get(amount);
            if (dateText is null || !TryParseDate(dateText, f.DateFormat, out var booking))
            {
                errors.Add(new(lineNo, $"Datum „{dateText}“ passt nicht zum Format {f.DateFormat}."));
                continue;
            }
            if (amountText is null || !TryParseAmount(amountText, f.DecimalSeparator, out var value))
            {
                errors.Add(new(lineNo, $"Betrag „{amountText}“ ist keine Zahl."));
                continue;
            }
            if (Get(dc) is { } indicator)
            {
                value = Math.Abs(value);
                if (debitMarkers.Contains(indicator, StringComparer.OrdinalIgnoreCase)) value = -value;
            }

            if (!InputRules.IsYear(booking.Year))
            {
                errors.Add(new(lineNo, $"Datum „{dateText}“ liegt außerhalb des gültigen Bereichs."));
                continue;
            }
            if (Math.Abs(value) > InputRules.MaxAmount)
            {
                errors.Add(new(lineNo, $"Betrag „{amountText}“ ist zu hoch."));
                continue;
            }
            if (decimal.Round(value, 2) != value)
            {
                errors.Add(new(lineNo, $"Betrag „{amountText}“ hat mehr als zwei Nachkommastellen."));
                continue;
            }

            var remittance = string.Join(" ", refs.Select(i => Get(i)).Where(s => s is not null));
            var tx = new BankTransaction
            {
                BookingDate = booking,
                Amount = value,
                CounterpartyName = Get(name),
                CounterpartyIban = Get(iban)?.Replace(" ", "").ToUpperInvariant(),
                RemittanceInfo = remittance.Length == 0 ? null : remittance,
            };
            if (Get(txId) is { } bankId)
                tx.ExternalId = Camt053.ShortId(bankId);
            else
            {
                // Stable across re-imports of the same or an overlapping export. Identical rows in one file
                // (e.g. two equal cash deposits on one day) are told apart by their occurrence.
                var content = $"{booking:O}|{value.ToString(CultureInfo.InvariantCulture)}|{tx.CounterpartyName}|{tx.CounterpartyIban}|{tx.RemittanceInfo}|{string.Join('\u001f', row)}";
                var n = occurrences[content] = occurrences.GetValueOrDefault(content) + 1;
                tx.ExternalId = "csv:" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{content}|{n}")))[..32];
            }
            txs.Add(tx);
        }
        return new BankCsvResult(headers, rows, txs, errors);
    }

    public static bool TryParseDate(string s, string format, out DateOnly date)
    {
        s = s.Trim();
        if (DateOnly.TryParseExact(s, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return true;
        // Some banks append a time ("05.12.2026 00:00").
        var first = s.Split(' ', 2)[0];
        return DateOnly.TryParseExact(first, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    /// <summary>Parses "1.234,56", "-30,00", "+30,00", "30,00-", "EUR 30,00" or "30.00 €".</summary>
    public static bool TryParseAmount(string s, string decimalSeparator, out decimal amount)
    {
        amount = 0;
        var t = s.Replace("EUR", "", StringComparison.OrdinalIgnoreCase).Replace("€", "")
            .Replace(" ", "").Replace(" ", "").Replace(" ", "").Replace("'", "");
        if (t.Length == 0) return false;
        var negative = false;
        if (t.EndsWith('-')) { negative = true; t = t[..^1]; }
        else if (t.EndsWith('+')) t = t[..^1];
        if (t.StartsWith('-')) { negative = !negative; t = t[1..]; }
        else if (t.StartsWith('+')) t = t[1..];
        // Group separators only in proper thousands positions: "30.00" with "," as decimal separator is an error, not 3000.
        var g = Regex.Escape(decimalSeparator == "," ? "." : ",");
        var d = Regex.Escape(decimalSeparator);
        var m = Regex.Match(t, $@"^(?<int>\d{{1,3}}({g}\d{{3}})+|\d+)?({d}(?<frac>\d+))?$");
        if (!m.Success || (!m.Groups["int"].Success && !m.Groups["frac"].Success)) return false;
        var normalized = (m.Groups["int"].Success ? Regex.Replace(m.Groups["int"].Value, g, "") : "0")
            + (m.Groups["frac"].Success ? "." + m.Groups["frac"].Value : "");
        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount)) return false;
        if (negative) amount = -amount;
        return true;
    }
}
