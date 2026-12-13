using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class RetentionRuleTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    [Fact]
    public void Personal_data_is_due_on_the_exit_date_plus_the_retention_months()
    {
        var due = RetentionRules.PersonalDataDueOn(MemberStatus.Left, D(2025, 12, 11), null, 12);
        Assert.Equal(D(2026, 12, 11), due);
        Assert.False(RetentionRules.IsDue(due, D(2026, 12, 10)));
        Assert.True(RetentionRules.IsDue(due, D(2026, 12, 11)));
        Assert.True(RetentionRules.IsDue(due, D(2027, 1, 1)));
    }

    [Fact]
    public void Month_ends_and_leap_days_clamp_to_the_last_day_of_the_month()
    {
        Assert.Equal(D(2025, 2, 28), RetentionRules.PersonalDataDueOn(MemberStatus.Left, D(2024, 2, 29), null, 12));
        Assert.Equal(D(2028, 2, 29), RetentionRules.PersonalDataDueOn(MemberStatus.Left, D(2027, 8, 31), null, 6));
        Assert.Equal(D(2026, 4, 30), RetentionRules.PersonalDataDueOn(MemberStatus.Left, D(2026, 1, 31), null, 3));
    }

    [Fact]
    public void Only_former_members_and_rejected_applicants_are_due()
    {
        Assert.Null(RetentionRules.PersonalDataDueOn(MemberStatus.Active, D(2020, 1, 1), null, 12));
        Assert.Null(RetentionRules.PersonalDataDueOn(MemberStatus.Applied, null, null, 12));
        Assert.Null(RetentionRules.PersonalDataDueOn(MemberStatus.Left, null, null, 12));
        Assert.Equal(D(2027, 3, 1), RetentionRules.PersonalDataDueOn(MemberStatus.Rejected, null, D(2026, 3, 1), 12));
        // Zero months: due on the exit day; negative values are treated as zero.
        Assert.Equal(D(2026, 6, 30), RetentionRules.PersonalDataDueOn(MemberStatus.Left, D(2026, 6, 30), null, 0));
        Assert.Equal(D(2026, 6, 30), RetentionRules.PersonalDataDueOn(MemberStatus.Left, D(2026, 6, 30), null, -5));
        Assert.False(RetentionRules.IsDue(null, D(2099, 1, 1)));
    }

    [Fact]
    public void Financial_records_are_kept_seven_years_after_the_end_of_their_calendar_year()
    {
        Assert.Equal(D(2034, 1, 1), RetentionRules.FinancialDueOn(D(2026, 1, 1), 7));
        Assert.Equal(D(2034, 1, 1), RetentionRules.FinancialDueOn(D(2026, 12, 31), 7));
        Assert.Equal(D(2035, 1, 1), RetentionRules.FinancialDueOn(D(2027, 1, 1), 7));
        Assert.False(RetentionRules.IsDue(RetentionRules.FinancialDueOn(D(2026, 12, 31), 7), D(2033, 12, 31)));
        // Longer periods are allowed, shorter ones fall back to the legal minimum.
        Assert.Equal(D(2037, 1, 1), RetentionRules.FinancialDueOn(D(2026, 5, 5), 10));
        Assert.Equal(D(2034, 1, 1), RetentionRules.FinancialDueOn(D(2026, 5, 5), 3));
    }
}

