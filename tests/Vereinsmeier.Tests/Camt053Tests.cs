using System.Text;
using Vereinsmeier.Api.Fees;

namespace Vereinsmeier.Tests;

public class Camt053Tests
{
    // Invented sample statement (camt.053.001.08). Names and IBANs are fictitious.
    private const string Sample = """
        <?xml version="1.0" encoding="UTF-8"?>
        <Document xmlns="urn:iso:std:iso:20022:tech:xsd:camt.053.001.08">
          <BkToCstmrStmt>
            <Stmt>
              <Ntry>
                <Amt Ccy="EUR">30.00</Amt>
                <CdtDbtInd>CRDT</CdtDbtInd>
                <Sts><Cd>BOOK</Cd></Sts>
                <BookgDt><Dt>2026-12-05</Dt></BookgDt>
                <AcctSvcrRef>REF-001</AcctSvcrRef>
                <NtryDtls><TxDtls>
                  <Refs><EndToEndId>NOTPROVIDED</EndToEndId></Refs>
                  <RltdPties>
                    <Dbtr><Pty><Nm>Anna Musterfrau</Nm></Pty></Dbtr>
                    <DbtrAcct><Id><IBAN>AT611904300234573201</IBAN></Id></DbtrAcct>
                  </RltdPties>
                  <RmtInf><Ustrd>Mitgliedsbeitrag 2027 MV-2027-0001</Ustrd></RmtInf>
                </TxDtls></NtryDtls>
              </Ntry>
              <Ntry>
                <Amt Ccy="EUR">12.90</Amt>
                <CdtDbtInd>DBIT</CdtDbtInd>
                <Sts><Cd>BOOK</Cd></Sts>
                <BookgDt><DtTm>2026-12-06T10:15:00+01:00</DtTm></BookgDt>
                <AcctSvcrRef>REF-002</AcctSvcrRef>
                <NtryDtls><TxDtls>
                  <RltdPties><Cdtr><Nm>Elektro Beispiel GmbH</Nm></Cdtr></RltdPties>
                  <RmtInf><Ustrd>Kabel</Ustrd></RmtInf>
                </TxDtls></NtryDtls>
              </Ntry>
              <Ntry>
                <Amt Ccy="EUR">99.00</Amt>
                <CdtDbtInd>CRDT</CdtDbtInd>
                <Sts><Cd>PDNG</Cd></Sts>
                <BookgDt><Dt>2026-12-07</Dt></BookgDt>
              </Ntry>
            </Stmt>
          </BkToCstmrStmt>
        </Document>
        """;

    [Fact]
    public void Reads_booked_credits_and_debits_and_skips_pending()
    {
        var txs = Camt053.Parse(new MemoryStream(Encoding.UTF8.GetBytes(Sample)));

        Assert.Equal(2, txs.Count);
        var credit = txs[0];
        Assert.Equal("REF-001#0", credit.ExternalId);
        Assert.Equal(30.00m, credit.Amount);
        Assert.Equal(new DateOnly(2026, 12, 5), credit.BookingDate);
        Assert.Equal("Anna Musterfrau", credit.CounterpartyName);
        Assert.Equal("AT611904300234573201", credit.CounterpartyIban);
        Assert.Contains("MV-2027-0001", credit.RemittanceInfo);

        var debit = txs[1];
        Assert.Equal(-12.90m, debit.Amount);
        Assert.Equal("Elektro Beispiel GmbH", debit.CounterpartyName);
        Assert.Equal(new DateOnly(2026, 12, 6), debit.BookingDate);
    }

    [Fact]
    public void The_id_of_the_payer_counts_with_day_and_amount()
    {
        static string Entry(string day, string id) => $"""
            <Ntry><Amt Ccy="EUR">30.00</Amt><CdtDbtInd>CRDT</CdtDbtInd><Sts><Cd>BOOK</Cd></Sts><BookgDt><Dt>{day}</Dt></BookgDt>
            <NtryDtls><TxDtls><Refs><EndToEndId>{id}</EndToEndId></Refs></TxDtls></NtryDtls></Ntry>
            """;
        var xml = $"""<Document xmlns="urn:iso:std:iso:20022:tech:xsd:camt.053.001.08"><BkToCstmrStmt><Stmt>{Entry("2026-11-01", "DA")}{Entry("2026-12-01", "DA")}{Entry("2026-12-01", "DA")}{Entry("2026-12-01", "NOTPROVIDED")}{Entry("2026-12-01", "NOTPROVIDED")}</Stmt></BkToCstmrStmt></Document>""";
        List<BankTransaction> Read() => Camt053.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)));
        var ids = Read().Select(t => t.ExternalId).ToList();
        Assert.Equal(5, ids.Distinct().Count());
        Assert.Equal(ids, Read().Select(t => t.ExternalId));
        Assert.Equal(["DA", "DA", "DA", null, null], Read().Select(t => t.FormerExternalId));
    }
}
