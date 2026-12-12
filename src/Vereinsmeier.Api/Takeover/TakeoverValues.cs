using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MimeKit;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Takeover;

/// <summary>Cleans, compares and shows the values of staged rows. No database, no guessing: what is unclear is reported.</summary>
public static partial class TakeoverValues
{
    /// <summary>Fields that go to the member record, in the order of the web app. Each needs one valid value.</summary>
    public static readonly TakeoverField[] Decided =
    [
        TakeoverField.FirstName, TakeoverField.LastName, TakeoverField.Email, TakeoverField.Phone, TakeoverField.CallSign,
        TakeoverField.BirthDate, TakeoverField.Address, TakeoverField.EntryDate, TakeoverField.FeeCategory,
    ];

    /// <summary>Only shown to help with the decision.</summary>
    public static readonly TakeoverField[] Evidence =
    [
        TakeoverField.DisplayName, TakeoverField.Username, TakeoverField.Role, TakeoverField.RegisteredOn,
        TakeoverField.LastPaymentOn, TakeoverField.LastPaymentAmount,
    ];

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    public static Dictionary<TakeoverField, string> Read(string json) => JsonSerializer.Deserialize<Dictionary<TakeoverField, string>>(json, Json) ?? [];

    public static string Write(IReadOnlyDictionary<TakeoverField, string> data) =>
        JsonSerializer.Serialize(data.OrderBy(d => d.Key).ToDictionary(d => d.Key, d => d.Value), Json);

    public static string Hash(params string?[] parts) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', parts))));

    public static string Label(TakeoverField f) => f switch
    {
        TakeoverField.FirstName => "Vorname", TakeoverField.LastName => "Nachname", TakeoverField.Email => "E-Mail", TakeoverField.Phone => "Telefon",
        TakeoverField.CallSign => "Rufzeichen", TakeoverField.BirthDate => "Geburtsdatum", TakeoverField.Street => "Straße", TakeoverField.PostalCode => "PLZ",
        TakeoverField.City => "Ort", TakeoverField.EntryDate => "Eintrittsdatum", TakeoverField.FeeCategory => "Beitragskategorie",
        TakeoverField.DisplayName => "Anzeigename", TakeoverField.Username => "Login", TakeoverField.Role => "Rolle", TakeoverField.RegisteredOn => "Registriert am",
        TakeoverField.LastPaymentOn => "Letzte Zahlung", TakeoverField.LastPaymentAmount => "Betrag der letzten Zahlung", TakeoverField.Address => "Adresse",
        TakeoverField.FullNameFirstLast => "Name (Vorname Nachname)", TakeoverField.FullNameLastFirst => "Name (Nachname Vorname)",
        _ => f.ToString(),
    };

