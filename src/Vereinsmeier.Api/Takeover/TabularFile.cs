using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Takeover;

/// <param name="Sheet">Excel: name of the worksheet; null: the first visible one.</param>
/// <param name="HeaderRow">1-based row with the column names; 0: there is none; null: detect.</param>
/// <param name="Delimiter">CSV: null: detect.</param>
/// <param name="Encoding">CSV: null: detect.</param>
public sealed record TabularOptions(string? Sheet = null, int? HeaderRow = null, string? Delimiter = null, string? Encoding = null);

/// <param name="Line">Row number in the file, for messages.</param>
public sealed record TabularRow(int Line, IReadOnlyList<string> Cells)
{
    public string this[int column] => column < Cells.Count ? Cells[column] : "";
}

/// <param name="Options">The options with everything that was detected filled in.</param>
public sealed record TabularContent(string Format, IReadOnlyList<string> Sheets, TabularOptions Options,
    IReadOnlyList<string> Headers, IReadOnlyList<TabularRow> Rows, IReadOnlyList<string> Notes);

/// <summary>
/// Reads a CSV or XLSX file into plain texts. The type comes from the content. Formulas are never evaluated and links
/// to other files never followed; sizes are limited before anything is unpacked into memory.
/// </summary>
public static partial class TabularFile
{
    public const int MaxBytes = 5 * 1024 * 1024;
    public const long MaxUnpackedBytes = 25 * 1024 * 1024;
    public const int MaxEntries = 500;
    public const int MaxRows = 2000;
    public const int MaxColumns = 100;
    public const int MaxCellLength = 500;
    /// <summary>Real workbooks stay far below. The XLSX library reads nested elements recursively: a stack overflow would end the whole app.</summary>
    private const int MaxXmlDepth = 200;

    private const string TooManyRows = "Die Datei hat zu viele Zeilen (höchstens 2000).";
    private const string Unreadable = "Die Excel-Datei konnte nicht gelesen werden. Bitte speichere sie neu als .xlsx oder als CSV.";

    static TabularFile() => System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static TabularContent Read(byte[] data, TabularOptions options)
    {
        if (data.Length == 0) throw new DomainException("Die Datei ist leer.");
        if (data.Length > MaxBytes) throw new DomainException("Die Datei darf höchstens 5 MB groß sein.");
        var (format, sheets, used, raw, notes) = data.AsSpan().StartsWith("PK"u8) ? ReadXlsx(data, options)
            : data.AsSpan().StartsWith(new byte[] { 0xD0, 0xCF, 0x11, 0xE0 })
                ? throw new DomainException("Alte oder mit Kennwort geschützte Excel-Dateien werden nicht gelesen. Bitte speichere sie ohne Kennwort als .xlsx oder als CSV.")
            : ReadCsv(data, options);

        var rows = raw.Where(r => r.Cells.Any(c => c.Length > 0)).ToList();
        if (rows.Count == 0) throw new DomainException("Die Datei enthält keine Daten.");
        var headerRow = used.HeaderRow ?? (rows.FirstOrDefault(r => r.Cells.Count(c => c.Length > 0) >= 2) ?? rows[0]).Line;
        var header = rows.FirstOrDefault(r => r.Line == headerRow);
        if (headerRow != 0 && header is null) throw new DomainException($"Zeile {headerRow} ist leer und kann keine Überschriften enthalten.");
        var body = rows.Where(r => r.Line > headerRow).ToList();
        if (body.Count > MaxRows) throw new DomainException(TooManyRows);
        var width = rows.Where(r => r.Line >= headerRow).Max(r => r.Cells.Count);
        return new(format, sheets, used with { HeaderRow = headerRow }, Headers(header, width), body, notes);
    }

    /// <summary>Unique names; columns without one are called "Spalte n".</summary>
    private static List<string> Headers(TabularRow? header, int width)
    {
        var names = new List<string>();
        for (var i = 0; i < width; i++)
        {
            var name = header is null || header[i].Length == 0 ? $"Spalte {i + 1}" : header[i].ReplaceLineEndings(" ");
            if (name.Length > 100) name = name[..100];
            var unique = name;
            for (var n = 2; names.Contains(unique, StringComparer.OrdinalIgnoreCase); n++) unique = $"{name} ({n})";
            names.Add(unique);
        }
        return names;
    }

