using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>Upgrades a database that already holds data, as in production.</summary>
[Trait("Category", "Integration")]
public class MigrationDataTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private VereinsDb NewDb()
    {
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "md" + Guid.NewGuid().ToString("N") };
        return new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(csb.ConnectionString).UseSnakeCaseNamingConvention().Options);
    }

    [Fact]
    public async Task Data_from_before_the_online_application_survives_the_upgrade()
    {
        await using var db = NewDb();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261211200858_DocsInventoryOcr");
        var (member, claim, tx, account, entry) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        const string categories = """[{"key":"single","label":"Einzel","amount":35}]""";
        const string templates = """{"feeNoticeSubject":"Eigener Betreff"}""";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO club_settings (id, name, iban, approval_threshold, fee_categories, dunning_levels, mail_templates, updated_at, updated_by)
            VALUES ({ClubSettings.SingletonId}, 'Testverein', 'AT611904300234573201', 100, {categories}, '[]',
                {templates}, now(), 'tester');
            INSERT INTO members (id, number, first_name, last_name, email, type, status, fee_category, applied_on)
            VALUES ({member}, 1, 'Anna', 'Musterfrau', 'anna@example.org', 'Ordinary', 'Active', 'single', '2026-01-01');
            INSERT INTO fee_claims (id, member_id, year, category, amount, paid_amount, due_date, reference, status, dunning_level, dunning_paused)
            VALUES ({claim}, {member}, 2026, 'single', 30, 30, '2026-03-01', 'MV-2026-0001', 'Paid', 0, true);
            INSERT INTO bank_transactions (id, external_id, booking_date, amount, counterparty_name, remittance_info, matched_claim_id, ignored)
            VALUES ({tx}, 'T1', '2026-02-20', 30, 'Anna Musterfrau', 'MV-2026-0001', {claim}, false);
            INSERT INTO cash_accounts (id, name, kind, opening_balance, opening_date, is_main_bank)
            VALUES ({account}, 'Girokonto', 'Bank', 0, '2026-01-01', true);
            INSERT INTO cash_entries (id, account_id, date, amount, category, counterparty, text, bank_transaction_id, fee_claim_id, status, created_by)
            VALUES ({entry}, {account}, '2026-02-20', 30, 'Mitgliedsbeiträge', 'Anna Musterfrau', 'MV-2026-0001', {tx}, {claim}, 'Approved', 'bankimport');
            """);

        await db.Database.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());

        Assert.Equal((member, "Musterfrau"), await db.Members.Select(m => new ValueTuple<Guid, string>(m.Id, m.LastName)).SingleAsync());
        Assert.Equal((ClaimStatus.Paid, 30m), await db.FeeClaims.Select(c => new ValueTuple<ClaimStatus, decimal>(c.Status, c.PaidAmount)).SingleAsync());
        // The old pause flag of the claim is a pause of the member now, not a mark for a letter.
        Assert.Equal(member, (await db.DunningPauses.SingleAsync()).MemberId);
        Assert.False((await db.FeeClaims.SingleAsync()).NotifiedByLetter);
        var credit = await db.BankTransactions.SingleAsync();
        Assert.Equal((claim, null), (credit.MatchedClaimId!.Value, credit.MatchedApplicationId));
        var line = await db.CashEntries.SingleAsync();
        Assert.Equal((tx, claim, null), (line.BankTransactionId!.Value, line.FeeClaimId!.Value, line.ApplicationId));
        Assert.Empty(await db.ApplicationReferenceCounters.ToListAsync());

        // Saved settings win; what did not exist then falls back to the defaults.
        var row = await db.ClubSettings.SingleAsync();
        Assert.Equal(("", ""), (row.Application, row.Course));
        var club = new ClubOptions { Course = new CourseOptions { Name = "Aus der Konfiguration" } };
        row.ApplyTo(club);
        Assert.Equal(("Testverein", 35m, "Eigener Betreff"), (club.Name, club.FeeCategories.Single().Amount, club.MailTemplates.FeeNoticeSubject));
        var defaults = new ClubOptions();
        Assert.Equal(defaults.MailTemplates.AcceptanceBody, club.MailTemplates.AcceptanceBody);
        Assert.Equal((14, 30, defaults.Application.PrivacyText), (club.Application.PaymentReminderDays, club.Application.PaymentLapseDays, club.Application.PrivacyText));
        Assert.Equal("Aus der Konfiguration", club.Course!.Name);
    }

    [Fact]
    public async Task Reference_counters_continue_after_existing_and_deleted_applications()
    {
        await using var db = NewDb();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261212091611_OnlineApplication");
        foreach (var reference in new[] { "MV-A-2026-0003", "MV-A-2026-0012", "X-Y-A-2027-0001", null })
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO membership_applications (id, status, first_name, last_name, email, phone, birth_date, street, postal_code, city, fee_category,
                    paper, submitted_at, member_type, membership_fee, course_fee, reference)
                VALUES ({Guid.NewGuid()}, 'Accepted', '', '', '', '', '1990-01-01', '', '', '', 'single', false, now(), 'Supporting', 30, 0, {reference})
                """);
        var changes = """{"Status":["Applied","Accepted"],"Reference":[null,"MV-A-2027-0005"]}""";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO audit_entries (at, actor, entity, entity_id, action, changes, previous_hash, hash)
            VALUES (now(), 'tester', {nameof(MembershipApplication)}, {Guid.NewGuid()}, 'Modified', {changes}, '', 'x')
            """);

        await db.Database.MigrateAsync();
        Assert.Equal([(2026, 12), (2027, 5)], (await db.ApplicationReferenceCounters.OrderBy(c => c.Year).ToListAsync()).Select(c => (c.Year, c.LastNumber)));
    }

    [Fact]
    public async Task Declarations_from_before_the_data_protection_module_stay_as_they_were()
    {
        await using var db = NewDb();
        var migrator = db.GetService<IMigrator>();
        var all = db.Database.GetMigrations().ToList();
        await migrator.MigrateAsync(all[all.FindIndex(m => m.EndsWith("_DataProtection", StringComparison.Ordinal)) - 1]);
        var (member, declaration) = (Guid.NewGuid(), Guid.NewGuid());
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO members (id, number, first_name, last_name, email, type, status, fee_category, applied_on)
            VALUES ({member}, 1, 'Anna', 'Musterfrau', 'anna@example.org', 'Ordinary', 'Active', 'single', '2026-01-01');
            INSERT INTO declarations (id, member_id, kind, text, text_version, given_at)
            VALUES ({declaration}, {member}, 'Photo', 'Fotos erlaubt', '1', '2026-01-01T09:00:00Z');
            """);

        await db.Database.MigrateAsync();
        var d = await db.Declarations.SingleAsync();
        Assert.Equal((declaration, member, "Fotos erlaubt", "1", (int?)null), (d.Id, d.MemberId!.Value, d.Text, d.TextVersion, d.PrivacyInformationNumber));
        Assert.Null(d.RevokedAt);
        Assert.Equal(Vereinsmeier.Api.Privacy.PhotoConsentState.Given, Assert.Single(await Vereinsmeier.Api.Privacy.PhotoConsents.ListAsync(db)).State);
        // No row yet: the defaults apply.
        Assert.Equal(36, (await Vereinsmeier.Api.Privacy.PrivacySettingsService.LoadAsync(db)).RequestRetentionMonths);
    }

    [Fact]
    public async Task Functions_from_before_the_office_terms_stay_and_get_no_invented_dates()
    {
        await using var db = NewDb();
        var all = db.Database.GetMigrations().ToList();
        await db.GetService<IMigrator>().MigrateAsync(all[all.FindIndex(m => m.EndsWith("_OfficesAndReports", StringComparison.Ordinal)) - 1]);
        Assert.DoesNotContain(await db.Database.GetAppliedMigrationsAsync(), m => m.EndsWith("_OfficesAndReports", StringComparison.Ordinal));
        const string templates = "{}";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO members (id, number, first_name, last_name, email, type, status, fee_category, applied_on, praesidium_function)
            VALUES ({Guid.NewGuid()}, 1, 'Anna', 'Musterfrau', 'anna@example.org', 'Ordinary', 'Active', 'single', '2026-01-01', 'Präsidentin');
            INSERT INTO club_settings (id, name, iban, approval_threshold, fee_categories, dunning_levels, mail_templates, application, course, member_types, updated_at, updated_by)
            VALUES ({ClubSettings.SingletonId}, 'Testverein', 'AT611904300234573201', 100, '[]', '[]', {templates}, '', '', '', now(), 'tester');
            """);

        await db.Database.MigrateAsync();
        Assert.Equal("Präsidentin", (await db.Members.SingleAsync()).PraesidiumFunction);
        Assert.Empty(await db.OfficeTerms.ToListAsync());
        Assert.Empty(await db.AuthorityReports.ToListAsync());
        var row = await db.ClubSettings.SingleAsync();
        Assert.Equal("", row.Offices);
        var club = new ClubOptions();
        row.ApplyTo(club);
        Assert.Equal((5, 4), (club.Offices.TermYears, club.Offices.Functions.Count));
    }

    [Fact]
    public async Task Type_changes_settings_and_reports_survive_the_member_type_upgrade()
    {
        await using var db = NewDb();
        await db.GetService<IMigrator>().MigrateAsync("20261212105641_ApplicationClosedAt");
        var (member, change, report) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO club_settings (id, name, iban, approval_threshold, fee_categories, dunning_levels, mail_templates, application, course, updated_at, updated_by)
            VALUES ({ClubSettings.SingletonId}, 'Testverein', 'AT611904300234573201', 100, '[]', '[]', {"{}"}, '', '', now(), 'tester');
            INSERT INTO members (id, number, first_name, last_name, email, type, status, fee_category, applied_on)
            VALUES ({member}, 1, 'Anna', 'Musterfrau', 'anna@example.org', 'Ordinary', 'Active', 'single', '2026-01-01');
            INSERT INTO member_type_changes (id, member_id, "from", "to", date, resolution_id)
            VALUES ({change}, {member}, 'Supporting', 'Ordinary', '2026-12-01', {Guid.NewGuid()});
            INSERT INTO meetings (id, body, starts_at, agenda, invited_count, present_member_ids, minutes, closed_at)
            VALUES ({Guid.NewGuid()}, 'GeneralAssembly', '2026-03-01 17:00+00', ARRAY['Wahl'], 1, ARRAY[{member}]::uuid[], 'Protokoll', '2026-03-02 17:00+00');
            INSERT INTO audit_reports (id, year, date, auditors, result, recommendation, created_at, created_by)
            VALUES ({report}, 2025, '2026-03-01', 'Erika Prüferin, Max Prüfer', 'Ordnungsgemäß.', 'Recommended', now(), 'pruefer');
            """);

        await db.Database.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());

        Assert.Equal(MemberType.Ordinary, (await db.Members.SingleAsync()).Type);
        var old = await db.MemberTypeChanges.SingleAsync();
        Assert.Equal((MemberType.Supporting, MemberType.Ordinary, null), (old.From, old.To, old.RecordedAt));
        Assert.Equal("Erika Prüferin, Max Prüfer", (await db.AuditReports.SingleAsync()).Auditors);
        Assert.Empty(await db.AuditorTerms.ToListAsync());
        var meeting = await db.Meetings.SingleAsync();
        Assert.Null(meeting.VotingTypes);

        // Settings saved before the upgrade: the configured or default rules apply.
        var row = await db.ClubSettings.SingleAsync();
        Assert.Equal(("", ""), (row.MemberTypes, row.Auditors));
        var club = new ClubOptions();
        row.ApplyTo(club);
        Assert.True(club.CanVote(MemberType.Ordinary));
        Assert.False(club.CanVote(MemberType.Honorary));
        Assert.Equal([MemberType.Ordinary], club.VotingTypes(meeting));
        Assert.False(club.PaysFee(MemberType.Honorary));
        Assert.Equal(5, club.Auditors.TermYears);
    }

    [Fact]
    public async Task Members_from_before_the_takeover_keep_their_dates()
    {
        await using var db = NewDb();
        await db.GetService<IMigrator>().MigrateAsync("20261212123023_MeetingVotingTypes");
        foreach (var (number, entry) in new[] { (1, (DateOnly?)new DateOnly(2026, 2, 1)), (2, null) })
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO members (id, number, first_name, last_name, email, type, status, fee_category, applied_on, entry_date)
                VALUES ({Guid.NewGuid()}, {number}, 'Anna', 'Musterfrau', {$"anna{number}@example.org"}, 'Ordinary', 'Active', 'single', '2026-01-01', {entry})
                """);

        await db.Database.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        var members = await db.Members.OrderBy(m => m.Number).ToListAsync();
        Assert.Equal([new DateOnly(2026, 2, 1), null], members.Select(m => m.EntryDate));
        Assert.All(members, m => Assert.Equal((new DateOnly(2026, 1, 1), null, null, null), (m.AppliedOn!.Value, m.TakenOverAt, m.TakenOverBy, m.TakeoverResolutionId)));
        Assert.Equal(0, await db.TakeoverPersons.CountAsync());
    }

    [Fact]
    public async Task Queued_mails_and_settings_from_before_the_circular_mails_go_on_unchanged()
    {
        await using var db = NewDb();
        var migrator = db.GetService<IMigrator>();
        var all = db.Database.GetMigrations().ToList();
        await migrator.MigrateAsync(all[all.FindIndex(m => m.EndsWith("_CircularMail", StringComparison.Ordinal)) - 1]);
        var (member, mail) = (Guid.NewGuid(), Guid.NewGuid());
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO members (id, number, first_name, last_name, email, type, status, fee_category, applied_on)
            VALUES ({member}, 1, 'Anna', 'Musterfrau', 'anna@example.org', 'Ordinary', 'Active', 'single', '2026-01-01');
            INSERT INTO club_settings (id, name, iban, approval_threshold, fee_categories, dunning_levels, mail_templates, updated_at, updated_by)
            VALUES ({ClubSettings.SingletonId}, 'Testverein', 'AT611904300234573201', 100, '[]', '[]', '', now(), 'tester');
            INSERT INTO outbox_mails (id, created_at, "to", subject, body, message_id, status, attempts, next_attempt_at)
            VALUES ({mail}, now(), 'anna@example.org', 'Betreff', 'Text', 'x@example.org', 'Queued', 0, now());
            """);

        await db.Database.MigrateAsync();
        Assert.Null((await db.Members.SingleAsync()).InformationMailsOffAt);
        var queued = await db.OutboxMails.SingleAsync();
        Assert.Equal((OutboxStatus.Queued, false, null, null), (queued.Status, queued.DeliveryOpen, queued.CircularMailId, queued.ReplyTo));
        Assert.Equal("", (await db.ClubSettings.SingleAsync()).CircularMail);
        Assert.Equal(0, await db.CircularMails.CountAsync());

        await migrator.MigrateAsync(all[all.FindIndex(m => m.EndsWith("_CircularMail", StringComparison.Ordinal)) - 1]);
        await db.Database.MigrateAsync();
        Assert.Equal(1, await db.OutboxMails.CountAsync());
    }

    [Fact]
    public async Task The_latest_reminder_of_a_claim_becomes_its_history()
    {
        await using var db = NewDb();
        await db.GetService<IMigrator>().MigrateAsync(db.Database.GetMigrations().Single(m => m.EndsWith("_ApprovalsWriteOffsAndMajorities", StringComparison.Ordinal)));
        var (reminded, fresh, member) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO members (id, number, first_name, last_name, email, type, status, fee_category, applied_on)
            VALUES ({member}, 1, 'Anna', 'Musterfrau', 'anna@example.org', 'Supporting', 'Active', 'single', '2026-01-01');
            INSERT INTO fee_claims (id, member_id, year, category, amount, paid_amount, due_date, reference, status, dunning_level, last_dunning_on, notified_on, notified_by_letter)
            VALUES ({reminded}, {member}, 2026, 'single', 30, 0, '2026-01-31', 'MV-2026-0001', 'Open', 2, '2026-03-14', '2026-01-02', false),
                   ({fresh}, {member}, 2027, 'single', 30, 0, '2027-01-31', 'MV-2027-0001', 'Open', 0, NULL, NULL, false);
            """);
        await db.Database.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        var r = await db.FeeReminders.SingleAsync();
        Assert.Equal((reminded, 2, new DateOnly(2026, 3, 14), false), (r.ClaimId, r.Level, r.SentOn, r.ByLetter));
        Assert.All(await db.FeeClaims.ToListAsync(), c => Assert.Null(c.ArrearsReportedAt));
    }
}
