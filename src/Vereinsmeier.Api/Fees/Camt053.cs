using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Fees;

/// <summary>Booked balance of a bank statement at the end of a day.</summary>
public sealed record StatementBalance(string? Iban, DateOnly Date, decimal Amount);

/// <summary>Reads booked entries from an ISO 20022 camt.053 bank statement (any 001.xx version).</summary>
public static class Camt053
{
    public const int MaxBytes = 20 * 1024 * 1024;
    public const int MaxEntries = 10_000;

    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes,
    };

    public static List<BankTransaction> Parse(Stream xml) => Read(xml, Entries);

    /// <summary>Reads the closing booked balance (CLBD) of each statement in the file.</summary>
    public static List<StatementBalance> ParseClosingBalances(Stream xml) => Read(xml, ClosingBalances);

    private static T Read<T>(Stream xml, Func<XDocument, T> read)
    {
        try
        {
            using var reader = XmlReader.Create(xml, Settings);
            return read(XDocument.Load(reader));
        }
        catch (Exception ex) when (ex is XmlException or FormatException or OverflowException)
        {
            throw new DomainException("Die Datei ist kein lesbarer Kontoauszug im Format CAMT.053.");
        }
    }

    private static List<BankTransaction> Entries(XDocument doc)
    {
        var result = new List<BankTransaction>();
        var seen = new Dictionary<string, int>();
        foreach (var ntry in Desc(doc.Root!, "Ntry"))
        {
            var status = Text(Child(ntry, "Sts"), "Cd") ?? Child(ntry, "Sts")?.Value;
            if (status is not null && status.Trim() is not ("BOOK" or ""))
                continue;

            var sign = Child(ntry, "CdtDbtInd")?.Value == "DBIT" ? -1m : 1m;
            var entryAmount = Amount(Child(ntry, "Amt"));
            var booking = Date(Child(ntry, "BookgDt")) ?? Date(Child(ntry, "ValDt"))
                ?? throw new FormatException("Entry without booking date.");
            var entryRef = Child(ntry, "AcctSvcrRef")?.Value;

            var details = Desc(ntry, "TxDtls").ToList();
            if (details.Count == 0) details.Add(ntry);

            for (var i = 0; i < details.Count; i++)
            {
                var tx = details[i];
                var amount = details.Count > 1 ? Amount(Child(tx, "Amt") ?? Desc(tx, "InstdAmt").FirstOrDefault()) ?? entryAmount : entryAmount;
                var credit = sign > 0;
                var party = Desc(tx, "RltdPties").FirstOrDefault();
                var partyEl = party is null ? null : Child(party, credit ? "Dbtr" : "Cdtr");
                var name = partyEl is null ? null : (Child(partyEl, "Nm") ?? Desc(partyEl, "Nm").FirstOrDefault())?.Value;
                var accountEl = party is null ? null : Child(party, credit ? "DbtrAcct" : "CdtrAcct");
                var iban = accountEl is null ? null : Desc(accountEl, "IBAN").FirstOrDefault()?.Value;
                var rmt = Desc(tx, "RmtInf").FirstOrDefault();
                var remittance = rmt is null ? null : string.Join(" ",
                    Desc(rmt, "Ustrd").Select(e => e.Value).Concat(Desc(rmt, "Ref").Select(e => e.Value)));
                var e2e = Desc(tx, "EndToEndId").FirstOrDefault()?.Value;
                var txRef = Desc(tx, "AcctSvcrRef").FirstOrDefault()?.Value;

                // The end-to-end id comes from the payer; a standing order can repeat it every month. So it counts with day and amount.
                var fromBank = txRef ?? (entryRef is not null ? $"{entryRef}#{i}" : null);
                var byPayer = fromBank is null && e2e is not null && e2e != "NOTPROVIDED";
                var externalId = fromBank ?? (byPayer ? $"{e2e}|{booking:yyyy-MM-dd}|{(sign * amount)?.ToString("0.00", CultureInfo.InvariantCulture)}"
                    : Hash($"{booking:O}|{amount}|{name}|{iban}|{remittance}|{i}"));
                // The same twice in one file are two payments, unless the bank itself gave them one id.
                if (fromBank is null && (seen[externalId] = seen.GetValueOrDefault(externalId) + 1) is > 1 and var n) externalId += $"|{n}";

                if (result.Count == MaxEntries) throw new DomainException($"Der Kontoauszug hat mehr als {MaxEntries} Buchungen. Bitte einen kürzeren Zeitraum exportieren.");
                result.Add(new BankTransaction
                {
                    ExternalId = ShortId(externalId),
                    FormerExternalId = byPayer ? ShortId(e2e!) : null,
                    BookingDate = booking,
                    Amount = sign * (amount ?? throw new FormatException("Entry without amount.")),
                    CounterpartyName = name?.Trim(),
                    CounterpartyIban = iban?.Trim(),
                    RemittanceInfo = string.IsNullOrWhiteSpace(remittance) ? null : remittance.Trim(),
                });
            }
        }
        return result;
    }

    private static List<StatementBalance> ClosingBalances(XDocument doc)
    {
        var result = new List<StatementBalance>();
        foreach (var stmt in Desc(doc.Root!, "Stmt"))
        {
            var iban = Desc(Child(stmt, "Acct") ?? stmt, "IBAN").FirstOrDefault()?.Value.Trim();
            foreach (var bal in stmt.Elements().Where(e => e.Name.LocalName == "Bal"))
            {
                var code = Desc(bal, "Cd").FirstOrDefault()?.Value.Trim();
                if (code != "CLBD") continue;
                var amount = Amount(Child(bal, "Amt")) ?? throw new FormatException("Balance without amount.");
                var date = Date(Child(bal, "Dt")) ?? throw new FormatException("Balance without date.");
                var sign = Child(bal, "CdtDbtInd")?.Value == "DBIT" ? -1m : 1m;
                result.Add(new StatementBalance(iban, date, sign * amount));
            }
        }
        return result;
    }

    private static IEnumerable<XElement> Desc(XElement e, string local) => e.Descendants().Where(d => d.Name.LocalName == local);
    private static XElement? Child(XElement? e, string local) => e?.Elements().FirstOrDefault(d => d.Name.LocalName == local);
    private static string? Text(XElement? e, string local) => Child(e, local)?.Value;

    private static decimal? Amount(XElement? e) =>
        e is null ? null : decimal.Parse(e.Value, NumberStyles.Number, CultureInfo.InvariantCulture);

    private static DateOnly? Date(XElement? e)
    {
        var v = Child(e, "Dt")?.Value ?? Child(e, "DtTm")?.Value;
        if (v is null) return null;
        return DateOnly.FromDateTime(DateTime.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

    /// <summary>Ids of real banks are short; a longer one does not fit into the index and is replaced by its hash.</summary>
    internal static string ShortId(string id) => id.Length <= 200 ? id : Hash(id);

    private static string Hash(string s) => "h:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32];
}
