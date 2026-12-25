using System.Text;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

public class BankCsvTests
{
    // Invented sample export; names are fictitious, IBANs are public documentation samples.
    private static readonly BankCsvFormat AtFormat = new()
    {
        Name = "Test", DateColumn = "Buchungsdatum", AmountColumn = "Betrag", CounterpartyNameColumn = "Auftraggeber",
        IbanColumn = "IBAN", ReferenceColumns = ["Zahlungsreferenz", "Verwendungszweck"],
    };

    private const string AtCsv =
        "Buchungsdatum;Valuta;Betrag;Währung;Auftraggeber;IBAN;Zahlungsreferenz;Verwendungszweck\r\n" +
        "05.12.2026;05.12.2026;30,00;EUR;Anna Müller;AT61 1904 3002 3457 3201;MV-2027-0001;Mitgliedsbeitrag\r\n" +
        "06.12.2026;06.12.2026;-12,50;EUR;Bank;;;Kontoführung € Gebühr\r\n" +
        "07.12.2026;07.12.2026;1.234,56;EUR;\"Huber; Franz\";DE89370400440532013000;;\"Spende \"\"Jubiläum\"\"\r\nzweite Zeile\"\r\n";

    private static byte[] W1252(string s) => BankCsv.GetEncoding("windows-1252").GetBytes(s);

    [Fact]
    public void Reads_a_windows_1252_export_with_quotes_and_mapping()
    {
        var r = BankCsv.Parse(W1252(AtCsv), AtFormat);
        Assert.Empty(r.Errors);
        Assert.Equal(3, r.Transactions.Count);
        Assert.Equal(8, r.Headers.Count);

        var a = r.Transactions[0];
        Assert.Equal(new DateOnly(2026, 12, 5), a.BookingDate);
        Assert.Equal(30m, a.Amount);
        Assert.Equal("Anna Müller", a.CounterpartyName);
        Assert.Equal("AT611904300234573201", a.CounterpartyIban);
        Assert.Equal("MV-2027-0001 Mitgliedsbeitrag", a.RemittanceInfo);

        Assert.Equal(-12.5m, r.Transactions[1].Amount);
        Assert.Equal("Kontoführung € Gebühr", r.Transactions[1].RemittanceInfo);
        Assert.Null(r.Transactions[1].CounterpartyIban);

        var c = r.Transactions[2];
        Assert.Equal(1234.56m, c.Amount);
        Assert.Equal("Huber; Franz", c.CounterpartyName);
        Assert.Equal("Spende \"Jubiläum\"\r\nzweite Zeile", c.RemittanceInfo); // quoted line break kept
    }