    /// <summary>
    /// Cleans one cell for a column mapping. A column can fill several fields (name, address). A value that does not fit
    /// the field is left out and described in <paramref name="problem"/>.
    /// </summary>
    public static Dictionary<TakeoverField, string> Clean(TakeoverField field, string raw, ClubOptions club, DateOnly today, out string? problem)
    {
        var v = Spaces().Replace(raw.Trim(), " ");
        problem = null;
        if (v.Length == 0) return [];
        switch (field)
        {
            case TakeoverField.Email:
                if (Email(v) is { } email) return One(email);
                problem = "ist keine gültige E-Mail-Adresse";
                return [];
            case TakeoverField.Phone:
                if (Phone(v) is { } phone) return One(phone);
                if (v.Count(char.IsAsciiDigit) is >= 6 and <= 15 && v.Length <= 40 && !v.Any(char.IsLetter)) return One(v);
                problem = "ist keine einzelne Telefonnummer";
                return [];
            case TakeoverField.CallSign:
                return One(Short(v.ToUpperInvariant(), 20));
            case TakeoverField.BirthDate or TakeoverField.EntryDate or TakeoverField.RegisteredOn or TakeoverField.LastPaymentOn:
                if (Date(v, today) is not { } date) problem = "ist kein vollständiges Datum";
                else if (date > today || date < today.AddYears(-120)) problem = "ist kein plausibles Datum";
                else return One(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                return [];
            case TakeoverField.LastPaymentAmount:
                if (BankCsv.TryParseAmount(v, ",", out var amount) || BankCsv.TryParseAmount(v, ".", out amount)) return One(amount.ToString("0.00", CultureInfo.InvariantCulture));
                problem = "ist kein Betrag";
                return [];
            case TakeoverField.FeeCategory:
                var category = club.FeeCategories.FirstOrDefault(c => string.Equals(c.Key, v, StringComparison.OrdinalIgnoreCase) || string.Equals(c.Label, v, StringComparison.OrdinalIgnoreCase));
                if (category is not null) return One(category.Key);
                problem = "ist keine Beitragskategorie aus den Einstellungen";
                return [];
            case TakeoverField.FullNameFirstLast or TakeoverField.FullNameLastFirst:
                return SplitName(v, lastFirst: field == TakeoverField.FullNameLastFirst);
            case TakeoverField.Address:
                var m = AddressFormat().Match(v);
                return m.Success
                    ? Filled((TakeoverField.Street, m.Groups[1].Value.Trim(' ', ',')), (TakeoverField.PostalCode, m.Groups[2].Value), (TakeoverField.City, m.Groups[3].Value.Trim()))
                    : Filled((TakeoverField.Street, Short(v, 200)));
            case TakeoverField.PostalCode:
                return One(Short(v, 10));
            case TakeoverField.Street:
                return One(Short(v, 200));
            default:
                return One(Short(v, 100));
        }
        Dictionary<TakeoverField, string> One(string value) => new() { [field] = value };
    }

    private static Dictionary<TakeoverField, string> Filled(params (TakeoverField Field, string Value)[] values) =>
        values.Where(x => x.Value.Length > 0).ToDictionary(x => x.Field, x => Short(x.Value, 200));

    private static string Short(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>"Muster, Anna" is always last name first; otherwise the order comes from the mapping.</summary>
    private static Dictionary<TakeoverField, string> SplitName(string v, bool lastFirst)
    {
        var comma = v.IndexOf(',');
        if (comma > 0) return Filled((TakeoverField.LastName, v[..comma].Trim()), (TakeoverField.FirstName, v[(comma + 1)..].Trim()));
        var at = lastFirst ? v.IndexOf(' ') : v.LastIndexOf(' ');
        if (at < 0) return Filled((TakeoverField.LastName, v));
        var (a, b) = (v[..at], v[(at + 1)..]);
        return lastFirst ? Filled((TakeoverField.LastName, a), (TakeoverField.FirstName, b)) : Filled((TakeoverField.FirstName, a), (TakeoverField.LastName, b));
    }

    public static string? Email(string v)
    {
        v = v.Trim().ToLowerInvariant();
        if (v.StartsWith("mailto:", StringComparison.Ordinal)) v = v[7..];
        return v.Length <= 254 && EmailFormat().IsMatch(v) && MailboxAddress.TryParse(v, out var parsed) && parsed.Address == v ? v : null;
    }

    /// <summary>E.164. National numbers are Austrian. Null if the number is not clear, e.g. without area code.</summary>
    public static string? Phone(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        var s = v.Trim().Replace("(0)", "");
        if (!PhoneFormat().IsMatch(s)) return null;
        var d = new string(s.Where(char.IsAsciiDigit).ToArray());
        string international;
        if (s.TrimStart(' ', '(').StartsWith('+')) international = d;
        else if (d.StartsWith("00", StringComparison.Ordinal)) international = d[2..];
        else if (d.StartsWith('0')) international = "43" + d[1..];
        // Excel drops a leading "+" or "0" of numbers.
        else if (AustrianWithoutPlus().IsMatch(d)) international = d;
        else if (MobileWithoutZero().IsMatch(d)) international = "43" + d;
        else return null;
        if (international.StartsWith("430", StringComparison.Ordinal)) international = "43" + international[3..];
        return international.Length is >= 8 and <= 15 && international[0] != '0' ? "+" + international : null;
    }

    /// <summary>The call sign without spaces and without additions such as "/P" or "OK/".</summary>
    public static string? CallSign(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        return v.ToUpperInvariant().Replace(" ", "").Replace('Ø', '0').Split('/').Where(p => CallSignFormat().IsMatch(p)).MaxBy(p => p.Length);
    }

    /// <summary>Call signs inside a login or display name such as "Anna OE8XYZ".</summary>
    public static IEnumerable<string> CallSignsIn(string? text) =>
        Words().Matches(text ?? "").Select(m => CallSign(m.Value)).OfType<string>().Where(c => c.Length >= 4);

    private static readonly string[] DateFormats =
        ["d.M.yyyy", "d. M. yyyy", "d.M.yy", "d/M/yyyy", "d-M-yyyy", "yyyy-M-d", "yyyy/M/d", "d. MMMM yyyy", "d.MMMM yyyy", "d MMMM yyyy", "d. MMM yyyy", "d-MMM-yyyy"];
    private static readonly CultureInfo[] DateCultures = [De, CultureInfo.GetCultureInfo("de-DE"), CultureInfo.InvariantCulture];

    /// <summary>German and ISO dates, and Excel day numbers (five digits; four would be a year). A year with two digits is the latest one that is not in the future.</summary>
    public static DateOnly? Date(string v, DateOnly today)
    {
        v = v.Trim();
        if (DayNumber().IsMatch(v)) return TabularFile.SerialDate(double.Parse(v, CultureInfo.InvariantCulture));
        var withoutTime = TimePart().Replace(v, "");
        foreach (var format in DateFormats)
            foreach (var culture in DateCultures)
            {
                if (!DateOnly.TryParseExact(withoutTime, format, culture, DateTimeStyles.None, out var d)) continue;
                if (format != "d.M.yy") return d;
                var century = today.Year / 100 * 100 + d.Year % 100;
                if (d.Day > DateTime.DaysInMonth(century, d.Month)) return null;
                var result = new DateOnly(century, d.Month, d.Day);
                return result > today ? result.AddYears(-100) : result;
            }
        return null;
    }

    public static DateOnly? StoredDate(string? v) =>
        DateOnly.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    // Address: one value "street\npostal code\ncity".

    public static string? Address(string? street, string? postalCode, string? city) =>
        string.IsNullOrWhiteSpace(street) && string.IsNullOrWhiteSpace(postalCode) && string.IsNullOrWhiteSpace(city) ? null
            : $"{street?.Trim()}\n{postalCode?.Trim()}\n{city?.Trim()}";

    public static (string? Street, string? PostalCode, string? City) AddressParts(string? address)
    {
        var p = (address ?? "").Split('\n');
        string? Part(int i) => i < p.Length && p[i].Trim().Length > 0 ? p[i].Trim() : null;
        return (Part(0), Part(1), Part(2));
    }

    /// <summary>Value of a decided or evidence field of one row.</summary>
    public static string? Get(IReadOnlyDictionary<TakeoverField, string> data, TakeoverField field) => field == TakeoverField.Address
        ? Address(data.GetValueOrDefault(TakeoverField.Street), data.GetValueOrDefault(TakeoverField.PostalCode), data.GetValueOrDefault(TakeoverField.City))
        : data.GetValueOrDefault(field);

    public static string Display(TakeoverField field, string value, ClubOptions club) => field switch
    {
        TakeoverField.Address when AddressParts(value) is var (street, postalCode, city) =>
            string.Join(", ", new[] { street, $"{postalCode} {city}".Trim() }.Where(s => !string.IsNullOrEmpty(s))),
        TakeoverField.BirthDate or TakeoverField.EntryDate or TakeoverField.RegisteredOn or TakeoverField.LastPaymentOn when StoredDate(value) is { } d => d.ToString("dd.MM.yyyy", De),
        TakeoverField.FeeCategory => club.FeeCategories.FirstOrDefault(c => c.Key == value)?.Label ?? value,
        TakeoverField.LastPaymentAmount when decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var a) => a.ToString("0.00", De) + " €",
        _ => value,
    };

    /// <summary>Two values with the same key are the same answer, e.g. "0660/123" and "+43 660 123".</summary>
    public static string Key(TakeoverField field, string value) => field switch
    {
        TakeoverField.Email => value.Trim().ToLowerInvariant(),
        TakeoverField.Phone => Phone(value) ?? new string(value.Where(char.IsAsciiDigit).ToArray()),
        TakeoverField.CallSign => value.Replace(" ", "").ToUpperInvariant(),
        TakeoverField.Address => string.Join('\n', value.Split('\n').Select(AddressKey)),
        TakeoverField.FirstName or TakeoverField.LastName => Spaces().Replace(value.Trim(), " ").ToUpperInvariant(),
        _ => value.Trim(),
    };

    /// <summary>Only letters and digits, but "1/2" stays different from "12" and "1-2".</summary>
    private static string AddressKey(string part) => Separators().Replace(
        BetweenDigits().Replace(StreetWord().Replace(part.ToLowerInvariant(), "str"), m => m.Value.Contains('-') ? "-" : "/"), "");

    /// <summary>A partial address that fits a fuller one is no contradiction to it.</summary>
    public static bool IsPartOf(TakeoverField field, string key, string other)
    {
        if (field != TakeoverField.Address || key == other) return false;
        var (a, b) = (key.Split('\n'), other.Split('\n'));
        return a.Length == b.Length && a.Zip(b).All(p => p.First.Length == 0 || p.First == p.Second);
    }

    /// <summary>Words of a name without accents, umlauts in one spelling ("Müller" = "Mueller").</summary>
    public static List<string> NameWords(string? name)
    {
        var text = new StringBuilder();
        foreach (var c in (name ?? "").ToLowerInvariant().Replace("ß", "ss").Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) text.Append(char.IsLetterOrDigit(c) ? c : ' ');
        return text.ToString().Replace("ae", "a").Replace("oe", "o").Replace("ue", "u")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Any(char.IsLetter) && w is not ("dr" or "mag" or "ing" or "di" or "dipl")).Distinct().ToList();
    }

    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"^(.*?)[,\s]\s*(?:[A-Z]{1,2}-)?(\d{4,5})\s+(\D.*)$")] private static partial Regex AddressFormat();
    [GeneratedRegex(@"^[^\s@<>()\[\],;:\\""]+@[^\s@<>()\[\],;:\\""]+\.[^\s@<>()\[\],;:\\"".]{2,}$")] private static partial Regex EmailFormat();
    [GeneratedRegex(@"^[ (]*\+?[0-9 ()/.\-]+$")] private static partial Regex PhoneFormat();
    [GeneratedRegex(@"^43[1-9]\d{7,11}$")] private static partial Regex AustrianWithoutPlus();
    [GeneratedRegex(@"^6[5-9]\d{7,10}$")] private static partial Regex MobileWithoutZero();
    [GeneratedRegex(@"^(?:[A-Z]{1,2}|[0-9][A-Z])[0-9]{1,2}[A-Z]{1,4}$")] private static partial Regex CallSignFormat();
    [GeneratedRegex(@"[\p{L}\p{N}/]+")] private static partial Regex Words();
    [GeneratedRegex(@"^\d{5}(\.\d+)?$")] private static partial Regex DayNumber();
    [GeneratedRegex(@"[T ]\d{1,2}:\d{2}(:\d{2}(\.\d+)?)?( ?(Z|[+-]\d{2}:?\d{2}))?$")] private static partial Regex TimePart();
    [GeneratedRegex(@"(?<=\d)[^\p{L}\p{N}]+(?=\d)")] private static partial Regex BetweenDigits();
    [GeneratedRegex(@"[^\p{L}\p{N}/-]|(?<!\d)[/-]|[/-](?!\d)")] private static partial Regex Separators();
    [GeneratedRegex(@"stra(ß|ss)e\b|str\.")] private static partial Regex StreetWord();
}
