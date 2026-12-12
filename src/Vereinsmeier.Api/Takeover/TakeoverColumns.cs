using System.Text.RegularExpressions;

namespace Vereinsmeier.Api.Takeover;

/// <summary>Which columns of a file may be offered, and what they probably mean.</summary>
public static partial class TakeoverColumns
{
    [GeneratedRegex("pass|pwd|kennwort|hash|salt|token|secret|geheim|activation|session|totp|2fa|apikey|api_key", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();

    // crypt formats ($2y$, $P$, $argon2id$, $wp$…), LDAP {SSHA}, and plain MD5/SHA values in hex.
    [GeneratedRegex(@"^(\$[A-Za-z0-9]{1,10}\$\S{8,}|\{[A-Z0-9-]+\}\S{16,}|[0-9a-fA-F]{32}|[0-9a-fA-F]{40}|[0-9a-fA-F]{64}|[0-9a-fA-F]{96}|[0-9a-fA-F]{128})$")]
    private static partial Regex SecretValue();

    /// <summary>Passwords, hashes and keys: such a column is neither shown nor stored, whatever the mapping says.</summary>
    public static bool IsSecret(TabularContent file, int column) =>
        SecretName().IsMatch(file.Headers[column]) || file.Rows.Any(r => SecretValue().IsMatch(r[column]));

    private static readonly Dictionary<string, TakeoverField> Known = new()
    {
        ["vorname"] = TakeoverField.FirstName, ["firstname"] = TakeoverField.FirstName, ["givenname"] = TakeoverField.FirstName, ["rufname"] = TakeoverField.FirstName,
        ["nachname"] = TakeoverField.LastName, ["familienname"] = TakeoverField.LastName, ["zuname"] = TakeoverField.LastName, ["lastname"] = TakeoverField.LastName,
        ["surname"] = TakeoverField.LastName, ["familyname"] = TakeoverField.LastName,
        ["name"] = TakeoverField.FullNameFirstLast, ["vollername"] = TakeoverField.FullNameFirstLast, ["fullname"] = TakeoverField.FullNameFirstLast,
        ["vornamenachname"] = TakeoverField.FullNameFirstLast, ["nachnamevorname"] = TakeoverField.FullNameLastFirst,
        ["anzeigename"] = TakeoverField.DisplayName, ["displayname"] = TakeoverField.DisplayName, ["nickname"] = TakeoverField.DisplayName, ["spitzname"] = TakeoverField.DisplayName,
        ["zahler"] = TakeoverField.DisplayName, ["auftraggeber"] = TakeoverField.DisplayName, ["partnername"] = TakeoverField.DisplayName, ["empfaengername"] = TakeoverField.DisplayName,
        ["email"] = TakeoverField.Email, ["mail"] = TakeoverField.Email, ["emailadresse"] = TakeoverField.Email, ["mailadresse"] = TakeoverField.Email,
        ["useremail"] = TakeoverField.Email, ["emailaddress"] = TakeoverField.Email, ["emailvalue"] = TakeoverField.Email,
        ["telefon"] = TakeoverField.Phone, ["telefonnummer"] = TakeoverField.Phone, ["handy"] = TakeoverField.Phone, ["handynummer"] = TakeoverField.Phone,
        ["mobil"] = TakeoverField.Phone, ["mobiltelefon"] = TakeoverField.Phone, ["mobilnummer"] = TakeoverField.Phone, ["tel"] = TakeoverField.Phone,
        ["phone"] = TakeoverField.Phone, ["phonevalue"] = TakeoverField.Phone, ["mobile"] = TakeoverField.Phone,
        ["rufzeichen"] = TakeoverField.CallSign, ["callsign"] = TakeoverField.CallSign, ["call"] = TakeoverField.CallSign,
        ["geburtsdatum"] = TakeoverField.BirthDate, ["geburtstag"] = TakeoverField.BirthDate, ["geboren"] = TakeoverField.BirthDate, ["geborenam"] = TakeoverField.BirthDate,
        ["gebdatum"] = TakeoverField.BirthDate, ["birthday"] = TakeoverField.BirthDate, ["birthdate"] = TakeoverField.BirthDate,
        ["strasse"] = TakeoverField.Street, ["strasseundhausnummer"] = TakeoverField.Street, ["strassehausnummer"] = TakeoverField.Street, ["street"] = TakeoverField.Street,
        ["adresse"] = TakeoverField.Address, ["anschrift"] = TakeoverField.Address, ["address"] = TakeoverField.Address,
        ["plz"] = TakeoverField.PostalCode, ["postleitzahl"] = TakeoverField.PostalCode, ["zip"] = TakeoverField.PostalCode, ["postalcode"] = TakeoverField.PostalCode,
        ["ort"] = TakeoverField.City, ["wohnort"] = TakeoverField.City, ["stadt"] = TakeoverField.City, ["city"] = TakeoverField.City,
        ["eintritt"] = TakeoverField.EntryDate, ["eintrittsdatum"] = TakeoverField.EntryDate, ["beitritt"] = TakeoverField.EntryDate, ["beitrittsdatum"] = TakeoverField.EntryDate,
        ["mitgliedseit"] = TakeoverField.EntryDate,
        ["beitragskategorie"] = TakeoverField.FeeCategory, ["kategorie"] = TakeoverField.FeeCategory,
        ["login"] = TakeoverField.Username, ["userlogin"] = TakeoverField.Username, ["benutzername"] = TakeoverField.Username, ["username"] = TakeoverField.Username,
        ["rolle"] = TakeoverField.Role, ["rollen"] = TakeoverField.Role, ["role"] = TakeoverField.Role, ["roles"] = TakeoverField.Role,
        ["registriert"] = TakeoverField.RegisteredOn, ["registriertam"] = TakeoverField.RegisteredOn, ["registrierungsdatum"] = TakeoverField.RegisteredOn,
        ["userregistered"] = TakeoverField.RegisteredOn, ["registered"] = TakeoverField.RegisteredOn, ["registrationdate"] = TakeoverField.RegisteredOn,
        ["buchungsdatum"] = TakeoverField.LastPaymentOn, ["bezahltam"] = TakeoverField.LastPaymentOn, ["zahlungsdatum"] = TakeoverField.LastPaymentOn,
        ["betrag"] = TakeoverField.LastPaymentAmount,
    };

    private static string Key(string column) =>
        new(column.ToLowerInvariant().Replace("ß", "ss").Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Where(char.IsLetter).ToArray());

    public static bool IsKnown(string column) => Known.ContainsKey(Key(column));

    /// <summary>Proposal for a file that was never mapped; the person checks it in the preview.</summary>
    public static Dictionary<string, TakeoverField> Suggest(TakeoverSourceKind kind, IEnumerable<string> columns)
    {
        var result = new Dictionary<string, TakeoverField>();
        var list = columns.ToList();
        foreach (var column in list)
        {
            if (!Known.TryGetValue(Key(column), out var field)) continue;
            if (field == TakeoverField.FullNameFirstLast && kind is TakeoverSourceKind.ChatGroup or TakeoverSourceKind.BankStatement) field = TakeoverField.DisplayName;
            if (!result.ContainsValue(field)) result[column] = field;
        }
        if (result.ContainsValue(TakeoverField.LastName))
            foreach (var c in result.Where(x => x.Value is TakeoverField.FullNameFirstLast or TakeoverField.FullNameLastFirst).Select(x => x.Key).ToList()) result.Remove(c);
        if (result.Count == 0 && kind == TakeoverSourceKind.ChatGroup && list.Count == 1) result[list[0]] = TakeoverField.DisplayName;
        return result;
    }
}