[Trait("Category", "Integration")]
public class RetentionTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly ClubOptions Club = new() { Name = "Musterverein", PersonalDataRetentionMonths = 12, FinancialRetentionYears = 7 };

    private Task<(VereinsDb Db, FixedClock Clock)> NewDbAsync()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero));
        var connection = pg.NewDatabase("r");
        var options = new DbContextOptionsBuilder<VereinsDb>()
            .UseNpgsql(connection)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(new SystemActor(), clock))
            .Options;
        return Task.FromResult((new VereinsDb(options), clock));
    }

    private static Member Person(int n, string last, MemberStatus status, DateOnly? exit) => new()
    {
        Number = n, FirstName = "Test", LastName = last, Email = $"{last.ToLowerInvariant()}@example.org", Phone = "+43 660 1111111",
        CallSign = "OE8TST", BirthDate = new DateOnly(1980, 5, 5), Street = "Weg 1", PostalCode = "9020", City = "Teststadt",
        Status = status, ExitDate = exit, ExitReason = exit is null ? null : ExitReason.Voluntary, AppliedOn = new DateOnly(2020, 1, 1),
    };

    [Fact]
    public async Task Former_members_are_anonymised_after_the_retention_period_and_bookings_stay()
    {
        var (db, clock) = await NewDbAsync();
        var gone = Person(1, "Gegangen", MemberStatus.Left, new DateOnly(2025, 12, 11));      // due today
        var owing = Person(2, "Schuldig", MemberStatus.Left, new DateOnly(2025, 6, 30));      // due, but open claim
        var recent = Person(3, "Kuerzlich", MemberStatus.Left, new DateOnly(2025, 12, 12));   // due tomorrow
        var active = Person(4, "Aktiv", MemberStatus.Active, null);
        db.Members.AddRange(gone, owing, recent, active);

        var claim = new FeeClaim { MemberId = gone.Id, Year = 2025, Category = "single", Amount = 30m, PaidAmount = 30m, Status = ClaimStatus.Paid, DueDate = new DateOnly(2025, 3, 1), Reference = "MV-2025-0001" };
        db.FeeClaims.Add(claim);
        db.FeeClaims.Add(new FeeClaim { MemberId = owing.Id, Year = 2025, Category = "single", Amount = 30m, DueDate = new DateOnly(2025, 3, 1), Reference = "MV-2025-0002" });
        var tx = new BankTransaction { ExternalId = "T1", BookingDate = new DateOnly(2025, 3, 5), Amount = 30m, CounterpartyName = "Test Gegangen", CounterpartyIban = "AT611904300234573201", RemittanceInfo = "MV-2025-0001", MatchedClaimId = claim.Id };
        db.BankTransactions.Add(tx);
        var account = new CashAccount { Name = "Bank", Kind = AccountKind.Bank, OpeningDate = new DateOnly(2025, 1, 1), IsMainBank = true };
        db.CashAccounts.Add(account);
        var entry = new CashEntry { AccountId = account.Id, Date = new DateOnly(2025, 3, 5), Amount = 30m, Category = CashCategories.Fees, Counterparty = "Test Gegangen", Text = "MV-2025-0001", BankTransactionId = tx.Id, FeeClaimId = claim.Id, Status = EntryStatus.Approved };
        db.CashEntries.Add(entry);
        var item = new InventoryItem { Number = 1, Name = "Messgerät" };
        db.InventoryItems.Add(item);
        db.Loans.Add(new Loan { ItemId = item.Id, MemberId = gone.Id, LentOn = new DateOnly(2025, 1, 1), DueOn = new DateOnly(2025, 2, 1), ReturnedOn = new DateOnly(2025, 1, 20) });
        db.SentMails.Add(new SentMail { At = clock.Now, To = "gegangen@example.org", Subject = "Beitrag", Kind = "fee-notice", RelatedId = claim.Id });
        db.SentMails.Add(new SentMail { At = clock.Now, To = "aktiv@example.org", Subject = "Beitrag", Kind = "fee-notice" });
        db.AccountLinks.Add(new AccountLink { Subject = "u-gone", Username = "u-gone", Email = "gegangen@example.org", MemberId = gone.Id, Status = LinkStatus.Confirmed });
        await db.SaveChangesAsync();

        var service = new RetentionService(db, clock, Options.Create(Club), NullLogger<RetentionService>.Instance);

        // Preview: what would happen today, and what is coming within a week.
        var preview = await service.PreviewAsync();
        Assert.Equal(2, preview.Count);
        Assert.Null(preview.Single(p => p.MemberId == gone.Id).BlockedBy);
        Assert.Equal("u-gone", preview.Single(p => p.MemberId == gone.Id).Login);
        Assert.Equal("Offene Beitragsforderung", preview.Single(p => p.MemberId == owing.Id).BlockedBy);
        var ahead = await service.PreviewAsync(7);
        Assert.False(ahead.Single(p => p.MemberId == recent.Id).Due);
        Assert.Equal("Gegangen", (await db.Members.AsNoTracking().SingleAsync(m => m.Id == gone.Id)).LastName);

        var result = await service.RunAsync();
        Assert.Equal(new RetentionRunResult(1, 0, 1), result);

        db.ChangeTracker.Clear();
        var anon = await db.Members.SingleAsync(m => m.Id == gone.Id);
        Assert.Equal(RetentionService.AnonymisedName, anon.FirstName);
        Assert.Equal("", anon.LastName);
        Assert.Equal("", anon.Email);
        Assert.Null(anon.Phone);
        Assert.Null(anon.CallSign);
        Assert.Null(anon.BirthDate);
        Assert.Null(anon.Street);
        Assert.Null(anon.City);
        Assert.NotNull(anon.AnonymisedAt);
        Assert.Equal(1, anon.Number);
        Assert.Equal(new DateOnly(2025, 12, 11), anon.ExitDate);
        Assert.Equal("Schuldig", (await db.Members.SingleAsync(m => m.Id == owing.Id)).LastName);
        Assert.Equal("Kuerzlich", (await db.Members.SingleAsync(m => m.Id == recent.Id)).LastName);
        Assert.Equal("Aktiv", (await db.Members.SingleAsync(m => m.Id == active.Id)).LastName);

        // Claims and amounts stay; within the BAO period the bank line keeps the payer.
        Assert.Equal(30m, (await db.FeeClaims.SingleAsync(c => c.Id == claim.Id)).PaidAmount);
        Assert.Equal("Test Gegangen", (await db.BankTransactions.SingleAsync()).CounterpartyName);
        Assert.Equal("", (await db.SentMails.SingleAsync(m => m.RelatedId == claim.Id)).To);
        Assert.Equal("aktiv@example.org", (await db.SentMails.SingleAsync(m => m.RelatedId == null)).To);
        Assert.Empty(await db.AccountLinks.ToListAsync());
        // The login at the identity provider still exists: it stays an open point.
        var login = await db.LoginRemovals.SingleAsync();
        Assert.Equal(("u-gone", "u-gone", LoginRemovalReason.Anonymised, null), (login.Subject, login.Username, login.Reason, login.ConfirmedOn));

        // One audit entry per anonymisation, without the old values.
        var audit = await db.AuditEntries.Where(a => a.EntityId == gone.Id && a.Action == AuditRedaction.Action).ToListAsync();
        var a = Assert.Single(audit);
        Assert.Contains("LastName", a.Changes);
        Assert.DoesNotContain("Gegangen", a.Changes);
        Assert.DoesNotContain("gegangen@example.org", a.Changes);
        var linkAudit = await db.AuditEntries.SingleAsync(x => x.Entity == nameof(AccountLink) && x.Action == "Deleted");
        Assert.DoesNotContain("gegangen@example.org", linkAudit.Changes);
        Assert.Null(await AuditChain.FirstBrokenAsync(db));

        // Idempotent.
        Assert.Equal(new RetentionRunResult(0, 0, 1), await service.RunAsync());

        // After 31 Dec 2032 (2025 + 7 years) the personal parts of the 2025 bookings go as well; amounts stay.
        clock.Now = new DateTimeOffset(2032, 12, 31, 10, 0, 0, TimeSpan.Zero);
        Assert.DoesNotContain(await service.PreviewAsync(), p => p.Action == RetentionService.ActionFinancial);
        clock.Now = new DateTimeOffset(2033, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var financial = Assert.Single(await service.PreviewAsync(), p => p.Action == RetentionService.ActionFinancial);
        Assert.Equal(2, financial.Records);
        var r2 = await service.RunAsync();
        Assert.Equal(2, r2.FinancialRecordsAnonymised);

        db.ChangeTracker.Clear();
        var bank = await db.BankTransactions.SingleAsync();
        Assert.Null(bank.CounterpartyName);
        Assert.Null(bank.CounterpartyIban);
        Assert.Null(bank.RemittanceInfo);
        Assert.Equal(30m, bank.Amount);
        Assert.Equal(claim.Id, bank.MatchedClaimId);
        var booking = await db.CashEntries.SingleAsync();
        Assert.Null(booking.Counterparty);
        Assert.Equal(RetentionService.AnonymisedBookingText, booking.Text);
        Assert.Equal(30m, booking.Amount);
        Assert.Equal(2, await db.AuditEntries.CountAsync(x => (x.Entity == nameof(BankTransaction) || x.Entity == nameof(CashEntry)) && x.Action == AuditRedaction.Action));
        Assert.DoesNotContain(await db.AuditEntries.Where(x => x.Action == AuditRedaction.Action).Select(x => x.Changes).ToListAsync(), c => c.Contains("Test Gegangen"));
        Assert.Null(await AuditChain.FirstBrokenAsync(db));
        Assert.Equal(0, (await service.RunAsync()).FinancialRecordsAnonymised);
    }

    [Fact]
    public async Task Rejected_applications_count_from_the_rejection_and_shared_household_mail_stays()
    {
        var (db, clock) = await NewDbAsync();
        var resolution = new Resolution { Body = ResolutionBody.Praesidium, Date = new DateOnly(2025, 12, 1), Number = 1, Title = "Ablehnung", Yes = 3, Outcome = ResolutionOutcome.Adopted };
        db.Resolutions.Add(resolution);
        var rejected = Person(0, "Abgelehnt", MemberStatus.Rejected, null);
        rejected.Number = null;
        rejected.ExitResolutionId = resolution.Id;
        var partner = Person(5, "Partner", MemberStatus.Active, null);
        partner.Email = rejected.Email;
        db.Members.AddRange(rejected, partner);
        db.SentMails.Add(new SentMail { At = clock.Now, To = rejected.Email, Subject = "Einladung", Kind = "invitation" });
        await db.SaveChangesAsync();

        var service = new RetentionService(db, clock, Options.Create(Club), NullLogger<RetentionService>.Instance);
        var p = Assert.Single(await service.PreviewAsync());
        Assert.Equal(new DateOnly(2026, 12, 1), p.DueOn);
        Assert.Equal(new DateOnly(2025, 12, 1), p.ReferenceDate);
        Assert.Equal(1, (await service.RunAsync()).MembersAnonymised);

        db.ChangeTracker.Clear();
        Assert.Equal("", (await db.Members.SingleAsync(m => m.Id == rejected.Id)).Email);
        // The partner shares the address; the unrelated mail keeps its recipient.
        Assert.Equal(partner.Email, (await db.SentMails.SingleAsync()).To);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Outbox_mails_about_the_person_are_deleted_and_the_mail_log_loses_the_name(bool sharedAddress)
    {
        var (db, clock) = await NewDbAsync();
        var gone = Person(1, "Gegangen", MemberStatus.Left, new DateOnly(2025, 12, 1));
        var other = Person(2, "Bleibt", MemberStatus.Active, null);
        if (sharedAddress) other.Email = gone.Email;
        db.Members.AddRange(gone, other);
        var claim = new FeeClaim { MemberId = gone.Id, Year = 2025, Category = "single", Amount = 30m, PaidAmount = 30m, Status = ClaimStatus.Paid, DueDate = new DateOnly(2025, 3, 1), Reference = "MV-2025-0001" };
        var otherClaim = new FeeClaim { MemberId = other.Id, Year = 2025, Category = "single", Amount = 30m, DueDate = new DateOnly(2025, 3, 1), Reference = "MV-2025-0002" };
        var item = new InventoryItem { Number = 1, Name = "Messgerät" };
        var loan = new Loan { ItemId = item.Id, MemberId = gone.Id, LentOn = new DateOnly(2025, 1, 1), DueOn = new DateOnly(2025, 2, 1), ReturnedOn = new DateOnly(2025, 1, 20) };
        var declaration = new Declaration { MemberId = gone.Id, Kind = DeclarationKind.Photo, Text = "Fotos", TextVersion = "1", GivenAt = clock.Now };
        var link = new AccountLink { Subject = "u-gone", Username = "u-gone", Email = gone.Email, MemberId = gone.Id, Status = LinkStatus.Confirmed };
        // The household application of somebody else names this person as well.
        var family = new MembershipApplication { Status = ApplicationStatus.Completed, MemberId = other.Id, FirstName = "Test", LastName = "Bleibt", Email = "familie@example.org", SubmittedAt = clock.Now };
        family.Household.Add(new ApplicationPerson { FirstName = "Test", LastName = "Gegangen", BirthDate = new DateOnly(1980, 5, 5), MemberId = gone.Id });
        db.AddRange(claim, otherClaim, item, loan, declaration, link, family);

        void Mail(string key, string to, string subject, Guid? related)
        {
            var o = new OutboxMail
            {
                CreatedAt = clock.Now, To = to, Subject = subject, Body = "Test Gegangen", MessageId = key, Kind = key, RelatedId = related, Status = OutboxStatus.Sent, SentAt = clock.Now,
                Attachments = [new OutboxAttachment { Name = "a.pdf", ContentType = "application/pdf", Content = [1] }],
            };
            db.OutboxMails.Add(o);
            db.SentMails.Add(new SentMail { At = clock.Now, To = to, Subject = subject, Kind = key, RelatedId = related, OutboxMailId = o.Id });
        }
        const string board = "praesident@example.org";
        Mail("member", board, "Nachweis läuft ab: Test Gegangen (01.01.2026)", gone.Id);
        Mail("claim", gone.Email, "Beitrag für Gegangen", claim.Id);
        Mail("loan", gone.Email, "Rückgabe, Test!", loan.Id);
        Mail("declaration", board, "Foto-Einwilligung widerrufen", declaration.Id);
        Mail("link", board, "Zugang", link.Id);
        Mail("household", "familie@example.org", "Willkommen", family.Id);
        Mail("address", gone.Email, "Einladung zur Generalversammlung", null);
        Mail("circular", board, "Umlaufbeschluss: Austritt TEST GEGANGEN", Guid.NewGuid());
        Mail("other", other.Email, "Beitrag Testlauf", otherClaim.Id);
        await db.SaveChangesAsync();

        await new RetentionService(db, clock, Options.Create(Club), NullLogger<RetentionService>.Instance).RunAsync();
        db.ChangeTracker.Clear();

        // A shared address keeps the mails that are not about this person.
        Assert.Equal(sharedAddress ? ["address", "circular", "other"] : ["circular", "other"], (await db.OutboxMails.Select(m => m.Kind!).ToListAsync()).Order());
        Assert.Equal(sharedAddress ? 3 : 2, await db.Set<OutboxAttachment>().CountAsync());
        var log = await db.SentMails.ToDictionaryAsync(m => m.Kind);
        Assert.Equal(9, log.Count);
        Assert.DoesNotContain(log.Values, m => m.Subject.Contains("Gegangen", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Nachweis läuft ab: Anonymisiert (01.01.2026)", log["member"].Subject);
        Assert.Equal((board, "", ""), (log["member"].To, log["claim"].To, log["loan"].To));
        Assert.Equal("Rückgabe, Anonymisiert!", log["loan"].Subject);
        Assert.Equal(sharedAddress ? other.Email : "", log["address"].To);
        Assert.Equal(("Beitrag Testlauf", other.Email), (log["other"].Subject, log["other"].To));
        Assert.Null(await AuditChain.FirstBrokenAsync(db));
    }

    [Fact]
    public async Task Mails_of_a_new_application_from_the_same_address_stay()
    {
        var (db, clock) = await NewDbAsync();
        var gone = Person(1, "Gegangen", MemberStatus.Left, new DateOnly(2025, 12, 1));
        var again = new MembershipApplication { FirstName = "Test", LastName = "Gegangen", Email = gone.Email, SubmittedAt = clock.Now };
        db.AddRange(gone, again);
        db.OutboxMails.Add(new OutboxMail { CreatedAt = clock.Now, To = gone.Email, Subject = "Bitte bestätigen", Body = "Link", MessageId = "x", RelatedId = again.Id });
        await db.SaveChangesAsync();
        Assert.Equal(1, (await new RetentionService(db, clock, Options.Create(Club), NullLogger<RetentionService>.Instance).RunAsync()).MembersAnonymised);
        Assert.Equal(1, await db.OutboxMails.CountAsync());
    }
}
