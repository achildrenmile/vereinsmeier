using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

/// <summary>UC-F-02, UC-F-04 and UC-K-01: importing without surprises and taking mistakes back.</summary>
[Trait("Category", "Integration")]
public class PaymentCorrectionTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly DateOnly Day = new(2026, 12, 10);

    private async Task<(TestDatabase T, FeeClaim Claim, CashAccount Bank, CashAccount Box)> SetupAsync()
    {
        var t = await TestDatabase.CreateAsync(pg);
        var bank = await t.AddAsync(new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningDate = new(2025, 1, 1), IsMainBank = true });
        var box = await t.AddAsync(new CashAccount { Name = "Handkassa", Kind = AccountKind.Cash, OpeningDate = new(2025, 1, 1) });
        var member = await t.AddAsync(new Member { FirstName = "Anna", LastName = "Musterfrau", Email = "anna@example.org", Number = 1, Status = MemberStatus.Active });
        var claim = await t.AddAsync(new FeeClaim { MemberId = member.Id, Year = 2027, Category = "single", Amount = 30m, DueDate = new(2027, 1, 31), Reference = "MV-2027-0001" });
        return (t, claim, bank, box);
    }

    private static BankTransaction Credit(string id, string text = "MV-2027-0001", decimal amount = 30m, DateOnly? on = null) =>
        new() { ExternalId = id, BookingDate = on ?? Day, Amount = amount, CounterpartyName = "Konto Test", RemittanceInfo = text };

    private static async Task<T> DoAsync<T>(TestDatabase t, Func<VereinsDb, Task<T>> work)
    {
        await using var db = t.Db();
        return await work(db);
    }

    private static Task DoAsync(TestDatabase t, Func<VereinsDb, Task> work) => DoAsync(t, async db => { await work(db); return 0; });

    private static async Task RefusedAsync(TestDatabase t, string message, Func<VereinsDb, Task> work) =>
        Assert.Contains(message, (await Assert.ThrowsAsync<DomainException>(() => DoAsync(t, work))).Message);

    private static Task<FeeClaim> ClaimAsync(TestDatabase t) => t.ReadAsync(db => db.FeeClaims.SingleAsync());
    private static Task CloseAsync(TestDatabase t, int year) => t.AddAsync(new FiscalYear { Year = year, ClosedAt = t.Clock.Now, ClosedBy = "praesident" });

    [Fact]
    public async Task An_assignment_is_taken_back_with_its_reason()
    {
        var (t, claim, _, _) = await SetupAsync();
        await DoAsync(t, db => t.Fees(db).ImportAsync([Credit("a")]));
        var line = await t.ReadAsync(db => db.BankTransactions.SingleAsync());
        await RefusedAsync(t, "Begründung", db => t.Corrections(db).UnassignAsync(line.Id, " "));
        Assert.Equal(ClaimStatus.Paid, (await ClaimAsync(t)).Status);

        await DoAsync(t, db => t.Corrections(db).UnassignAsync(line.Id, "Falsches Mitglied"));

        var after = await ClaimAsync(t);
        Assert.Equal((ClaimStatus.Open, 0m), (after.Status, after.PaidAmount));
        var entry = await t.ReadAsync(db => db.CashEntries.SingleAsync());
        Assert.Equal((CashCategories.Uncategorized, null, 30m), (entry.Category, entry.FeeClaimId, entry.Amount));
        Assert.Equal(line.Id, Assert.Single(await DoAsync(t, db => t.Fees(db).WaitingAsync())).Id);
        var audit = await t.ReadAsync(db => db.AuditEntries.Where(a => a.Entity == nameof(PaymentCorrection)).SingleAsync());
        Assert.DoesNotContain("Falsches Mitglied", audit.Changes); // free text stays out of the permanent log
        Assert.Contains("Falsches Mitglied", Assert.Single((await DoAsync(t, db => t.Corrections(db).ForClaimAsync(claim.Id))).Corrections));
        await RefusedAsync(t, "keinem Beitrag", db => t.Corrections(db).UnassignAsync(line.Id, "nochmal"));
    }

    [Fact]
    public async Task Taking_an_assignment_back_restores_category_and_write_off()
    {
        var (t, claim, _, _) = await SetupAsync();
        await DoAsync(t, db => t.Fees(db).ImportAsync([Credit("a", "ohne Text")]));
        var (line, entry) = await t.ReadAsync(async db => (await db.BankTransactions.SingleAsync(), await db.CashEntries.SingleAsync()));
        await DoAsync(t, db => t.Cash(db).CategorizeAsync(entry.Id, "Spenden", null));
        await t.AddAsync(new ClaimWriteOff { ClaimId = claim.Id, Amount = 30m, Reason = "Uneinbringlich", By = "praesident", At = t.Clock.Now });
        await DoAsync(t, db => db.FeeClaims.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, ClaimStatus.Cancelled)));
        await DoAsync(t, db => new ClaimWriteOffService(db, new SwitchableActor("kassier"), t.Clock).AssignLatePaymentAsync(line.Id, claim.Id));
        Assert.Equal(ClaimStatus.Paid, (await ClaimAsync(t)).Status);
        // The category of a fee follows from the assignment.
        await RefusedAsync(t, "Zuordnung auf", db => t.Cash(db).CategorizeAsync(entry.Id, "Spenden", null));

        await DoAsync(t, db => t.Corrections(db).UnassignAsync(line.Id, "War doch eine Spende"));

        Assert.Equal(ClaimStatus.Cancelled, (await ClaimAsync(t)).Status);
        Assert.Equal("Spenden", (await t.ReadAsync(db => db.CashEntries.SingleAsync())).Category);
    }

    [Fact]
    public async Task The_books_of_a_closed_year_refuse_the_correction()
    {
        var (t, claim, _, box) = await SetupAsync();
        await DoAsync(t, db => t.Fees(db).ImportAsync([Credit("a", amount: 10m)]));
        var payment = await DoAsync(t, db => t.Payments(db).RecordAsync(claim.Id, new(PaymentKind.Cash, Day, 5m, null, null, null)));
        var line = await t.ReadAsync(db => db.BankTransactions.SingleAsync());
        await CloseAsync(t, 2026);

        await RefusedAsync(t, "2026 ist abgeschlossen", db => t.Corrections(db).UnassignAsync(line.Id, "Fehler"));
        await RefusedAsync(t, "2026 ist abgeschlossen", db => t.Corrections(db).VoidPaymentAsync(payment.Id, "Fehler"));
        await RefusedAsync(t, "2026 ist abgeschlossen", db => t.Voids(db).VoidAsync(payment.CashEntryId!.Value, "Fehler"));
        Assert.Equal(15m, (await ClaimAsync(t)).PaidAmount);
        Assert.Equal(15m, await t.ReadAsync(db => db.CashEntries.Where(e => e.Status == EntryStatus.Approved).SumAsync(e => e.Amount)));
    }

    [Fact]
    public async Task A_recorded_transfer_and_its_bank_line_count_once()
    {
        var (t, claim, _, _) = await SetupAsync();
        var p = await DoAsync(t, db => t.Payments(db).RecordAsync(claim.Id, new(PaymentKind.Bank, Day.AddDays(-2), 10m, null, null, null)));

        var r = await DoAsync(t, db => t.Fees(db).ImportAsync([Credit("a", amount: 10m)]));

        Assert.Equal((1, 1), (r.Matched, r.Linked));
        var after = await ClaimAsync(t);
        Assert.Equal((10m, ClaimStatus.Open), (after.PaidAmount, after.Status));
        var line = await t.ReadAsync(db => db.BankTransactions.SingleAsync());
        Assert.Equal(line.Id, (await t.ReadAsync(db => db.FeePayments.SingleAsync())).BankTransactionId);
        await RefusedAsync(t, "zuerst diese Zuordnung", db => t.Corrections(db).VoidPaymentAsync(p.Id, "Fehler"));

        // Taking the link back leaves the recorded payment.
        await DoAsync(t, db => t.Corrections(db).UnassignAsync(line.Id, "Andere Zahlung"));
        Assert.Equal(10m, (await ClaimAsync(t)).PaidAmount);
        await DoAsync(t, db => t.Corrections(db).VoidPaymentAsync(p.Id, "Doppelt erfasst"));
        Assert.Equal(0m, (await ClaimAsync(t)).PaidAmount);
        await RefusedAsync(t, "storniert", db => t.Payments(db).LinkBankTransactionAsync(line.Id, p.Id));
        await RefusedAsync(t, "bereits storniert", db => t.Corrections(db).VoidPaymentAsync(p.Id, "nochmal"));
    }

    [Fact]
    public async Task Without_a_main_account_nothing_is_read_and_one_can_be_chosen_later()
    {
        var (t, _, bank, box) = await SetupAsync();
        await DoAsync(t, db => db.CashAccounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.IsMainBank, false)));
        await RefusedAsync(t, "Hauptkonto", db => t.Fees(db).ImportAsync([Credit("a")]));
        Assert.False(await t.ReadAsync(db => db.BankTransactions.AnyAsync()));

        await RefusedAsync(t, "Bankkonto", db => t.Cash(db).SetMainBankAsync(box.Id));
        await DoAsync(t, db => t.Cash(db).SetMainBankAsync(bank.Id));
        Assert.Equal(1, (await DoAsync(t, db => t.Fees(db).ImportAsync([Credit("a")]))).New);
        Assert.Equal(bank.Id, (await t.ReadAsync(db => db.CashEntries.SingleAsync())).AccountId);

        var second = await t.AddAsync(new CashAccount { Name = "Sparkonto", Kind = AccountKind.Bank, OpeningDate = new(2026, 1, 1) });
        await RefusedAsync(t, "schon Kontoauszüge", db => t.Cash(db).SetMainBankAsync(second.Id));
        Assert.Equal(bank.Id, (await t.ReadAsync(db => db.CashAccounts.SingleAsync(a => a.IsMainBank))).Id);
    }

    [Fact]
    public async Task Lines_of_a_closed_year_are_reported()
    {
        var (t, claim, _, _) = await SetupAsync();
        await CloseAsync(t, 2025);
        var r = await DoAsync(t, db => t.Fees(db).ImportAsync([Credit("a", "x", 5m, new(2025, 12, 30)), Credit("b", "y", -3m, new(2025, 12, 31)), Credit("c", "z", 7m)]));
        Assert.Equal((2, 3), (r.SkippedClosed, r.New));
        Assert.Equal([2025], r.ClosedYears);
        Assert.Equal(1, await t.ReadAsync(db => db.CashEntries.CountAsync()));

        // Assigned later: the claim is paid, the books stay, and the person is told.
        var old = await t.ReadAsync(db => db.BankTransactions.SingleAsync(x => x.ExternalId == "a"));
        Assert.Contains("2025 ist abgeschlossen", await DoAsync(t, db => t.Fees(db).AssignAsync(old.Id, claim.Id)));
        // Nothing in the closed books depends on it, so it can be taken back.
        await DoAsync(t, db => t.Corrections(db).UnassignAsync(old.Id, "Fehler"));
        Assert.Equal(0m, (await ClaimAsync(t)).PaidAmount);
    }

    [Fact]
    public async Task More_than_the_open_amount_needs_a_confirmation()
    {
        var (t, claim, _, _) = await SetupAsync();
        await DoAsync(t, db => t.Fees(db).ImportAsync([Credit("a", amount: 50m)]));
        var line = Assert.Single(await DoAsync(t, db => t.Fees(db).WaitingAsync()));
        Assert.Contains("nur 30,00 €", line.Reason);
        await RefusedAsync(t, "höher als der offene Betrag", db => t.Fees(db).AssignAsync(line.Id, claim.Id));
        Assert.Null(await DoAsync(t, db => t.Fees(db).AssignAsync(line.Id, claim.Id, overpaid: true)));
        Assert.Equal(50m, (await ClaimAsync(t)).PaidAmount);
    }

    [Fact]
    public async Task A_credit_marked_as_no_fee_leaves_the_queue_and_can_come_back()
    {
        var (t, claim, _, _) = await SetupAsync();
        await DoAsync(t, db => t.Fees(db).ImportAsync([Credit("a", "Danke", 100m)]));
        var line = await t.ReadAsync(db => db.BankTransactions.SingleAsync());
        await RefusedAsync(t, "Kategorie", db => t.Corrections(db).MarkNoFeeAsync(line.Id, new(" ", null)));
        await RefusedAsync(t, "Begründung", db => t.Corrections(db).MarkNoFeeAsync(line.Id, new(CashCategories.Fees, null)));

        await DoAsync(t, db => t.Corrections(db).MarkNoFeeAsync(line.Id, new("Spenden", "Weihnachtsspende")));

        Assert.Empty(await DoAsync(t, db => t.Fees(db).WaitingAsync()));
        Assert.Equal("Spenden", (await t.ReadAsync(db => db.CashEntries.SingleAsync())).Category);
        var marked = Assert.Single(await DoAsync(t, db => t.Corrections(db).NoFeeAsync()));
        Assert.Equal(("Spenden", "Weihnachtsspende", "kassier"), (marked.Category, marked.Reason, marked.By));
        await RefusedAsync(t, "bereits zugeordnet", db => t.Fees(db).AssignAsync(line.Id, claim.Id, overpaid: true));

        await RefusedAsync(t, "Begründung", db => t.Corrections(db).UndoNoFeeAsync(line.Id, null));
        await DoAsync(t, db => t.Corrections(db).UndoNoFeeAsync(line.Id, "Irrtum"));
        Assert.Single(await DoAsync(t, db => t.Fees(db).WaitingAsync()));
        Assert.Equal(CashCategories.Uncategorized, (await t.ReadAsync(db => db.CashEntries.SingleAsync())).Category);
        Assert.Equal(2, await t.ReadAsync(db => db.AuditEntries.CountAsync(a => a.Entity == nameof(PaymentCorrection))));
    }

    [Fact]
    public async Task The_same_period_from_another_file_format_asks_first()
    {
        var (t, _, _, _) = await SetupAsync();
        await DoAsync(t, db => t.Fees(db).ImportAsync([Credit("csv:1", "x", 5m), Credit("csv:2", "y", 5m)]));
        BankTransaction[] Camt() => [Credit("ref-1", "x", 5m), Credit("ref-2", "y", 5m), Credit("ref-3", "z", 5m)];

        // Two stored lines stand for two of the three equal ones.
        var asked = await DoAsync(t, db => t.Fees(db).ImportAsync(Camt()));
        Assert.Equal((0, 2), (asked.New, asked.Similar.Count));
        Assert.Equal(2, await t.ReadAsync(db => db.BankTransactions.CountAsync()));

        Assert.Equal(1, (await DoAsync(t, db => t.Fees(db).ImportAsync(Camt(), SimilarLines.Skip))).New);
        Assert.Equal(2, (await DoAsync(t, db => t.Fees(db).ImportAsync(Camt(), SimilarLines.Import))).New);
        // The same file again is known by its ids.
        Assert.Equal((0, 0), await DoAsync(t, async db => { var r = await t.Fees(db).ImportAsync(Camt()); return (r.New, r.Similar.Count); }));
    }

    [Fact]
    public async Task Lines_stored_under_the_former_id_are_still_known()
    {
        var (t, _, _, _) = await SetupAsync();
        await DoAsync(t, db => t.Fees(db).ImportAsync([Credit("E2E", "Dauerauftrag", 5m)]));
        BankTransaction Now(DateOnly on) { var x = Credit($"E2E|{on:yyyy-MM-dd}|5.00", "Dauerauftrag", 5m, on); x.FormerExternalId = "E2E"; return x; }
        var r = await DoAsync(t, db => t.Fees(db).ImportAsync([Now(Day), Now(Day.AddDays(1))]));
        Assert.Equal((1, 1), (r.New, r.Duplicates)); // the next month of a standing order is new
    }

    [Fact]
    public async Task A_voided_cash_payment_opens_the_claim_and_leaves_the_books_correct()
    {
        var (t, claim, _, box) = await SetupAsync();
        var receipt = await t.AddAsync(new Receipt { Sha256 = "x", OriginalFileName = "q.jpg", ContentType = "image/jpeg", StorageKey = "k" });
        var p = await DoAsync(t, db => t.Payments(db).RecordAsync(claim.Id, new(PaymentKind.Cash, Day, 30m, null, null, receipt.Id)));

        Assert.False((await DoAsync(t, db => t.Corrections(db).VoidPaymentAsync(p.Id, "Falsches Mitglied"))).Pending);

        var after = await ClaimAsync(t);
        Assert.Equal((0m, ClaimStatus.Open), (after.PaidAmount, after.Status));
        var e = await t.ReadAsync(db => db.CashEntries.SingleAsync());
        Assert.Equal((EntryStatus.Voided, 30m, "Falsches Mitglied", "kassier", null), (e.Status, e.Amount, e.VoidReason, e.VoidedBy, e.ReceiptId));
        Assert.NotNull(e.VoidedAt);
        await DoAsync(t, async db =>
        {
            var report = await t.Cash(db).ReportAsync(2026);
            Assert.Equal((0m, 0m), (report.Income, report.Accounts.Single(a => a.AccountId == box.Id).Closing));
            Assert.Contains("storniert am", System.Text.Encoding.UTF8.GetString(await t.Cash(db).ExportCsvAsync(2026)));
            Assert.Contains("Falsches Mitglied", Assert.Single((await t.Corrections(db).ForClaimAsync(claim.Id)).Payments, l => l.Voided).Note);
        });
        await RefusedAsync(t, "storniert", db => t.Cash(db).CategorizeAsync(e.Id, "Spenden", null));
        await RefusedAsync(t, "storniert", db => t.Voids(db).VoidAsync(e.Id, "nochmal"));
        Assert.Null(await t.ReadAsync(db => AuditChain.FirstBrokenAsync(db)));
    }

    [Fact]
    public async Task Drafts_go_alone_and_bank_lines_never()
    {
        var (t, _, bank, box) = await SetupAsync();
        var draft = await DoAsync(t, db => t.Cash(db).AddAsync(new(box.Id, Day, -500m, "Material", null, "Tippfehler", null)));
        Assert.Equal(EntryStatus.Draft, draft.Status);
        await RefusedAsync(t, "Begründung", db => t.Voids(db).VoidAsync(draft.Id, ""));
        Assert.Equal(EntryStatus.Voided, (await DoAsync(t, db => t.Voids(db).VoidAsync(draft.Id, "Tippfehler"))).Status);

        await DoAsync(t, db => t.Fees(db).ImportAsync([Credit("a", "x", 5m)]));
        var line = await t.ReadAsync(db => db.CashEntries.SingleAsync(e => e.BankTransactionId != null));
        await RefusedAsync(t, "Kontoauszug", db => t.Voids(db).VoidAsync(line.Id, "Fehler"));
    }

    [Theory]
    [InlineData(-250)]
    [InlineData(250)]
    public async Task A_booked_amount_above_the_limit_counts_until_the_Praesidium_agrees(int amount)
    {
        var (t, _, _, box) = await SetupAsync();
        await DoAsync(t, db => Officers.AddAsync(db, ("paula", "Präsident"), ("vera", "Vizepräsident"), ("kassier", "Kassier")));
        var e = await DoAsync(t, db => t.Cash(db).AddAsync(new(box.Id, Day, amount, "Material", null, "Antenne", null)));
        if (amount < 0) foreach (var who in new[] { "vera", "paula" }) await DoAsync(t, db => t.Approvals(db, who).ApproveAsync(e.Id));
        Task<CashEntry> Read() => t.ReadAsync(db => db.CashEntries.SingleAsync());

        Assert.True((await DoAsync(t, db => t.Voids(db).VoidAsync(e.Id, "Doppelt"))).VoidPending);
        Assert.Equal(EntryStatus.Approved, (await Read()).Status);
        await RefusedAsync(t, "Storno beantragt", db => t.Cash(db).CategorizeAsync(e.Id, "Spenden", null));
        await DoAsync(t, db => t.Approvals(db, "vera").ApproveAsync(e.Id));
        Assert.Equal(EntryStatus.Approved, (await Read()).Status);

        // Withdrawn and asked again: the approval of the first request does not count.
        await DoAsync(t, db => t.Voids(db).WithdrawAsync(e.Id));
        await DoAsync(t, db => t.Voids(db, "paula").VoidAsync(e.Id, "Doppelt"));
        await RefusedAsync(t, "Den eigenen Storno", db => t.Approvals(db, "paula").ApproveAsync(e.Id));
        Assert.Equal("Void", (await DoAsync(t, db => t.Approvals(db, "vera").ListAsync(null))).Items.Single().State);
        await DoAsync(t, db => t.Approvals(db, "vera").ApproveAsync(e.Id));
        Assert.Equal(EntryStatus.Voided, (await Read()).Status);
        Assert.Empty((await DoAsync(t, db => t.Approvals(db, "vera").ListAsync(2026))).Items);
    }

    [Fact]
    public async Task Voided_lines_count_the_same_on_the_cash_page_in_the_csv_and_in_the_pdf()
    {
        var (t, _, _, box) = await SetupAsync();
        Task<CashEntry> Book(decimal amount, string category, string text) => DoAsync(t, db => t.Cash(db).AddAsync(new(box.Id, Day, amount, category, null, text, null)));
        await Book(40m, "Spenden", "bleibt");
        await Book(-15m, "Material", "bleibt auch");
        await DoAsync(t, async db => await t.Voids(db).VoidAsync((await Book(7m, "Flohmarkt", "falsch")).Id, "Fehler"));
        await DoAsync(t, async db => await t.Voids(db).VoidAsync((await Book(-9m, CashCategories.Uncategorized, "auch falsch")).Id, "Fehler"));
        // Above the limit: only asked for, so it still counts everywhere.
        Assert.True((await DoAsync(t, async db => await t.Voids(db).VoidAsync((await Book(300m, "Spenden", "beantragt")).Id, "Doppelt"))).VoidPending);

        await using var db = t.Db();
        var report = await t.Cash(db).ReportAsync(2026);
        Assert.Equal((340m, 15m, 325m), (report.Income, report.Expense, report.Result));
        Assert.Equal((0, 1), (report.Uncategorized, report.WithoutReceipt)); // a voided line is no open point

        var yearEnd = new YearEndService(db, new SwitchableActor("kassier"), t.Clock);
        var statement = await yearEnd.StatementAsync(2026);
        Assert.Equal((report.Income, report.Expense, report.Result), (statement.Income, statement.Expense, statement.Result));
        Assert.Equal(report.Accounts.Select(a => (a.AccountId, a.Closing)), statement.Accounts.Select(a => (a.AccountId, a.Closing)));
        var pdf = Vereinsmeier.Api.Documents.YearStatementPdf.PlainText(t.Club, statement, await yearEnd.BalanceCheckAsync(2026), t.Clock.Now);
        Assert.Contains("340,00", pdf);
        Assert.Contains("325,00", pdf);
        Assert.DoesNotContain("Flohmarkt", pdf);

        var rows = System.Text.Encoding.UTF8.GetString(await t.Cash(db).ExportCsvAsync(2026)).Trim().Split('\n').Skip(1).Select(l => l.Split(';')).ToList();
        Assert.Equal(5, rows.Count);
        Assert.Equal(2, rows.Count(r => r[7] == "storniert"));
        Assert.Equal(report.Result, rows.Where(r => r[7] == "freigegeben").Sum(r => decimal.Parse(r[2], System.Globalization.CultureInfo.GetCultureInfo("de-AT"))));
    }

    [Fact]
    public async Task A_year_is_closed_only_after_its_end_and_without_open_requests()
    {
        var (t, _, bank, box) = await SetupAsync();
        await RefusedAsync(t, "noch nicht vorbei", db => t.Cash(db).CloseAsync(2026));
        var e = await DoAsync(t, db => t.Cash(db).AddAsync(new(box.Id, Day, 500m, "Spenden", null, "Spende", null)));
        await DoAsync(t, db => t.Voids(db).VoidAsync(e.Id, "Doppelt"));
        t.Clock.Now = new(2026, 12, 31, 22, 30, 0, TimeSpan.Zero); // still 2026 in Austria
        await RefusedAsync(t, "noch nicht vorbei", db => t.Cash(db).CloseAsync(2026));
        t.Clock.Now = new(2026, 12, 31, 23, 30, 0, TimeSpan.Zero); // 2027 there
        await RefusedAsync(t, "Storno", db => t.Cash(db).CloseAsync(2026));
    }

    [Theory]
    [InlineData(2027, "2026-12-10", "Vergangenheit")]
    [InlineData(2027, "2028-02-28", "Beitragsjahr 2027")]
    [InlineData(2029, "2027-02-28", "Beitragsjahr 2029")]
    [InlineData(2027, "2026-12-11", null)]
    [InlineData(2027, "2027-02-28", null)]
    [InlineData(2026, "2027-01-31", null)] // a late run for the running year
    public async Task The_due_date_fits_the_year(int year, string due, string? error)
    {
        var (t, _, _, _) = await SetupAsync();
        await DoAsync(t, db => db.FeeClaims.ExecuteDeleteAsync());
        var date = DateOnly.Parse(due, System.Globalization.CultureInfo.InvariantCulture);
        if (error is null) Assert.Single(await DoAsync(t, db => t.Fees(db).CreateRunAsync(year, date)));
        else await RefusedAsync(t, error, db => t.Fees(db).CreateRunAsync(year, date));
    }

    [Fact]
    public async Task A_write_off_and_an_import_at_once_lose_nothing()
    {
        var (t, claim, _, _) = await SetupAsync();
        var errors = await t.AtOnceAsync(
            db => new ClaimWriteOffService(db, new SwitchableActor("praesident"), t.Clock).WriteOffAsync(claim.Id, new("Uneinbringlich", null)),
            db => t.Fees(db).ImportAsync([Credit("a", amount: 10m)]));
        Assert.All(errors, Assert.Null);
        var c = await ClaimAsync(t);
        // Either the part was there first and the rest was written off, or the credit waits because the claim is written off.
        var matched = await t.ReadAsync(db => db.BankTransactions.AnyAsync(x => x.MatchedClaimId != null));
        Assert.Equal((ClaimStatus.Cancelled, matched ? 10m : 0m), (c.Status, c.PaidAmount));
        Assert.Equal(matched ? 20m : 30m, (await t.ReadAsync(db => db.ClaimWriteOffs.SingleAsync())).Amount);
    }
}