    [Fact]
    public void Utf8_bom_wins_over_the_configured_encoding()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(AtCsv)).ToArray();
        var r = BankCsv.Parse(bytes, AtFormat);
        Assert.Equal("Anna Müller", r.Transactions[0].CounterpartyName);
    }

    [Fact]
    public void Wrong_encoding_garbles_umlauts_but_utf8_reads_them()
    {
        var utf8 = Encoding.UTF8.GetBytes(AtCsv);
        Assert.NotEqual("Anna Müller", BankCsv.Parse(utf8, AtFormat).Transactions[0].CounterpartyName);
        var f = Copy(AtFormat, x => x.Encoding = "utf-8");
        Assert.Equal("Anna Müller", BankCsv.Parse(utf8, f).Transactions[0].CounterpartyName);
    }

    [Fact]
    public void Comma_delimiter_dot_decimals_iso_dates_and_column_numbers_without_header()
    {
        var f = new BankCsvFormat
        {
            Delimiter = ",", DecimalSeparator = ".", DateFormat = "yyyy-MM-dd", Encoding = "utf-8", HasHeader = false, SkipLines = 1,
            DateColumn = "1", AmountColumn = "2", CounterpartyNameColumn = "3", ReferenceColumns = ["4"], TransactionIdColumn = "5",
        };
        var csv = "Konto AT61 1904 3002 3457 3201\n2026-12-05,\"1,030.00\",Max Beispiel,MV-2027-0002,TX-1\n2026-12-06,-5.00,Bank,Spesen,TX-2\n";
        var r = BankCsv.Parse(Encoding.UTF8.GetBytes(csv), f);
        Assert.Empty(r.Errors);
        Assert.Empty(r.Headers);
        Assert.Equal([1030m, -5m], r.Transactions.Select(t => t.Amount));
        Assert.Equal(["TX-1", "TX-2"], r.Transactions.Select(t => t.ExternalId));
    }

    [Fact]
    public void Tab_delimiter_and_debit_credit_indicator()
    {
        var f = new BankCsvFormat
        {
            Delimiter = "tab", Encoding = "utf-8", DateColumn = "Datum", AmountColumn = "Betrag", DebitCreditColumn = "S/H",
            ReferenceColumns = ["Text"],
        };
        var csv = "Datum\tBetrag\tS/H\tText\n01.12.2026\t30,00\tH\tBeitrag\n02.12.2026\t8,00\tS\tSpesen\n";
        var r = BankCsv.Parse(Encoding.UTF8.GetBytes(csv), f);
        Assert.Equal([30m, -8m], r.Transactions.Select(t => t.Amount));
    }

    [Theory]
    [InlineData("30,00", ",", 30)]
    [InlineData("-30,00", ",", -30)]
    [InlineData("+30,00", ",", 30)]
    [InlineData("30,00-", ",", -30)]
    [InlineData("1.234,56", ",", 1234.56)]
    [InlineData("EUR 1 234,56", ",", 1234.56)]
    [InlineData("30,00 €", ",", 30)]
    [InlineData("1,234.56", ".", 1234.56)]
    [InlineData("1234.5", ".", 1234.5)]
    public void Amounts(string text, string sep, double expected)
    {
        Assert.True(BankCsv.TryParseAmount(text, sep, out var v));
        Assert.Equal((decimal)expected, v);
    }

    [Theory]
    [InlineData("30.00", ",")] // dot is a thousands separator here, "30.00" is not a valid amount
    [InlineData("abc", ",")]
    [InlineData("", ",")]
    [InlineData("1,2,3", ".")]
    public void Invalid_amounts_are_rejected(string text, string sep) => Assert.False(BankCsv.TryParseAmount(text, sep, out _));

    [Fact]
    public void Invalid_rows_are_reported_with_line_numbers_and_blank_lines_skipped()
    {
        var csv = "Buchungsdatum;Betrag;Auftraggeber;IBAN;Zahlungsreferenz;Verwendungszweck\n" +
                  "05.12.2026;30,00;A;;;\n\n" +
                  "2026-12-06;10,00;B;;;\n" +
                  "07.12.2026;zehn;C;;;\n";
        var r = BankCsv.Parse(W1252(csv), Copy(AtFormat, f => f.CounterpartyNameColumn = "Auftraggeber"));
        Assert.Single(r.Transactions);
        Assert.Equal([4, 5], r.Errors.Select(e => e.Line));
    }

    [Fact]
    public void Missing_mapped_column_is_a_clear_error()
    {
        var ex = Assert.Throws<DomainException>(() => BankCsv.Parse(W1252(AtCsv), Copy(AtFormat, f => f.AmountColumn = "Summe")));
        Assert.Contains("Summe", ex.Message);
        Assert.Throws<DomainException>(() => BankCsv.Parse(W1252(AtCsv), Copy(AtFormat, f => f.Encoding = "klingonisch")));
        Assert.Throws<DomainException>(() => BankCsv.Parse(W1252(AtCsv), Copy(AtFormat, f => f.DecimalSeparator = ";")));
    }

    [Fact]
    public void Derived_ids_are_stable_and_distinguish_identical_rows()
    {
        var csv = "Buchungsdatum;Betrag;Auftraggeber;IBAN;Zahlungsreferenz;Verwendungszweck\n" +
                  "05.12.2026;20,00;Bareinzahlung;;;Spende\n" +
                  "05.12.2026;20,00;Bareinzahlung;;;Spende\n" +
                  "05.12.2026;30,00;Anna Müller;;MV-2027-0001;\n";
        var first = BankCsv.Parse(W1252(csv), Copy(AtFormat, f => f.CounterpartyNameColumn = "Auftraggeber")).Transactions;
        var again = BankCsv.Parse(W1252(csv), Copy(AtFormat, f => f.CounterpartyNameColumn = "Auftraggeber")).Transactions;
        Assert.Equal(first.Select(t => t.ExternalId), again.Select(t => t.ExternalId));
        Assert.Equal(3, first.Select(t => t.ExternalId).Distinct().Count());
        Assert.All(first, t => Assert.StartsWith("csv:", t.ExternalId));

        // An overlapping later export (one more row at the end) yields the same ids for the known rows.
        var longer = BankCsv.Parse(W1252(csv + "06.12.2026;30,00;Max Beispiel;;MV-2027-0002;\n"),
            Copy(AtFormat, f => f.CounterpartyNameColumn = "Auftraggeber")).Transactions;
        Assert.Equal(first.Select(t => t.ExternalId), longer.Take(3).Select(t => t.ExternalId));
    }

    [Fact]
    public void Negative_amounts_are_never_matched_to_fees()
    {
        var r = BankCsv.Parse(W1252(AtCsv), AtFormat);
        var member = new Member { Id = Guid.NewGuid(), FirstName = "Bank", LastName = "Bank" };
        var claim = new FeeClaim { MemberId = member.Id, Amount = 12.5m, Reference = "MV-2027-0009" };
        var debitOnly = r.Transactions.Where(t => t.Amount < 0).ToList();
        debitOnly[0].RemittanceInfo += " MV-2027-0009";
        Assert.Empty(PaymentMatcher.Match(debitOnly, [claim], new Dictionary<Guid, Member> { [member.Id] = member }));
    }

    private static BankCsvFormat Copy(BankCsvFormat f, Action<BankCsvFormat> change)
    {
        var c = System.Text.Json.JsonSerializer.Deserialize<BankCsvFormat>(System.Text.Json.JsonSerializer.Serialize(f))!;
        change(c);
        return c;
    }

    [Theory]
    [InlineData("01.02.2026;1,005", "Betrag „1,005“ hat mehr als zwei Nachkommastellen.", "Datum")]
    [InlineData("01.02.0026;1,00", "Datum „01.02.0026“ liegt außerhalb des gültigen Bereichs.", "Betrag")]
    public void Out_of_range_date_and_invalid_amount_have_their_own_error(string line, string message, string notMentioned)
    {
        var f = new BankCsvFormat { HasHeader = false, DateColumn = "1", AmountColumn = "2" };

        var r = BankCsv.Parse(Encoding.Latin1.GetBytes(line), f);

        Assert.Empty(r.Transactions);
        var error = Assert.Single(r.Errors);
        Assert.Equal(message, error.Message);
        Assert.DoesNotContain(notMentioned, error.Message);
    }
}
