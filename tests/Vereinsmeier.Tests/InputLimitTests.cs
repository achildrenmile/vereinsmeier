using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

public class InputLimitTests
{
    private static TrustedProxies Proxies(params string[] entries) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(entries.Select((e, i) => KeyValuePair.Create($"RateLimit:TrustedProxies:{i}", (string?)e))).Build());

    [Theory]
    [InlineData("10.0.0.5", true)]
    [InlineData("::ffff:10.0.0.5", true)]
    [InlineData("192.0.2.1", true)]
    [InlineData("192.0.2.2", false)]
    [InlineData("2001:db8::9", true)]
    [InlineData("2001:db9::9", false)]
    public void Proxies_are_addresses_or_networks(string peer, bool trusted) =>
        Assert.Equal(trusted, Proxies("10.0.0.0/8", "192.0.2.1", "2001:db8::/32").Trusts(IPAddress.Parse(peer)));

    [Fact]
    public void Wrong_proxy_setting_stops_the_start()
    {
        Assert.Contains("traefik", Assert.Throws<InvalidOperationException>(() => Proxies("traefik")).Message);
        Assert.False(Proxies("10.0.0.0/8").Trusts(null));
        Assert.True(Proxies().Trusts(null));
    }

    [Theory]
    [InlineData("Mia@Example.org", "mia@example.org")]
    [InlineData(" mia+x@example.org ", "mia+x@example.org")]
    [InlineData("mia@localhost", null)]
    [InlineData("Mia <mia@example.org>", null)]
    [InlineData("mia@example.org, eva@example.org", null)]
    [InlineData("mia@@example.org", null)]
    [InlineData("mia@example.org\nBcc: eva@example.org", null)]
    [InlineData("", null)]
    public void One_rule_for_mail_addresses(string value, string? expected) => Assert.Equal(expected, EmailAddress.Normalize(value));

    [Theory]
    [InlineData("Mia+Test+2@example.org", "mia@example.org")]
    [InlineData("m.i.a+x@googlemail.com", "mia@gmail.com")]
    [InlineData("m.ia@example.org", "m.ia@example.org")]
    [InlineData("+x@example.org", "+x@example.org")]
    public void Mailbox_of_an_address(string value, string expected) => Assert.Equal(expected, EmailAddress.Mailbox(value));

    [Theory]
    [InlineData("\t=1+1")]
    [InlineData("\r=1+1")]
    [InlineData("\n=1+1")]
    [InlineData("  =1+1")]
    [InlineData("@x")]
    [InlineData("-1")]
    [InlineData("+1")]
    public void Csv_cells_are_never_formulas(string text) => Assert.StartsWith("'", CashService.Csv(text));

    [Theory]
    [InlineData("Papier", "Papier")]
    [InlineData("a;b", "\"a;b\"")]
    [InlineData("a\tb", "a b")]
    public void Ordinary_csv_cells_stay(string text, string cell) => Assert.Equal(cell, CashService.Csv(text));

    private static readonly BankCsvFormat Format = new() { HasHeader = false, DateColumn = "1", AmountColumn = "2", TransactionIdColumn = "3", ReferenceColumns = ["4"] };

    private static BankCsvResult Csv(string text) => BankCsv.Parse(Encoding.Latin1.GetBytes(text), Format);

    [Fact]
    public void Bank_csv_has_limits()
    {
        Assert.Equal(BankCsv.MaxRows, Csv(string.Concat(Enumerable.Repeat("01.02.2026;1,00\n", BankCsv.MaxRows))).Transactions.Count);
        Assert.Contains("Zeilen", Assert.Throws<DomainException>(() => Csv(new string('\n', 100_000))).Message);
        Assert.Contains("Spalten", Assert.Throws<DomainException>(() => Csv(new string(';', 1000))).Message);
        var r = Csv("01.02.0026;1,00\n01.02.2026;99999999999,00\n01.02.2026;1,005\n01.02.2026;5,00;" + new string('x', 5000) + ";a\0b");
        Assert.Equal([1, 2, 3], r.Errors.Select(e => e.Line));
        var t = Assert.Single(r.Transactions);
        Assert.True(t.ExternalId.Length <= 200);
        Assert.Equal("ab", t.RemittanceInfo);
    }

    [Fact]
    public void Statement_has_a_limit_of_entries()
    {
        const string entry = "<Ntry><Amt>1.00</Amt><BookgDt><Dt>2026-02-01</Dt></BookgDt></Ntry>";
        static Stream Xml(int count) => new MemoryStream(Encoding.UTF8.GetBytes("<D>" + string.Concat(Enumerable.Repeat(entry, count)) + "</D>"));
        Assert.Equal(Camt053.MaxEntries, Camt053.Parse(Xml(Camt053.MaxEntries)).Count);
        Assert.Contains("Buchungen", Assert.Throws<DomainException>(() => Camt053.Parse(Xml(Camt053.MaxEntries + 1))).Message);
    }

    [Theory]
    [InlineData("22003", 422)]
    [InlineData("22021", 422)]
    [InlineData("23505", 409)]
    [InlineData("40P01", 409)]
    [InlineData("42P01", 500)]
    public void Database_errors_have_a_fitting_status(string state, int status)
    {
        var inner = new PostgresException("secret", "ERROR", "ERROR", state);
        foreach (var ex in new Exception[] { inner, new DbUpdateException("x", inner) })
        {
            var (code, message) = ApiErrors.Describe(ex);
            Assert.Equal(status, code);
            Assert.DoesNotContain("secret", message);
        }
        Assert.Equal(409, ApiErrors.Describe(new DbUpdateConcurrencyException()).Status);
        Assert.Equal(413, ApiErrors.Describe(new BadHttpRequestException("x", 413)).Status);
    }

    [Fact]
    public void Log_texts_hide_addresses() =>
        Assert.Equal("550 5.1.1 (address): unknown <(address)>", LogText.WithoutAddresses("550 5.1.1 mia@example.org: unknown <eva+x@example.org>"));

    [Fact]
    public void Receipt_types_come_from_the_content()
    {
        Assert.Equal("application/pdf", ReceiptFiles.Type("junk\n%PDF-1.7"u8.ToArray()));
        Assert.Equal("image/jpeg", ReceiptFiles.Type([0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0]));
        Assert.Null(ReceiptFiles.Type("<html><script>"u8.ToArray()));
        Assert.Null(ReceiptFiles.Type([]));
    }

    [Fact]
    public void Image_size_is_read_from_the_header()
    {
        // JPEG with an APP0 segment before the size 3 x 2.
        Assert.Equal(6, ImageSize.Pixels([0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 1, 2, 0xFF, 0xC2, 0, 17, 8, 0, 2, 0, 3, 3, 0]));
        Assert.Null(ImageSize.Pixels([0xFF, 0xD8, 0xFF, 0xE0, 0xFF, 0xFF, 1, 2]));
        Assert.Null(ImageSize.Pixels([0xFF, 0xD8, 0xFF, 0xDA, 0, 4, 1, 2, 0xFF, 0xC0, 0, 17]));
        Assert.Null(ImageSize.Pixels([1, 2, 3]));
    }
}
