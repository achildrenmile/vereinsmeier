using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class YearStatementTests
{
    private static readonly CashAccount Bank = new() { Name = "Girokonto", Kind = AccountKind.Bank, OpeningBalance = 1000m, OpeningDate = new DateOnly(2025, 1, 1) };
    private static readonly CashAccount Box = new() { Name = "Handkassa", Kind = AccountKind.Cash, OpeningBalance = 100m, OpeningDate = new DateOnly(2025, 1, 1) };
    private static readonly CashAccount Later = new() { Name = "Sparbuch", Kind = AccountKind.Bank, OpeningBalance = 5m, OpeningDate = new DateOnly(2027, 1, 1) };

    private static CashEntry E(CashAccount a, int y, int m, decimal amount, string category, EntryStatus status = EntryStatus.Approved) =>
        new() { AccountId = a.Id, Date = new DateOnly(y, m, 1), Amount = amount, Category = category, Status = status };

    private static readonly CashEntry[] Entries =
    [
        E(Bank, 2025, 5, 200m, "Spenden"),
        E(Bank, 2026, 2, 300m, CashCategories.Fees),
        E(Bank, 2026, 3, -80m, "Material"),
        E(Box, 2026, 3, 25m, "Spenden"),
        E(Box, 2026, 4, -10m, "Material"),
        E(Bank, 2026, 5, -50m, CashCategories.Transfer),
        E(Box, 2026, 5, 50m, CashCategories.Transfer),
        E(Bank, 2026, 6, -500m, "Ausrüstung", EntryStatus.Draft),
        E(Bank, 2027, 1, 999m, "Spenden"),
    ];

    [Fact]
    public void Totals_equal_the_account_lines_with_bookings_before_the_opening_date()
    {
        var account = new CashAccount { Name = "Neu", Kind = AccountKind.Bank, OpeningDate = new DateOnly(2026, 3, 1) };
        CashEntry[] entries =
        [
            new() { AccountId = account.Id, Date = new DateOnly(2026, 2, 1), Amount = 100m, Category = "Spenden", Status = EntryStatus.Approved },
            new() { AccountId = account.Id, Date = new DateOnly(2026, 2, 1), Amount = -30m, Category = "Material", Status = EntryStatus.Approved },
        ];

        var s = YearStatement.Compute(2026, [account], entries, closed: false);

        Assert.Equal((s.Accounts.Sum(a => a.Income), s.Accounts.Sum(a => a.Expense)), (s.Income, s.Expense));
        Assert.Equal((0m, 0m), (s.Income, s.Expense));
    }

    [Fact]
    public void Statement_sums_categories_and_accounts_without_transfers_and_drafts()
    {
        var s = YearStatement.Compute(2026, [Bank, Box, Later], Entries, closed: false);

        Assert.Equal(["Material", CashCategories.Fees, "Spenden"], s.Categories.Select(c => c.Category));
        Assert.Equal(325m, s.Income);
        Assert.Equal(90m, s.Expense);
        Assert.Equal(235m, s.Result);
        Assert.Equal(1, s.Drafts);

        Assert.Equal(2, s.Accounts.Count); // the account opened in 2027 is not part of 2026
        var bank = s.Accounts.Single(a => a.Name == "Girokonto");
        Assert.Equal(1200m, bank.Opening);
        Assert.Equal(300m, bank.Income);
        Assert.Equal(80m, bank.Expense);
        Assert.Equal(-50m, bank.Transfers);
        Assert.Equal(1370m, bank.Closing);
        var box = s.Accounts.Single(a => a.Name == "Handkassa");
        Assert.Equal(100m, box.Opening);
        Assert.Equal(165m, box.Closing);
        Assert.Equal(["Material", "Spenden"], box.Categories.Select(c => c.Category));
        // Opening plus result equals closing over all accounts, because transfers cancel out.
        Assert.Equal(s.Opening + s.Result, s.Closing);
    }

    [Fact]
    public void Closing_balance_carries_over_to_the_next_year()
    {
        var y26 = YearStatement.Compute(2026, [Bank, Box], Entries, closed: true);
        var y27 = YearStatement.Compute(2027, [Bank, Box], Entries, closed: false);
        Assert.Equal(y26.Accounts.Single(a => a.Name == "Girokonto").Closing, y27.Accounts.Single(a => a.Name == "Girokonto").Opening);
    }

    [Fact]
    public void Balance_difference_and_blockers()
    {
        var s = YearStatement.Compute(2026, [Bank, Box], Entries, closed: false);
        var bank = s.Accounts.Single(a => a.Kind == AccountKind.Bank);
        var box = s.Accounts.Single(a => a.Kind == AccountKind.Cash);
        Assert.Equal(-2.5m, BalanceCheck.Difference(1367.5m, 1370m));

        // Bank balance missing blocks, cash count is optional.
        var missing = BalanceCheck.Blockers(2026, [BalanceCheck.Line(bank, null, null), BalanceCheck.Line(box, null, null)]);
        Assert.Single(missing);
        Assert.Contains("Girokonto", missing[0]);

        var check = new YearEndBalance { AccountId = bank.AccountId, Year = 2026, StatementBalance = 1367.5m };
        var line = BalanceCheck.Line(bank, check, null);
        Assert.Equal(-2.5m, line.Difference);
        Assert.False(line.Ok);
        Assert.Contains("-2,50", Assert.Single(BalanceCheck.Blockers(2026, [line])));

        check.AcknowledgedDifference = -2.5m;
        check.AcknowledgedNote = "Spesen im Jänner nachgebucht";
        Assert.True(BalanceCheck.Line(bank, check, null).Ok);
        Assert.Empty(BalanceCheck.Blockers(2026, [BalanceCheck.Line(bank, check, null)]));

        // A different difference voids the acknowledgement.
        check.StatementBalance = 1360m;
        Assert.False(BalanceCheck.Line(bank, check, null).Acknowledged);
        check.StatementBalance = 1370m;
        Assert.True(BalanceCheck.Line(bank, check, null).Ok);
        // A recorded cash count with a difference blocks as well.
        Assert.Single(BalanceCheck.Blockers(2026, [BalanceCheck.Line(box, new YearEndBalance { StatementBalance = 160m }, null)]));
    }

    [Fact]
    public void Year_statement_pdf_renders()
    {
        var s = YearStatement.Compute(2026, [Bank, Box], Entries, closed: false);
        var checks = s.Accounts.Select(a => BalanceCheck.Line(a, null, null)).ToList();
        var at = new DateTimeOffset(2027, 1, 15, 10, 0, 0, TimeSpan.Zero);
        var pdf = YearStatementPdf.Render(new ClubOptions { Name = "Musterverein" }, s, checks, at);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.True(pdf.Length > 2000);

        var text = YearStatementPdf.PlainText(new ClubOptions { Name = "Musterverein" }, s, checks, at);
        Assert.Contains("Einnahmen-Ausgaben-Rechnung 2026", text);
        Assert.Contains("Mitgliedsbeiträge", text);
        Assert.Contains(1370m.ToString("#,##0.00", System.Globalization.CultureInfo.GetCultureInfo("de-AT")) + " €", text);
        Assert.Contains("nicht erfasst", text);
        Assert.Contains("1 Buchung(en) im Entwurf", text);
    }

    [Fact]
    public void Audit_report_pdf_renders()
    {
        var s = YearStatement.Compute(2026, [Bank, Box], Entries, closed: true);
        var report = new AuditReport
        {
            Year = 2026, Date = new DateOnly(2027, 2, 10), Auditors = "Erika Prüferin, Max Prüfer",
            Result = "Die Kassa wurde ordnungsgemäß geführt.", Recommendation = DischargeRecommendation.Recommended,
        };
        FindingDto[] findings =
        [
            new(Guid.NewGuid(), 2026, "Beleg für Material fehlt.", null, new(new DateOnly(2026, 3, 1), -80m, "Material", "Baumarkt", "Kabel"),
                FindingStatus.Resolved, "pruefer", DateTimeOffset.UnixEpoch, "Beleg nachgereicht.", "kassier", DateTimeOffset.UnixEpoch, "pruefer", DateTimeOffset.UnixEpoch),
        ];
        var pdf = AuditReportPdf.Render(new ClubOptions { Name = "Musterverein" }, report, s, findings);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));

        var text = AuditReportPdf.PlainText(new ClubOptions { Name = "Musterverein" }, report, s, findings);
        Assert.Contains("Prüfbericht 2026", text);
        Assert.Contains("Erika Prüferin", text);
        Assert.Contains("Beleg nachgereicht.", text);
        Assert.Contains("empfehlen der Generalversammlung die Entlastung", text);
        Assert.DoesNotContain("Achtung", text);
        Assert.Contains("Achtung: Noch nicht abgeschlossen.", AuditReportPdf.PlainText(new ClubOptions { Name = "Musterverein" }, report, s, findings, "Noch nicht abgeschlossen."));
    }

    [Fact]
    public void Camt053_closing_balance_is_read()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <Document xmlns="urn:iso:std:iso:20022:tech:xsd:camt.053.001.08">
              <BkToCstmrStmt><Stmt>
                <Acct><Id><IBAN>AT611904300234573201</IBAN></Id></Acct>
                <Bal><Tp><CdOrPrtry><Cd>OPBD</Cd></CdOrPrtry></Tp><Amt Ccy="EUR">100.00</Amt><CdtDbtInd>CRDT</CdtDbtInd><Dt><Dt>2026-12-30</Dt></Dt></Bal>
                <Bal><Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp><Amt Ccy="EUR">1234.56</Amt><CdtDbtInd>CRDT</CdtDbtInd><Dt><Dt>2026-12-31</Dt></Dt></Bal>
                <Ntry><Amt Ccy="EUR">5.00</Amt><CdtDbtInd>DBIT</CdtDbtInd><Sts><Cd>BOOK</Cd></Sts><BookgDt><Dt>2026-12-31</Dt></BookgDt></Ntry>
              </Stmt><Stmt>
                <Acct><Id><IBAN>AT611904300234573201</IBAN></Id></Acct>
                <Bal><Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp><Amt Ccy="EUR">20.00</Amt><CdtDbtInd>DBIT</CdtDbtInd><Dt><Dt>2027-01-02</Dt></Dt></Bal>
              </Stmt></BkToCstmrStmt>
            </Document>
            """;
        var balances = Camt053.ParseClosingBalances(new MemoryStream(Encoding.UTF8.GetBytes(xml)));
        Assert.Equal(2, balances.Count);
        Assert.Equal(new StatementBalance("AT611904300234573201", new DateOnly(2026, 12, 31), 1234.56m), balances[0]);
        Assert.Equal(-20m, balances[1].Amount);
    }
}

[Trait("Category", "Integration")]
public class YearEndIntegrationTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly ClubOptions Club = new() { Name = "Musterverein", Iban = "AT611904300234573201", ApprovalThreshold = 100m };

    internal static Task<VereinsDb> NewDbAsync(PostgresFixture pg, ICurrentActor actor, TimeProvider clock)
    {
        var connection = pg.NewDatabase("y");
        var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(connection).UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(actor, clock)).Options);
        return Task.FromResult(db);
    }

    [Fact]
    public async Task Closing_needs_a_matching_or_acknowledged_bank_balance()
    {
        var clock = new FixedClock(new DateTimeOffset(2027, 1, 10, 10, 0, 0, TimeSpan.Zero));
        var actor = new SwitchableActor("kassier");
        var db = await NewDbAsync(pg, actor, clock);
        var bank = new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningBalance = 500m, OpeningDate = new DateOnly(2026, 1, 1), IsMainBank = true };
        db.CashAccounts.Add(bank);
        await db.SaveChangesAsync();
        var cash = new CashService(db, actor, clock, Options.Create(Club));
        var yearEnd = new YearEndService(db, actor, clock);
        await cash.AddAsync(new(bank.Id, new DateOnly(2026, 6, 1), -40m, "Material", null, "Kabel", null));

        var ex = await Assert.ThrowsAsync<DomainException>(() => cash.CloseAsync(2026));
        Assert.Contains("Kontoauszugsstand", ex.Message);

        // The closing balance of an imported statement is offered as suggestion.
        await yearEnd.RecordStatementBalancesAsync([new("AT611904300234573201", new DateOnly(2026, 12, 31), 455m)]);
        await yearEnd.RecordStatementBalancesAsync([new("AT611904300234573201", new DateOnly(2026, 12, 31), 455m)]);
        Assert.Equal(1, await db.BankStatementBalances.CountAsync());
        var line = Assert.Single(await yearEnd.BalanceCheckAsync(2026));
        Assert.Equal(new ImportedBalance(new DateOnly(2026, 12, 31), 455m), line.Imported);
        Assert.Null(line.StatementBalance);

        var recorded = await yearEnd.RecordAsync(2026, bank.Id, new(null, UseImported: true));
        Assert.Equal(BalanceSource.Camt053, recorded.Source);
        Assert.Equal(-5m, recorded.Difference);
        ex = await Assert.ThrowsAsync<DomainException>(() => cash.CloseAsync(2026));
        Assert.Contains("Differenz", ex.Message);

        await Assert.ThrowsAsync<DomainException>(() => yearEnd.AcknowledgeAsync(2026, bank.Id, " "));
        await yearEnd.AcknowledgeAsync(2026, bank.Id, "Bankspesen Dezember erst im Jänner belegt");
        // A booking changes the difference, so the acknowledgement no longer applies.
        await cash.AddAsync(new(bank.Id, new DateOnly(2026, 12, 31), -2m, "Bankspesen", "Bank", "Spesen", null));
        Assert.False(Assert.Single(await yearEnd.BalanceCheckAsync(2026)).Acknowledged);
        await Assert.ThrowsAsync<DomainException>(() => cash.CloseAsync(2026));

        await cash.AddAsync(new(bank.Id, new DateOnly(2026, 12, 31), -3m, "Bankspesen", "Bank", "Spesen", null));
        Assert.True(Assert.Single(await yearEnd.BalanceCheckAsync(2026)).Ok);
        await cash.CloseAsync(2026);

        await Assert.ThrowsAsync<DomainException>(() => yearEnd.RecordAsync(2026, bank.Id, new(400m, false)));
        var audit = await db.AuditEntries.Where(a => a.Entity == nameof(YearEndBalance)).ToListAsync();
        Assert.Equal(2, audit.Count); // recorded, acknowledged
        Assert.Contains(audit, a => a.Changes.Contains("Bankspesen Dezember"));
        Assert.Null(await AuditChain.FirstBrokenAsync(db));
    }
}