    private static string Cell(string? text)
    {
        var t = (text ?? "").Replace(' ', ' ').Trim();
        if (t.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))) t = new string(t.Where(c => !char.IsControl(c)).ToArray());
        return t.Length <= MaxCellLength ? t : t[..MaxCellLength];
    }

    private sealed record Raw(string Format, IReadOnlyList<string> Sheets, TabularOptions Options, List<TabularRow> Rows, List<string> Notes);

    private static void Deconstruct(this Raw r, out string format, out IReadOnlyList<string> sheets, out TabularOptions options, out List<TabularRow> rows, out List<string> notes) =>
        (format, sheets, options, rows, notes) = (r.Format, r.Sheets, r.Options, r.Rows, r.Notes);

    // CSV

    private static Raw ReadCsv(byte[] data, TabularOptions options)
    {
        var (text, encoding) = Decode(data, options.Encoding);
        if (text.Contains('\0')) throw new DomainException("Das ist keine CSV- oder Excel-Datei (.xlsx).");
        var delimiter = options.Delimiter ?? DetectDelimiter(text);
        var records = BankCsv.ReadRecords(text, BankCsv.Delimiter(delimiter));
        if (records.Count > MaxRows * 2) throw new DomainException(TooManyRows);
        if (records.Any(r => r.Count > MaxColumns)) throw new DomainException($"Die Datei hat zu viele Spalten (höchstens {MaxColumns}).");
        var rows = records.Select((r, i) => new TabularRow(i + 1, r.Select(Cell).ToList())).ToList();
        return new("csv", [], options with { Sheet = null, Delimiter = delimiter, Encoding = encoding }, rows, []);
    }

    private static (string Text, string Encoding) Decode(byte[] data, string? encoding)
    {
        foreach (var (bom, name) in new[] { (Encoding.UTF8, "utf-8"), (Encoding.Unicode, "utf-16"), (Encoding.BigEndianUnicode, "utf-16BE") })
            if (data.AsSpan().StartsWith(bom.Preamble)) return (bom.GetString(data.AsSpan(bom.Preamble.Length)), name);
        if (encoding is not null) return (BankCsv.GetEncoding(encoding).GetString(data), encoding);
        try { return (new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data), "utf-8"); }
        catch (DecoderFallbackException) { return (Encoding.GetEncoding(1252).GetString(data), "windows-1252"); }
    }

    /// <summary>The delimiter that splits the first records most evenly into the most columns.</summary>
    private static string DetectDelimiter(string text)
    {
        var head = text.Length > 50_000 ? text[..50_000] : text;
        return new[] { ";", ",", "tab", "|" }.Select(d =>
        {
            var counts = BankCsv.ReadRecords(head, BankCsv.Delimiter(d)).Take(30).Where(r => r.Any(c => c.Trim().Length > 0)).Select(r => r.Count).ToList();
            var common = counts.Count == 0 ? (Columns: 1, Share: 0d)
                : counts.GroupBy(c => c).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).Select(g => (Columns: g.Key, Share: (double)g.Count() / counts.Count)).First();
            return (Delimiter: d, Score: common.Columns == 1 ? 0 : common.Share * 100 + Math.Min(common.Columns, 50));
        }).MaxBy(x => x.Score).Delimiter;
    }

    // XLSX

    private static Raw ReadXlsx(byte[] data, TabularOptions options)
    {
        try
        {
            CheckArchive(data);
            using var stream = new MemoryStream(data, writable: false);
            using var doc = SpreadsheetDocument.Open(stream, false, new OpenSettings { AutoSave = false, MaxCharactersInPart = MaxUnpackedBytes });
            return ReadWorkbook(doc, options);
        }
        catch (Exception ex) when (ex is InvalidDataException or OpenXmlPackageException or FileFormatException or XmlException or FormatException
            or ArgumentException or InvalidOperationException or NotSupportedException or IOException or UriFormatException or NullReferenceException or KeyNotFoundException)
        {
            throw new DomainException(Unreadable);
        }
    }

    /// <summary>Unpacks every entry once and counts: the sizes written in the archive cannot be trusted.</summary>
    private static void CheckArchive(byte[] data)
    {
        using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
        if (zip.Entries.Count > MaxEntries) throw new DomainException(Unreadable);
        if (!zip.Entries.Any(e => e.FullName.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase)))
            throw new DomainException("Das ist keine CSV- oder Excel-Datei (.xlsx).");
        long total = 0;
        var buffer = new byte[81920];
        foreach (var entry in zip.Entries)
        {
            using var s = entry.Open();
            for (int read; (read = s.Read(buffer)) > 0;)
                if ((total += read) > MaxUnpackedBytes) throw new DomainException("Die Excel-Datei ist entpackt zu groß. Bitte speichere nur die Liste als CSV.");
        }
        foreach (var entry in zip.Entries) CheckDepth(entry);
    }

    /// <summary>Every entry, because the archive itself decides which name is a worksheet.</summary>
    private static void CheckDepth(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var reader = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        try
        {
            while (reader.Read())
                if (reader.Depth > MaxXmlDepth) throw new DomainException(Unreadable);
        }
        catch (XmlException)
        {
            // Not XML, such as a picture, or damaged: the library cannot read further than this either.
        }
    }

    private static Raw ReadWorkbook(SpreadsheetDocument doc, TabularOptions options)
    {
        var workbook = doc.WorkbookPart ?? throw new InvalidDataException();
        var sheets = workbook.Workbook!.Sheets!.Elements<Sheet>().Where(s => workbook.GetPartById(s.Id!.Value!) is WorksheetPart).ToList();
        var visible = sheets.Where(s => s.State is null || s.State.Value == SheetStateValues.Visible).ToList();
        if (visible.Count == 0) visible = sheets;
        var sheet = options.Sheet is null ? visible.FirstOrDefault() : sheets.FirstOrDefault(s => s.Name?.Value == options.Sheet);
        if (sheet is null) throw new DomainException(options.Sheet is null ? "Die Excel-Datei enthält kein Tabellenblatt." : $"Das Tabellenblatt „{options.Sheet}“ gibt es in dieser Datei nicht.");

        var strings = SharedStrings(workbook.SharedStringTablePart);
        var styles = ReadStyles(workbook.WorkbookStylesPart);
        var date1904 = workbook.Workbook.WorkbookProperties?.Date1904?.Value == true;
        var rows = new List<TabularRow>();
        int formulas = 0, external = 0, line = 0;
        var externalShared = new HashSet<uint>();

        using var reader = OpenXmlReader.Create((WorksheetPart)workbook.GetPartById(sheet.Id!.Value!));
        while (reader.Read())
        {
            if (reader.ElementType != typeof(Row) || !reader.IsStartElement) continue;
            var row = (Row)reader.LoadCurrentElement()!;
            line = row.RowIndex is { } index ? (int)index.Value : line + 1;
            var cells = new List<string>();
            var column = -1;
            foreach (var cell in row.Elements<Cell>())
            {
                column = cell.CellReference?.Value is { } reference ? ColumnIndex(reference) : column + 1;
                if (column is < 0 or >= MaxColumns) continue;
                string value;
                if (cell.CellFormula is { } formula)
                {
                    // Only the stored result counts. A result taken from another file is not used at all.
                    // Only the first cell of a shared formula has its text.
                    var foreign = ExternalReference().IsMatch(formula.Text) || (formula.Text.Length == 0 && formula.SharedIndex is { } shared && externalShared.Contains(shared.Value));
                    if (foreign && formula.SharedIndex is { } first) externalShared.Add(first.Value);
                    if (foreign) { external++; value = ""; }
                    else { formulas++; value = Text(cell, strings, styles, date1904); }
                }
                else value = Text(cell, strings, styles, date1904);
                while (cells.Count <= column) cells.Add("");
                cells[column] = Cell(value);
            }
            if (cells.All(c => c.Length == 0)) continue;
            rows.Add(new(line, cells));
            if (rows.Count > MaxRows * 2) throw new DomainException(TooManyRows);
        }

        var notes = new List<string>();
        if (formulas > 0) notes.Add($"{formulas} Zellen mit Formeln: verwendet wird das zuletzt gespeicherte Ergebnis.");
        if (external > 0) notes.Add($"{external} Zellen verweisen auf andere Dateien und bleiben leer.");
        return new("xlsx", visible.Select(s => s.Name?.Value ?? "").ToList(),
            options with { Sheet = sheet.Name?.Value, Delimiter = null, Encoding = null }, rows, notes);
    }

    private static List<string> SharedStrings(SharedStringTablePart? part)
    {
        var result = new List<string>();
        if (part is null) return result;
        using var reader = OpenXmlReader.Create(part);
        while (reader.Read())
            if (reader.ElementType == typeof(SharedStringItem) && reader.IsStartElement)
            {
                var item = (SharedStringItem)reader.LoadCurrentElement()!;
                // Without phonetic hints, which InnerText would include.
                // Shortened here already: many cells can refer to one very long text.
                result.Add(Cell(item.Text is { } t ? t.Text : string.Concat(item.Elements<Run>().Select(r => r.Text?.Text))));
            }
        return result;
    }

    /// <param name="Dates">Indexes of the cell styles that show a date.</param>
    /// <param name="Digits">Style index → least number of digits, e.g. 5 for "00000" (postal codes with a leading zero).</param>
    private sealed record Styles(HashSet<uint> Dates, Dictionary<uint, int> Digits);

    private static string Text(Cell cell, List<string> strings, Styles styles, bool date1904)
    {
        var raw = cell.CellValue?.Text ?? "";
        var type = cell.DataType?.Value;
        if (type == CellValues.SharedString) return int.TryParse(raw, out var i) && i >= 0 && i < strings.Count ? strings[i] : "";
        if (type == CellValues.InlineString)
            return cell.InlineString is { } s ? s.Text?.Text ?? string.Concat(s.Elements<Run>().Select(r => r.Text?.Text)) : "";
        if (type == CellValues.Boolean) return raw == "1" ? "ja" : "nein";
        if (type == CellValues.Error) return "";
        if (type == CellValues.String || type == CellValues.Date) return raw;
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return raw;
        if (cell.StyleIndex is { } style && styles.Dates.Contains(style.Value) && SerialDate(number, date1904) is { } date) return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // Long numbers such as phone numbers are stored like 4.36601234567E11.
        if (Math.Abs(number) >= 1e15 || Math.Floor(number) != number) return raw;
        var digits = cell.StyleIndex is { } index && number >= 0 ? styles.Digits.GetValueOrDefault(index.Value) : 0;
        return number.ToString("0", CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    /// <summary>Excel counts days from 1900 (with a 29 Feb 1900 that never existed) or from 1904.</summary>
    public static DateOnly? SerialDate(double serial, bool date1904 = false)
    {
        var days = (int)Math.Floor(serial);
        if (days is < 1 or > 2_958_465) return null;
        return date1904 ? new DateOnly(1904, 1, 1).AddDays(days) : new DateOnly(1899, 12, 31).AddDays(days > 59 ? days - 1 : days);
    }

    private static Styles ReadStyles(WorkbookStylesPart? part)
    {
        var result = new Styles([], []);
        if (part?.Stylesheet is not { CellFormats: { } formats } sheet) return result;
        var custom = (sheet.NumberingFormats?.Elements<NumberingFormat>() ?? [])
            .Where(f => f.NumberFormatId is not null).GroupBy(f => f.NumberFormatId!.Value).ToDictionary(g => g.Key, g => g.First().FormatCode?.Value ?? "");
        uint index = 0;
        foreach (var format in formats.Elements<CellFormat>())
        {
            var id = format.NumberFormatId?.Value ?? 0;
            if (custom.TryGetValue(id, out var code) ? IsDateFormat(code) : id is >= 14 and <= 17 or 22 or (>= 27 and <= 36) or (>= 50 and <= 58)) result.Dates.Add(index);
            else if (code is not null && MinDigits(code) is > 1 and <= 15 and var digits) result.Digits.Add(index, digits);
            index++;
        }
        return result;
    }

    [GeneratedRegex("""
        "[^"]*"|\\.|\[[^\]]*\]|_.|\*.
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex FormatLiterals();

    /// <summary>"[1]Tabelle1!A1" or "'[Alt.xlsx]Blatt 1'!A1", but not "Tabelle1[Ort]", which is a column of a table in the same file.</summary>
    [GeneratedRegex(@"'[^']*\[[^\[\]]+\](?:[^']|'')*'!|(?<![\p{L}\p{N}_.\]])\[[^\[\]]+\][^\[\]!,;()+*/&=<>]*!")]
    private static partial Regex ExternalReference();

    /// <summary>Number of digits of a format with nothing but zeros, e.g. "00000" or "0000\ 0000000"; else 0.</summary>
    private static int MinDigits(string code)
    {
        var digits = new string(FormatLiterals().Replace(code, "").Where(c => c is not (' ' or '/' or '-' or '(' or ')')).ToArray());
        return digits.All(c => c == '0') ? digits.Length : 0;
    }

    private static bool IsDateFormat(string code) => FormatLiterals().Replace(code, "").AsSpan().IndexOfAny("dDyY") >= 0;

    /// <summary>"AB12" → 27; -1 if it is not a cell reference.</summary>
    private static int ColumnIndex(string reference)
    {
        var n = 0;
        foreach (var c in reference)
        {
            if (!char.IsAsciiLetterUpper(c)) break;
            n = n * 26 + (c - 'A' + 1);
            if (n > 20_000) return MaxColumns;
        }
        return n - 1;
    }
}
