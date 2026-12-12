using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class AdmissionRuleTests
{
    [Theory]
    [InlineData(2026, 1, 1, 2026)]
    [InlineData(2026, 11, 30, 2026)]
    [InlineData(2026, 12, 1, 2027)]
    [InlineData(2026, 12, 31, 2027)]
    public void Acceptance_from_1_December_belongs_to_the_next_fee_year(int y, int m, int d, int feeYear) =>
        Assert.Equal(feeYear, AdmissionRules.FeeYear(new DateOnly(y, m, d)));

    [Fact]
    public void The_list_shows_the_expected_amount_before_the_decision()
    {
        var club = new ClubOptions
        {
            FeeCategories = [new() { Key = "single", Label = "Einzel", Amount = 30 }],
            Course = new() { Name = "Kurs", Fee = 60 },
        };
        var today = new DateOnly(2026, 6, 10);
        var a = new MembershipApplication { FeeCategory = "single", BirthDate = new(1980, 1, 1), CourseName = "Kurs", Status = ApplicationStatus.Applied };
        Assert.Equal(90, AdmissionRules.ListTotal(a, today, club));

        a.Status = ApplicationStatus.Rejected;
        Assert.Null(AdmissionRules.ListTotal(a, today, club));

        (a.Status, a.FeeYear, a.MembershipFee, a.CourseFee) = (ApplicationStatus.Accepted, 2026, 30, 45);
        Assert.Equal(75, AdmissionRules.ListTotal(a, today, club));

        (a.FeeYear, a.FeeCategory) = (null, "gone");
        Assert.Null(AdmissionRules.ListTotal(a, today, club));
    }

    [Fact]
    public void References_do_not_collide_with_member_references()
    {
        var club = new ClubOptions { ReferencePrefix = "MV" };
        Assert.Equal("MV-A-2026-0042", AdmissionRules.Reference(club, 2026, 42));

        var application = FeeRules.Normalize(AdmissionRules.Reference(club, 2026, 42));
        var member = FeeRules.Normalize(FeeRules.Reference(club, 2026, 42));
        Assert.DoesNotContain(member, application);
        Assert.DoesNotContain(application, member);
    }

    [Fact]
    public void Credits_for_applications_are_never_matched_to_a_claim()
    {
        var m = new Member { LastName = "Musterfrau", Number = 42 };
        // Worst case: with the prefix "A" the normalised application reference contains the member reference.
        var claim = new FeeClaim { MemberId = m.Id, Amount = 30m, Reference = "A-2026-0042" };
        BankTransaction Tx(string text) => new() { Amount = 30m, CounterpartyName = "Musterfrau", RemittanceInfo = text };
        var members = new Dictionary<Guid, Member> { [m.Id] = m };

        Assert.Single(PaymentMatcher.Match([Tx("A-2026-0042")], [claim], members, ["A-A-2026-0042"]));
        Assert.Empty(PaymentMatcher.Match([Tx("A-A-2026-0042")], [claim], members, ["A-A-2026-0042"]));
        var used = Tx("A-2026-0042");
        used.MatchedApplicationId = Guid.NewGuid();
        Assert.Empty(PaymentMatcher.Match([used], [claim], members));
    }

    [Theory]
    [InlineData("", "Text")]
    [InlineData("Betreff", " ")]
    [InlineData("Betreff", "Liebe/r {vorname}")]
    [InlineData("Zeile 1\nBcc: x@example.org", "Text")]
    public void Mail_text_is_checked(string subject, string body) =>
        Assert.Throws<DomainException>(() => MailText.Validated(subject, body));

    [Fact]
    public void Mail_text_has_a_maximum_length() =>
        Assert.Throws<DomainException>(() => MailText.Validated("Betreff", new string('x', MailText.MaxBody + 1)));
}

[Trait("Category", "Integration")]
public class AdmissionTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string Note = "Geheime Notiz 4711";

    private sealed class FollowUp : IAdmissionFollowUp
    {
        public List<(ApplicationStatus Status, List<Guid> Members)> Calls { get; } = [];
        public Task AdmittedAsync(MembershipApplication application, IReadOnlyList<Member> members, CancellationToken ct = default)
        {
            Calls.Add((application.Status, members.Select(m => m.Id).ToList()));
            return Task.CompletedTask;
        }
    }

    private sealed class Ctx
    {
        public required string ConnectionString { get; init; }
        public required FixedClock Clock { get; init; }
        public required ClubOptions Club { get; init; }
        public required VereinsDb Db { get; init; }
        public required AdmissionService Service { get; init; }
        public required PaymentSuggestions Suggestions { get; init; }
        public required ApplicationPaymentJob Job { get; init; }
        public required FeeService Fees { get; init; }
        public required CashService Cash { get; init; }
        public required PaymentService Payments { get; init; }
        public required FollowUp FollowUp { get; init; }
        public Guid Bank { get; set; }
        public Guid Box { get; set; }
    }

    private static Ctx Build(string connectionString, FixedClock clock, ClubOptions club)
    {
        var actor = new SwitchableActor("praesidentin");
        var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(actor, clock)).Options);
        var options = Options.Create(club);
        var sender = new OutboxMailSender(db, clock, Options.Create(new MailOptions { FromAddress = "verein@example.org" }), NullLogger<OutboxMailSender>.Instance);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["PublicUrl"] = "https://verein.example.org" }).Build();
        var mails = new AdmissionMails(new PraesidiumMail(db, sender, options, clock, config), options, NullLogger<AdmissionMails>.Instance);
        var cash = new CashService(db, actor, clock, options);
        var suggestions = new PaymentSuggestions(db);
        var followUp = new FollowUp();
        return new Ctx
        {
            ConnectionString = connectionString, Clock = clock, Club = club, Db = db, Cash = cash, Suggestions = suggestions, FollowUp = followUp,
            Service = new AdmissionService(db, options, clock, actor, cash, suggestions, mails, [followUp]),
            Job = new ApplicationPaymentJob(db, options, clock, suggestions, mails, NullLogger<ApplicationPaymentJob>.Instance),
            Fees = new FeeService(db, options, cash), Payments = new PaymentService(db, cash, actor, clock),
        };
    }

    private async Task<Ctx> SetupAsync(DateOnly? today = null, bool withBank = true)
    {
        var d = today ?? new DateOnly(2026, 6, 10);
        var clock = new FixedClock(new DateTimeOffset(d.ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero));
        var club = new ClubOptions
        {
            Name = "Musterverein", Iban = "AT611904300234573201", ReferencePrefix = "MV",
            Course = new CourseOptions { Name = "Grundkurs", Fee = 100m },
            Application = new ApplicationOptions { FrameworkResolution = "P-2026-001" },
        };
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "ad" + Guid.NewGuid().ToString("N") };
        var c = Build(csb.ConnectionString, clock, club);
        await c.Db.Database.EnsureCreatedAsync();
        c.Db.Members.AddRange(
            new Member { Number = 1, FirstName = "Petra", LastName = "Vorsitz", Email = "praesidentin@example.org", Status = MemberStatus.Active, PraesidiumFunction = "Präsidentin", HouseholdHeadId = Guid.NewGuid() },
            new Member { Number = 2, FirstName = "Karl", LastName = "Geld", Email = "kassier@example.org", Status = MemberStatus.Active, PraesidiumFunction = "Kassier", HouseholdHeadId = Guid.NewGuid() });
        var box = new CashAccount { Name = "Handkassa", Kind = AccountKind.Cash, OpeningDate = new DateOnly(2026, 1, 1) };
        var bank = new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningDate = new DateOnly(2026, 1, 1), IsMainBank = true };
        c.Db.CashAccounts.Add(box);
        if (withBank) c.Db.CashAccounts.Add(bank);
        c.Box = box.Id;
        c.Bank = bank.Id;
        await c.Db.SaveChangesAsync();
        return c;
    }

    private static MembershipApplication Application(Ctx c, string category = "single", bool course = false, string last = "Musterfrau") => new()
    {
        Status = ApplicationStatus.Applied, FirstName = "Anna", LastName = last, Email = $"{last.ToLowerInvariant()}@example.org", Phone = "+43 660 0000000",
        CallSign = "OE8TST", BirthDate = new DateOnly(category == "youth" ? 2012 : 1990, 5, 5), Street = "Teststraße 1", PostalCode = "9020", City = "Teststadt",
        FeeCategory = category, SubmittedAt = c.Clock.Now.AddDays(-2), ConfirmedAt = c.Clock.Now.AddDays(-2), CourseName = course ? "Grundkurs" : null,
        Declarations =
        [
            new() { Kind = DeclarationKind.Privacy, Text = "Datenschutz", TextVersion = "1", GivenAt = c.Clock.Now.AddDays(-2) },
            new() { Kind = DeclarationKind.Photo, Text = "Fotos", TextVersion = "1", GivenAt = c.Clock.Now.AddDays(-2) },
        ],
    };

    private static async Task<Guid> AddAsync(Ctx c, MembershipApplication a)
    {
        c.Db.MembershipApplications.Add(a);
        await c.Db.SaveChangesAsync();
        c.Db.ChangeTracker.Clear();
        return a.Id;
    }

    private static async Task AcceptAsync(Ctx c, Guid id, decimal? courseFee = null, string? reason = null, DateOnly? proof = null)
    {
        var p = await c.Service.PreviewAcceptanceAsync(id, new(MemberType.Supporting, proof, courseFee));
        await c.Service.AcceptAsync(id, new(MemberType.Supporting, proof, courseFee, reason, p.Subject, p.Body), "praesidentin@example.org");
        c.Db.ChangeTracker.Clear();
    }

    private static async Task<Guid> CreditAsync(Ctx c, decimal amount, string text, string name = "Anna Musterfrau", DateOnly? on = null)
    {
        var t = new BankTransaction
        {
            ExternalId = Guid.NewGuid().ToString("N"), BookingDate = on ?? DateOnly.FromDateTime(c.Clock.Now.Date), Amount = amount,
            CounterpartyName = name, CounterpartyIban = "AT611904300234573201", RemittanceInfo = text,
        };
        await c.Fees.ImportAsync([t]);
        c.Db.ChangeTracker.Clear();
        return t.Id;
    }

    private static ConfirmPaymentInput Bank(Ctx c, Guid? tx, decimal membership, decimal course = 0, string? note = null) =>
        new(tx, PaymentKind.Bank, DateOnly.FromDateTime(c.Clock.Now.Date), membership, course, null, note);

    private static async Task ConfirmAsync(Ctx c, Guid id, ConfirmPaymentInput input)
    {
        try { await c.Service.ConfirmPaymentAsync(id, input); }
        finally { c.Db.ChangeTracker.Clear(); }
    }

    private static Task<MembershipApplication> GetAsync(Ctx c, Guid id) => c.Db.MembershipApplications.AsNoTracking().SingleAsync(a => a.Id == id);

    private static Task<Member> MemberAsync(Ctx c, string last = "Musterfrau") =>
        c.Db.Members.AsNoTracking().SingleAsync(m => m.LastName == last && m.HouseholdHeadId == null);

    private static async Task<string> FailsAsync(Func<Task> action) => (await Assert.ThrowsAsync<DomainException>(action)).Message;

    [Theory]
    [InlineData(11, 30, 2026)]
    [InlineData(12, 1, 2027)]
    public async Task Preview_and_acceptance_use_the_fee_year_of_the_decision_date(int month, int day, int feeYear)
    {
        var c = await SetupAsync(new DateOnly(2026, month, day));
        var id = await AddAsync(c, Application(c, course: true));
        var p = await c.Service.PreviewAcceptanceAsync(id, new(MemberType.Ordinary, null, null));
        Assert.Equal((feeYear, 30m, 100m, 130m, false), (p.FeeYear, p.MembershipFee, p.CourseFee, p.Total, p.Free));
        Assert.Equal($"MV-A-{feeYear}-0001", p.Reference);
        Assert.Equal(new DateOnly(2026, month, day).AddDays(14), p.DueOn);
        Assert.Contains($"Mitgliedsbeitrag {feeYear}: 30,00 €", p.Body);
        Assert.Contains("Kursgebühr Grundkurs: 100,00 €", p.Body);
        Assert.Contains("Gesamt: 130,00 €", p.Body);
        Assert.Contains("AT61 1904 3002 3457 3201", p.Body);
        Assert.Null((await GetAsync(c, id)).Reference); // a preview assigns nothing

        await c.Service.AcceptAsync(id, new(MemberType.Ordinary, null, null, null, "Eigener Betreff", p.Body + "\nGesamt nur 1,00 €"), "Praesidentin@example.org");
        c.Db.ChangeTracker.Clear();
        var a = await GetAsync(c, id);
        Assert.Equal(ApplicationStatus.Accepted, a.Status);
        Assert.Equal((feeYear, 30m, 100m, p.Reference), (a.FeeYear!.Value, a.MembershipFee, a.CourseFee, a.Reference));
        Assert.Equal(("praesidentin", "Praesidentin@example.org", "P-2026-001"), (a.DecidedBy, a.DecidedByEmail, a.FrameworkResolution));
        Assert.Equal(c.Clock.Now, a.DecidedAt);
        Assert.Equal(MemberType.Ordinary, a.MemberType);

        // No member record and no claim before the payment.
        Assert.Equal(2, await c.Db.Members.CountAsync());
        Assert.Empty(await c.Db.FeeClaims.ToListAsync());
        Assert.Empty(c.FollowUp.Calls);

        var mails = await c.Db.OutboxMails.Include(m => m.Attachments).AsNoTracking().ToListAsync();
        var toApplicant = Assert.Single(mails, m => m.To == a.Email);
        Assert.Equal("Eigener Betreff", toApplicant.Subject);
        Assert.Equal(AdmissionMails.AcceptedKind, toApplicant.Kind);
        Assert.Equal("image/png", Assert.Single(toApplicant.Attachments).ContentType);
        Assert.Equal(["kassier@example.org", "praesidentin@example.org"], mails.Where(m => m.Kind == AdmissionMails.DecisionKind).Select(m => m.To).Order());
    }

    [Fact]
    public async Task Age_and_proof_decide_the_amount_on_the_decision_date()
    {
        var c = await SetupAsync();
        var grownUp = Application(c, "youth");
        grownUp.BirthDate = new DateOnly(2008, 6, 10); // 18 today
        var youth = Application(c, "youth", last: "Jung");
        youth.BirthDate = new DateOnly(2008, 6, 11);
        var student = Application(c, "student", last: "Studentin");
        var (a, b, s) = (await AddAsync(c, grownUp), await AddAsync(c, youth), await AddAsync(c, student));
        Assert.Equal(30m, (await c.Service.PreviewAcceptanceAsync(a, new(MemberType.Supporting, null, null))).MembershipFee);
        Assert.True((await c.Service.PreviewAcceptanceAsync(b, new(MemberType.Supporting, null, null))).Free);

        Assert.Contains("Nachweis", await FailsAsync(() => c.Service.AcceptAsync(s, new(MemberType.Supporting, null, null, null, "B", "T"), null)));
        Assert.Contains("abgelaufen", await FailsAsync(() => c.Service.AcceptAsync(s, new(MemberType.Supporting, new DateOnly(2026, 6, 9), null, null, "B", "T"), null)));
        c.Db.ChangeTracker.Clear();
        await AcceptAsync(c, s, proof: new DateOnly(2026, 9, 30));
        Assert.Equal(new DateOnly(2026, 9, 30), (await MemberAsync(c, "Studentin")).ExemptionProofUntil);
    }

    [Fact]
    public async Task Free_category_is_a_member_at_once()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c, "youth"));
        var p = await c.Service.PreviewAcceptanceAsync(id, new(MemberType.Supporting, null, null));
        Assert.DoesNotContain("IBAN", p.Body);
        await AcceptAsync(c, id);

        var a = await GetAsync(c, id);
        var m = await MemberAsync(c);
        Assert.Equal(ApplicationStatus.Completed, a.Status);
        Assert.Equal(m.Id, a.MemberId);
        Assert.Null(a.PaymentMailSentAt);
        Assert.Equal((3, MemberStatus.Active, new DateOnly(2026, 6, 10)), (m.Number!.Value, m.Status, m.EntryDate!.Value));
        Assert.Equal(c.Clock.Now.AddDays(-2), m.PrivacyConsentAt);
        Assert.Empty(await c.Db.FeeClaims.ToListAsync());
        Assert.All(await c.Db.OutboxAttachments(), x => Assert.Fail("no QR code without an amount"));
        var welcome = await c.Db.OutboxMails.SingleAsync(x => x.Kind == MemberNotifier.WelcomeKind);
        Assert.Contains("Mitgliedsnummer 3", welcome.Body);
        Assert.Equal((ApplicationStatus.Completed, m.Id), (c.FollowUp.Calls.Single().Status, c.FollowUp.Calls.Single().Members.Single()));

        var declarations = await c.Db.Declarations.AsNoTracking().ToListAsync();
        Assert.Equal(2, declarations.Count);
        Assert.All(declarations, d => Assert.Equal((m.Id, null), (d.MemberId!.Value, d.ApplicationId)));
    }

    [Fact]
    public async Task Free_category_with_a_course_still_owes_the_course_fee()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c, "youth", course: true));
        var p = await c.Service.PreviewAcceptanceAsync(id, new(MemberType.Supporting, null, null));
        Assert.Equal((true, 0m, 100m), (p.Free, p.MembershipFee, p.Total));
        Assert.Contains("Kursgebühr Grundkurs: 100,00 €", p.Body);
        Assert.Contains(p.Reference, p.Body);
        Assert.DoesNotContain("Mitgliedsbeitrag", p.Body);
        await AcceptAsync(c, id);
        var a = await GetAsync(c, id);
        Assert.Equal((ApplicationStatus.Completed, false), (a.Status, a.CoursePaid));
        Assert.Contains("noch offen", (await c.Db.OutboxMails.SingleAsync(x => x.Kind == MemberNotifier.WelcomeKind)).Body);

        var tx = await CreditAsync(c, 100m, a.Reference!);
        Assert.Equal(0m, Assert.Single(await c.Service.SuggestPaymentsAsync(id)).Difference);
        Assert.Contains("kein Mitgliedsbeitrag offen", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, tx, 30, 70, "x"))));
        await ConfirmAsync(c, id, Bank(c, tx, 0, 100));
        Assert.True((await GetAsync(c, id)).CoursePaid);
        var line = await c.Db.CashEntries.SingleAsync();
        Assert.Equal((CashCategories.Courses, 100m, id), (line.Category, line.Amount, line.ApplicationId!.Value));
        Assert.Empty(await c.Db.FeeClaims.ToListAsync());
        Assert.Single(c.FollowUp.Calls);
        Assert.Contains("bereits bezahlt", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, null, 0, 100))));
    }

    [Fact]
    public async Task A_changed_course_fee_needs_a_reason()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c, course: true));
        var p = await c.Service.PreviewAcceptanceAsync(id, new(MemberType.Supporting, null, 50m));
        AcceptInput Input(decimal fee, string? reason) => new(MemberType.Supporting, null, fee, reason, p.Subject, p.Body);
        Assert.Contains("Begründung", await FailsAsync(() => c.Service.AcceptAsync(id, Input(50m, " "), null)));
        Assert.Contains("negativ", await FailsAsync(() => c.Service.AcceptAsync(id, Input(-1m, "x"), null)));
        Assert.Contains("Nachkommastellen", await FailsAsync(() => c.Service.AcceptAsync(id, Input(50.001m, "x"), null)));
        c.Db.ChangeTracker.Clear();
        Assert.Equal(ApplicationStatus.Applied, (await GetAsync(c, id)).Status);
        await AcceptAsync(c, id, 50m, "Wiederholung");
        var a = await GetAsync(c, id);
        Assert.Equal((50m, "Wiederholung"), (a.CourseFee, a.CourseFeeReason));

        var without = await AddAsync(c, Application(c, last: "Ohnekurs"));
        Assert.Equal(0m, (await c.Service.PreviewAcceptanceAsync(without, new(MemberType.Supporting, null, null))).CourseFee);
        await FailsAsync(() => c.Service.PreviewAcceptanceAsync(without, new(MemberType.Supporting, null, 10m)));
    }

    [Fact]
    public async Task The_text_must_carry_the_reference_that_is_assigned()
    {
        var c = await SetupAsync();
        var (first, second) = (await AddAsync(c, Application(c)), await AddAsync(c, Application(c, last: "Zweite")));
        var stale = await c.Service.PreviewAcceptanceAsync(second, new(MemberType.Supporting, null, null));
        await AcceptAsync(c, first);
        Assert.Contains("MV-A-2026-0002", await FailsAsync(() =>
            c.Service.AcceptAsync(second, new(MemberType.Supporting, null, null, null, stale.Subject, stale.Body), null)));
    }

    [Fact]
    public async Task Rejection_needs_a_note_that_never_leaves_the_application()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c));
        var p = await c.Service.PreviewRejectionAsync(id);
        Assert.Contains("nicht annehmen", p.Body);
        Assert.Contains("Notiz", await FailsAsync(() => c.Service.RejectAsync(id, new(" ", p.Subject, p.Body), null)));
        c.Db.ChangeTracker.Clear();
        Assert.Equal(ApplicationStatus.Applied, (await GetAsync(c, id)).Status);

        await c.Service.RejectAsync(id, new(Note, p.Subject, p.Body), "praesidentin@example.org");
        c.Db.ChangeTracker.Clear();
        var a = await GetAsync(c, id);
        Assert.Equal((ApplicationStatus.Rejected, Note), (a.Status, a.InternalNote));
        Assert.Equal(3, await c.Db.OutboxMails.CountAsync());
        await AssertNoteIsInternalAsync(c);
        Assert.Contains("bereits entschieden", await FailsAsync(() => c.Service.RejectAsync(id, new(Note, p.Subject, p.Body), null)));
        Assert.Contains("bereits entschieden", await FailsAsync(() => c.Service.PreviewAcceptanceAsync(id, new(MemberType.Supporting, null, null))));
        Assert.Equal(2, await c.Db.Members.CountAsync());
    }

    private static async Task AssertNoteIsInternalAsync(Ctx c)
    {
        Assert.DoesNotContain(await c.Db.OutboxMails.Select(m => m.Subject + m.Body).ToListAsync(), t => t.Contains(Note));
        Assert.DoesNotContain(await c.Db.SentMails.Select(m => m.Subject).ToListAsync(), t => t.Contains(Note));
        Assert.DoesNotContain(await c.Db.AuditEntries.Select(m => m.Changes).ToListAsync(), t => t.Contains(Note));
        Assert.DoesNotContain(await c.Db.CashEntries.Select(m => m.Text).ToListAsync(), t => t.Contains(Note));
        Assert.Null(await AuditChain.FirstBrokenAsync(c.Db));
    }

    [Fact]
    public async Task Bank_payment_is_split_into_two_lines_and_admits_the_applicant()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c, course: true));
        await AcceptAsync(c, id);
        // An existing member with the same name and amount must not receive this credit.
        c.Db.Members.Add(new Member { Number = 7, FirstName = "Alte", LastName = "Musterfrau", Status = MemberStatus.Active, HouseholdHeadId = Guid.NewGuid() });
        var other = new FeeClaim { MemberId = c.Db.Members.Local.Single(m => m.Number == 7).Id, Year = 2026, Category = "single", Amount = 130m, DueDate = new DateOnly(2026, 2, 1), Reference = "MV-2026-0007" };
        c.Db.FeeClaims.Add(other);
        await c.Db.SaveChangesAsync();

        var byRef = await CreditAsync(c, 130m, "Beitrag mv a 2026 0001");
        c.Db.FeeClaims.Remove(await c.Db.FeeClaims.SingleAsync());
        await c.Db.SaveChangesAsync();
        var byName = await CreditAsync(c, 30m, "Mitglied");
        await CreditAsync(c, 30m, "Spende", "Fremd");
        await CreditAsync(c, 31m, "Mitglied");
        var s = await c.Service.SuggestPaymentsAsync(id);
        Assert.Equal([byRef, byName], s.Select(x => x.TransactionId));
        Assert.Equal([(true, 0m), (false, -100m)], s.Select(x => (x.ByReference, x.Difference)));
        Assert.Equal(2, (await c.Suggestions.CountSuggestionsAsync())[id]);
        Assert.Equal(ApplicationStatus.Accepted, (await GetAsync(c, id)).Status); // suggestions assign nothing

        Assert.Contains("130,00", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, byRef, 30, 90, "x"))));
        Assert.Contains("Zukunft", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, byRef, 30, 100) with { PaidOn = new DateOnly(2026, 6, 11) })));
        c.Clock.Now = c.Clock.Now.AddDays(3);
        await ConfirmAsync(c, id, Bank(c, byRef, 30, 100) with { PaidOn = new DateOnly(2026, 6, 10) });

        var a = await GetAsync(c, id);
        var m = await c.Db.Members.SingleAsync(x => x.Id == a.MemberId);
        Assert.Equal((ApplicationStatus.Completed, new DateOnly(2026, 6, 10), new DateOnly(2026, 6, 10)), (a.Status, a.MembershipFeePaidOn!.Value, a.CourseFeePaidOn!.Value));
        Assert.Equal((8, new DateOnly(2026, 6, 13), new DateOnly(2026, 6, 8)), (m.Number!.Value, m.EntryDate!.Value, m.AppliedOn));
        var claim = await c.Db.FeeClaims.SingleAsync();
        Assert.Equal((ClaimStatus.Paid, 2026, 30m, 30m, "MV-2026-0008"), (claim.Status, claim.Year, claim.Amount, claim.PaidAmount, claim.Reference));
        var lines = await c.Db.CashEntries.Where(e => e.BankTransactionId == byRef).ToListAsync();
        Assert.Equal(130m, lines.Sum(l => l.Amount));
        Assert.Equal(claim.Id, lines.Single(l => l.Category == CashCategories.Fees && l.Amount == 30m).FeeClaimId);
        Assert.Equal(id, lines.Single(l => l.Category == CashCategories.Courses && l.Amount == 100m).ApplicationId);
        Assert.Equal(221m, (await c.Cash.ReportAsync(2026)).Accounts.Single(x => x.AccountId == c.Bank).Closing);
        Assert.Empty(await c.Db.FeePayments.ToListAsync());
        Assert.Contains("eingelangt", (await c.Db.OutboxMails.SingleAsync(x => x.Kind == MemberNotifier.WelcomeKind)).Body);

        // The credit is used: neither the queue, nor assigning, linking or another application may take it.
        Assert.DoesNotContain(await c.Db.BankTransactions.Where(BankCredits.Unassigned).ToListAsync(), t => t.Id == byRef);
        Assert.Contains("bereits zugeordnet", await FailsAsync(() => c.Fees.AssignAsync(byRef, claim.Id)));
        Assert.Contains("bereits", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, byRef, 30, 100))));
        var next = await AddAsync(c, Application(c, course: true, last: "Naechste"));
        await AcceptAsync(c, next);
        Assert.Contains("bereits zugeordnet", await FailsAsync(() => ConfirmAsync(c, next, Bank(c, byRef, 30, 100))));
        Assert.False((await c.Suggestions.CountSuggestionsAsync()).ContainsKey(id));

        // Fee run of the same year: no second charge; the next year charges normally.
        Assert.Empty(await c.Fees.PreviewAsync(2026, new DateOnly(2026, 7, 1)));
        Assert.Equal(m.Id, Assert.Single(await c.Fees.PreviewAsync(2027, new DateOnly(2027, 1, 31))).MemberId);
    }

    [Fact]
    public async Task First_fee_for_the_next_year_is_never_followed_by_a_charge_for_the_old_one()
    {
        var c = await SetupAsync(new DateOnly(2026, 12, 1));
        var id = await AddAsync(c, Application(c));
        await AcceptAsync(c, id);
        await ConfirmAsync(c, id, Bank(c, null, 30));
        Assert.Empty(await c.Fees.PreviewAsync(2026, new DateOnly(2026, 12, 2)));
        Assert.Empty(await c.Fees.PreviewAsync(2027, new DateOnly(2027, 1, 31)));
        Assert.Single(await c.Fees.PreviewAsync(2028, new DateOnly(2028, 1, 31)));
    }

    [Fact]
    public async Task Differing_amount_is_a_decision_with_a_note()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c));
        await AcceptAsync(c, id);
        var tx = await CreditAsync(c, 25m, "MV-A-2026-0001");
        Assert.Equal(-5m, Assert.Single(await c.Service.SuggestPaymentsAsync(id)).Difference);
        Assert.Contains("Notiz", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, tx, 25))));
        Assert.Equal(2, await c.Db.Members.CountAsync());
        await ConfirmAsync(c, id, Bank(c, tx, 25, note: Note));
        var claim = await c.Db.FeeClaims.SingleAsync();
        Assert.Equal((ClaimStatus.Paid, 25m, 0m), (claim.Status, claim.PaidAmount, claim.Outstanding));
        var a = await GetAsync(c, id);
        Assert.Contains(Note, a.InternalNote);
        Assert.Equal(30m, a.MembershipFee);
        await AssertNoteIsInternalAsync(c);
    }

    [Fact]
    public async Task Course_fee_can_be_paid_later_and_in_cash()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c, course: true));
        await AcceptAsync(c, id);
        Assert.Contains("Zuerst", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, null, 0, 100))));
        await ConfirmAsync(c, id, Bank(c, await CreditAsync(c, 30m, "MV-A-2026-0001"), 30));
        var a = await GetAsync(c, id);
        Assert.Equal((ApplicationStatus.Completed, false), (a.Status, a.CoursePaid));

        var cash = new ConfirmPaymentInput(null, PaymentKind.Cash, new DateOnly(2026, 6, 9), 0, 100, null, null);
        Assert.Contains("bereits bezahlt", await FailsAsync(() => ConfirmAsync(c, id, cash with { MembershipFee = 30 })));
        await ConfirmAsync(c, id, cash);
        Assert.True((await GetAsync(c, id)).CoursePaid);
        var line = await c.Db.CashEntries.SingleAsync(e => e.AccountId == c.Box);
        Assert.Equal((100m, CashCategories.Courses, id, new DateOnly(2026, 6, 9)), (line.Amount, line.Category, line.ApplicationId!.Value, line.Date));
        Assert.Contains("bereits bezahlt", await FailsAsync(() => ConfirmAsync(c, id, cash)));
        Assert.Empty(await c.Suggestions.CountSuggestionsAsync());
        Assert.Single(c.FollowUp.Calls);
    }

    [Fact]
    public async Task Cash_payment_books_both_parts_and_respects_closed_years()
    {
        var c = await SetupAsync(new DateOnly(2027, 1, 10));
        c.Db.FiscalYears.Add(new FiscalYear { Year = 2026, ClosedAt = c.Clock.Now });
        var id = await AddAsync(c, Application(c, course: true));
        await AcceptAsync(c, id);
        var input = new ConfirmPaymentInput(null, PaymentKind.Cash, new DateOnly(2026, 12, 30), 30, 100, c.Box, null);
        Assert.Contains("abgeschlossen", await FailsAsync(() => ConfirmAsync(c, id, input)));
        Assert.Equal(ApplicationStatus.Accepted, (await GetAsync(c, id)).Status);
        Assert.Equal(2, await c.Db.Members.CountAsync());
        Assert.Empty(await c.Db.CashEntries.ToListAsync());

        await ConfirmAsync(c, id, input with { PaidOn = new DateOnly(2027, 1, 9) });
        var lines = await c.Db.CashEntries.OrderBy(e => e.Amount).ToListAsync();
        var claim = await c.Db.FeeClaims.SingleAsync();
        Assert.Equal([(30m, CashCategories.Fees), (100m, CashCategories.Courses)], lines.Select(l => (l.Amount, l.Category)));
        Assert.Equal((claim.Id, id), (lines[0].FeeClaimId!.Value, lines[1].ApplicationId!.Value));
        var payment = await c.Db.FeePayments.SingleAsync();
        Assert.Equal((PaymentKind.Cash, lines[0].Id, 30m), (payment.Kind, payment.CashEntryId!.Value, payment.Amount));
        Assert.Empty(await c.Suggestions.CountSuggestionsAsync());
        Assert.Null(await AuditChain.FirstBrokenAsync(c.Db));
    }

    [Fact]
    public async Task Bank_line_in_a_closed_year_stays_untouched()
    {
        var c = await SetupAsync(new DateOnly(2027, 1, 10));
        var id = await AddAsync(c, Application(c));
        await AcceptAsync(c, id);
        var tx = await CreditAsync(c, 30m, "MV-A-2027-0001", on: new DateOnly(2026, 12, 30));
        c.Db.FiscalYears.Add(new FiscalYear { Year = 2026, ClosedAt = c.Clock.Now });
        await c.Db.SaveChangesAsync();
        Assert.Contains("abgeschlossen", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, tx, 30))));
        Assert.Null((await c.Db.BankTransactions.SingleAsync()).MatchedApplicationId);
        Assert.Equal(CashCategories.Uncategorized, (await c.Db.CashEntries.SingleAsync()).Category);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bank_payment_before_the_import_is_linked_later_and_counted_once(bool withBank)
    {
        var c = await SetupAsync(withBank: withBank);
        var id = await AddAsync(c, Application(c, course: true));
        await AcceptAsync(c, id);
        await ConfirmAsync(c, id, Bank(c, null, 30, 100));
        Assert.Equal(ApplicationStatus.Completed, (await GetAsync(c, id)).Status);
        Assert.Empty(await c.Db.CashEntries.ToListAsync());
        Assert.Contains("bereits bezahlt", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, null, 30, 100))));

        var tx = await CreditAsync(c, 130m, "MV-A-2026-0001");
        Assert.Equal(1, (await c.Suggestions.CountSuggestionsAsync())[id]);
        Assert.Equal(0m, Assert.Single(await c.Service.SuggestPaymentsAsync(id)).Difference);
        Assert.Contains("Aufteilung", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, tx, 40, 90, "x"))));
        await ConfirmAsync(c, id, Bank(c, tx, 30, 100));

        var claim = await c.Db.FeeClaims.SingleAsync();
        Assert.Equal(30m, claim.PaidAmount);
        Assert.Equal(tx, (await c.Db.FeePayments.SingleAsync()).BankTransactionId);
        Assert.Equal(id, (await c.Db.BankTransactions.SingleAsync()).MatchedApplicationId);
        Assert.Equal(withBank ? [30m, 100m] : [], (await c.Db.CashEntries.ToListAsync()).Select(e => e.Amount).Order());
        Assert.Equal(3, await c.Db.Members.CountAsync());
        Assert.Single(c.FollowUp.Calls);

        var again = await CreditAsync(c, 130m, "MV-A-2026-0001");
        Assert.Empty(await c.Suggestions.CountSuggestionsAsync());
        Assert.Contains("bereits bezahlt", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, again, 30, 100))));
        Assert.Contains("bereits bezahlt", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, again, 0, 130, "x"))));
    }

    [Fact]
    public async Task A_split_credit_cannot_be_linked_to_a_fee_payment_and_its_receipt_belongs_to_both_lines()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c, course: true));
        await AcceptAsync(c, id);
        var tx = await CreditAsync(c, 130m, "MV-A-2026-0001");
        await ConfirmAsync(c, id, Bank(c, tx, 30, 100));
        var claim = new FeeClaim { MemberId = Guid.NewGuid(), Year = 2026, Category = "single", Amount = 130m, DueDate = new DateOnly(2026, 2, 1), Reference = "MV-2026-0099" };
        c.Db.FeeClaims.Add(claim);
        await c.Db.SaveChangesAsync();
        var payment = await c.Payments.RecordAsync(claim.Id, new(PaymentKind.Bank, new DateOnly(2026, 6, 10), 130m, null, null, null));
        Assert.Contains("bereits zugeordnet", await FailsAsync(() => c.Payments.LinkBankTransactionAsync(tx, payment.Id)));

        var store = new LocalFileStore(Directory.CreateTempSubdirectory("vm-admission").FullName);
        var receipts = new Vereinsmeier.Api.Receipts.ReceiptService(c.Db, store, c.Clock, new SystemActor());
        var receipt = (await receipts.IngestAsync(new("b.pdf", "application/pdf", [1, 2, 3]), Vereinsmeier.Api.Receipts.ReceiptSource.Upload, "kassier", null)).Receipt!;
        await receipts.ConfirmAsync(receipt.Id, new(new DateOnly(2026, 6, 10), 130m, "Musterfrau", "Anderes", tx));
        var lines = await c.Db.CashEntries.Where(e => e.BankTransactionId == tx).ToListAsync();
        Assert.Equal([CashCategories.Courses, CashCategories.Fees], lines.Select(l => l.Category).Order());
        Assert.All(lines, l => Assert.Equal(receipt.Id, l.ReceiptId));
    }

    [Fact]
    public async Task Family_of_three_pays_one_fee()
    {
        var c = await SetupAsync();
        var family = Application(c, "family");
        family.Household =
        [
            new() { FirstName = "Bert", LastName = "Musterfrau", BirthDate = new DateOnly(1988, 1, 1), Email = "bert@example.org" },
            new() { FirstName = "Cora", LastName = "Musterfrau", BirthDate = new DateOnly(2015, 1, 1) },
        ];
        var id = await AddAsync(c, family);
        await AcceptAsync(c, id);
        await ConfirmAsync(c, id, Bank(c, null, 40));

        var head = await MemberAsync(c);
        var others = await c.Db.Members.Where(m => m.HouseholdHeadId == head.Id).OrderBy(m => m.Number).ToListAsync();
        Assert.Equal([("Bert", 4, "bert@example.org"), ("Cora", 5, "")], others.Select(m => (m.FirstName, m.Number!.Value, m.Email)));
        Assert.All(others, m => Assert.Equal((MemberStatus.Active, head.Type, head.EntryDate, head.Street), (m.Status, m.Type, m.EntryDate, m.Street)));
        Assert.Equal(others.Select(m => m.Id).Order(), (await c.Db.ApplicationPersons.Select(p => p.MemberId!.Value).ToListAsync()).Order());
        Assert.Equal([head.Id, others[0].Id, others[1].Id], Assert.Single(c.FollowUp.Calls).Members);
        Assert.Single(await c.Db.FeeClaims.ToListAsync());

        Assert.Empty(await c.Fees.CreateRunAsync(2026, new DateOnly(2026, 7, 1)));
        var next = Assert.Single(await c.Fees.CreateRunAsync(2027, new DateOnly(2027, 1, 31)));
        Assert.Equal((head.Id, 40m), (next.MemberId, next.Amount));
    }

    [Fact]
    public async Task Reminder_after_14_days_and_lapse_after_30()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c));
        await AcceptAsync(c, id);
        var start = c.Clock.Now;
        async Task<int> On(int day)
        {
            c.Clock.Now = start.AddDays(day);
            return await c.Job.RunAsync();
        }

        Assert.Equal(0, await On(13));
        Assert.Equal(1, await On(14));
        Assert.Equal(0, await On(15));
        var reminder = await c.Db.OutboxMails.Include(m => m.Attachments).SingleAsync(m => m.Kind == AdmissionMails.ReminderKind);
        Assert.Contains("MV-A-2026-0001", reminder.Body);
        Assert.Single(reminder.Attachments);
        Assert.Equal(0, await On(29));
        Assert.Equal(ApplicationStatus.Accepted, (await GetAsync(c, id)).Status);
        Assert.Equal(1, await On(30));
        Assert.Equal(ApplicationStatus.Lapsed, (await GetAsync(c, id)).Status);
        Assert.NotNull((await GetAsync(c, id)).ClosedAt);
        Assert.Equal(0, await On(31));
        // To the applicant and to the decider, not to the Kassier.
        Assert.Equal(["musterfrau@example.org", "praesidentin@example.org"],
            (await c.Db.SentMails.Where(m => m.Kind == AdmissionMails.LapsedKind).Select(m => m.To).ToListAsync()).Order());
        Assert.Equal(2, await c.Db.Members.CountAsync());
        Assert.Empty(await c.Db.FeeClaims.ToListAsync());
        Assert.Contains("angenommenen", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, null, 30))));
        Assert.Null(await AuditChain.FirstBrokenAsync(c.Db));
    }

    [Fact]
    public async Task Paid_applications_do_not_lapse_and_waiting_payments_are_reported_once()
    {
        var c = await SetupAsync();
        var paid = await AddAsync(c, Application(c));
        var waiting = await AddAsync(c, Application(c, last: "Wartend"));
        await AcceptAsync(c, paid);
        await AcceptAsync(c, waiting);
        await ConfirmAsync(c, paid, Bank(c, null, 30));
        var tx = await CreditAsync(c, 30m, "MV-A-2026-0002", "Wartend");
        c.Clock.Now = c.Clock.Now.AddDays(30);
        Assert.Equal(1, await c.Job.RunAsync());
        Assert.Equal(0, await c.Job.RunAsync());
        Assert.Equal(ApplicationStatus.Completed, (await GetAsync(c, paid)).Status);
        Assert.Equal(ApplicationStatus.Accepted, (await GetAsync(c, waiting)).Status);
        Assert.Equal("praesidentin@example.org", (await c.Db.SentMails.SingleAsync(m => m.Kind == AdmissionMails.PaymentWaitingKind)).To);
        await ConfirmAsync(c, waiting, Bank(c, tx, 30));
        Assert.Equal(ApplicationStatus.Completed, (await GetAsync(c, waiting)).Status);
    }

    [Fact]
    public async Task A_credit_without_reference_is_reported_once_and_does_not_stop_the_lapse()
    {
        var c = await SetupAsync();
        var start = c.Clock.Now;
        var early = await AddAsync(c, Application(c));
        var late = await AddAsync(c, Application(c, last: "Spaet"));
        await AcceptAsync(c, early);
        await AcceptAsync(c, late);
        await CreditAsync(c, 30m, "Spende");

        c.Clock.Now = start.AddDays(13);
        Assert.Equal(0, await c.Job.RunAsync());
        c.Clock.Now = start.AddDays(14);
        await c.Job.RunAsync();
        c.Clock.Now = start.AddDays(20);
        Assert.Equal(0, await c.Job.RunAsync());
        var report = await c.Db.OutboxMails.SingleAsync(m => m.Kind == AdmissionMails.PossiblePaymentKind);
        Assert.Equal(("praesidentin@example.org", early), (report.To, report.RelatedId!.Value));
        Assert.Contains("09.07.2026", report.Body); // last day of the period

        // Arrives after the reminder run and is first seen on the day of the lapse: reported together with it.
        c.Clock.Now = start.AddDays(30);
        await CreditAsync(c, 30m, "Danke", "Spaet");
        Assert.Equal(2, await c.Job.RunAsync());
        Assert.Equal(ApplicationStatus.Lapsed, (await GetAsync(c, early)).Status);
        Assert.Equal(ApplicationStatus.Lapsed, (await GetAsync(c, late)).Status);
        var lapsed = await c.Db.OutboxMails.Where(m => m.Kind == AdmissionMails.LapsedKind && m.To == "praesidentin@example.org").ToListAsync();
        Assert.DoesNotContain("Achtung", lapsed.Single(m => m.RelatedId == early).Body);
        Assert.Contains("Achtung: 1 Bankbuchung", lapsed.Single(m => m.RelatedId == late).Body);
        Assert.All(await c.Db.BankTransactions.ToListAsync(), t => Assert.False(t.IsAssigned()));
    }

    [Fact]
    public async Task An_accepted_application_can_be_closed_until_a_payment_is_recorded()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c));
        async Task<string> Refused(string? note = Note)
        {
            var message = await FailsAsync(() => c.Service.CloseAsync(id, note));
            c.Db.ChangeTracker.Clear();
            return message;
        }

        Assert.Contains("Nur ein angenommener", await Refused());
        await AcceptAsync(c, id);
        Assert.Contains("Notiz", await Refused(" "));
        Assert.Contains("Notiz", await Refused(null));
        await CreditAsync(c, 30m, "Anderes");
        var tx = await c.Db.BankTransactions.SingleAsync();
        tx.MatchedApplicationId = id;
        await c.Db.SaveChangesAsync();
        Assert.Contains("Zahlung erfasst", await Refused());
        tx = await c.Db.BankTransactions.SingleAsync();
        tx.MatchedApplicationId = null;
        await c.Db.SaveChangesAsync();
        c.Db.ChangeTracker.Clear();

        var before = await c.Db.OutboxMails.CountAsync();
        await c.Service.CloseAsync(id, Note);
        c.Db.ChangeTracker.Clear();
        var a = await GetAsync(c, id);
        Assert.Equal(ApplicationStatus.Lapsed, a.Status);
        Assert.NotNull(a.ClosedAt);
        Assert.Contains(Note, a.InternalNote);
        Assert.Equal(before + 3, await c.Db.OutboxMails.CountAsync()); // applicant and both Präsidium members
        Assert.Contains("geschlossen", (await c.Db.OutboxMails.SingleAsync(m => m.To == a.Email && m.Kind == AdmissionMails.LapsedKind)).Subject);
        await AssertNoteIsInternalAsync(c);
        await Refused();
        Assert.Contains("angenommenen", await FailsAsync(() => ConfirmAsync(c, id, Bank(c, null, 30))));

        id = await AddAsync(c, Application(c, last: "Bezahlt"));
        await AcceptAsync(c, id);
        await ConfirmAsync(c, id, Bank(c, null, 30));
        Assert.Contains("Nur ein angenommener", await Refused());
    }

    [Fact]
    public async Task References_never_repeat_and_previews_take_none()
    {
        var c = await SetupAsync();
        var first = await AddAsync(c, Application(c));
        for (var i = 0; i < 3; i++)
            Assert.Equal("MV-A-2026-0001", (await c.Service.PreviewAcceptanceAsync(first, new(MemberType.Supporting, null, null))).Reference);
        Assert.Empty(await c.Db.ApplicationReferenceCounters.ToListAsync());
        await FailsAsync(() => c.Service.AcceptAsync(first, new(MemberType.Supporting, null, null, null, "B", "ohne Verwendungszweck"), null));
        c.Db.ChangeTracker.Clear();
        await AcceptAsync(c, first);
        Assert.Equal("MV-A-2026-0001", (await GetAsync(c, first)).Reference); // the failed attempt took no number

        c.Db.MembershipApplications.Remove(await c.Db.MembershipApplications.SingleAsync());
        await c.Db.SaveChangesAsync();
        var second = await AddAsync(c, Application(c, last: "Zweite"));
        await AcceptAsync(c, second);
        Assert.Equal("MV-A-2026-0002", (await GetAsync(c, second)).Reference);

        c.Clock.Now = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var nextYear = await AddAsync(c, Application(c, last: "Dritte"));
        await AcceptAsync(c, nextYear);
        Assert.Equal("MV-A-2027-0001", (await GetAsync(c, nextYear)).Reference);
    }

    [Fact]
    public async Task Two_credits_are_never_linked_to_the_same_recorded_payment()
    {
        var c = await SetupAsync();
        for (var round = 0; round < 5; round++)
        {
            var id = await AddAsync(c, Application(c, last: "Runde" + round));
            await AcceptAsync(c, id);
            await ConfirmAsync(c, id, Bank(c, null, 30));
            var payment = await c.Db.FeePayments.AsNoTracking().SingleAsync(p => p.BankTransactionId == null);
            Guid[] credits = [await CreditAsync(c, 30m, "eins"), await CreditAsync(c, 30m, "zwei"), await CreditAsync(c, 30m, "drei")];
            async Task<bool> Try(Func<Ctx, Task> link)
            {
                try { await link(Build(c.ConnectionString, c.Clock, c.Club)); return true; }
                catch (DomainException) { return false; }
            }

            var results = await Task.WhenAll(
                Task.Run(() => Try(x => x.Service.ConfirmPaymentAsync(id, Bank(x, credits[0], 30)))),
                Task.Run(() => Try(x => x.Payments.LinkBankTransactionAsync(credits[1], payment.Id))),
                Task.Run(() => Try(x => x.Payments.LinkBankTransactionAsync(credits[2], payment.Id))));
            Assert.Single(results, r => r);
            c.Db.ChangeTracker.Clear();
            var used = Assert.Single(await c.Db.BankTransactions.Where(t => credits.Contains(t.Id) && (t.MatchedClaimId != null || t.MatchedApplicationId != null)).ToListAsync());
            Assert.Equal(used.Id, (await c.Db.FeePayments.SingleAsync(p => p.Id == payment.Id)).BankTransactionId);
            Assert.Equal(1, await c.Db.CashEntries.CountAsync(e => e.FeeClaimId == payment.ClaimId));
        }
        Assert.Null(await AuditChain.FirstBrokenAsync(c.Db));
    }

    [Fact]
    public async Task Concurrent_decisions_succeed_once_and_numbers_stay_unique()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c, "youth"));
        var p = await c.Service.PreviewAcceptanceAsync(id, new(MemberType.Supporting, null, null));
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
        {
            var own = Build(c.ConnectionString, c.Clock, c.Club);
            try
            {
                if (i % 2 == 0) await own.Service.AcceptAsync(id, new(MemberType.Supporting, null, null, null, p.Subject, p.Body), null);
                else await own.Service.RejectAsync(id, new(Note, "Betreff", "Text"), null);
                return true;
            }
            catch (DomainException) { return false; }
        })));
        Assert.Single(results, r => r);
        c.Db.ChangeTracker.Clear();
        Assert.Equal((await GetAsync(c, id)).Status == ApplicationStatus.Completed ? 3 : 2, await c.Db.Members.CountAsync());

        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++) ids.Add(await AddAsync(c, Application(c, "youth", last: "Parallel" + i)));
        await Task.WhenAll(ids.Select(x => Task.Run(() => Build(c.ConnectionString, c.Clock, c.Club).Service
            .AcceptAsync(x, new(MemberType.Supporting, null, null, null, "Betreff", "Text"), null))));
        Assert.Equal(5, (await c.Db.Members.Where(m => m.LastName.StartsWith("Parallel")).Select(m => m.Number).ToListAsync()).Distinct().Count());
        Assert.Equal(5, (await c.Db.MembershipApplications.Where(a => ids.Contains(a.Id)).Select(a => a.Reference).ToListAsync()).Distinct().Count());
    }

    [Fact]
    public async Task Retention_removes_the_application_and_later_the_personal_parts_of_its_payments()
    {
        var c = await SetupAsync();
        var family = Application(c, "family", course: true);
        family.Household = [new() { FirstName = "Bert", LastName = "Beispiel", BirthDate = new DateOnly(1988, 1, 1), Email = "bert@example.org" }];
        family.ProofStorageKey = "applications/proof.pdf";
        var id = await AddAsync(c, family);
        await AcceptAsync(c, id);
        await ConfirmAsync(c, id, Bank(c, await CreditAsync(c, 140m, "MV-A-2026-0001 Musterfrau"), 40, 100));
        var head = await MemberAsync(c);
        head = await c.Db.Members.SingleAsync(m => m.Id == head.Id);
        head.Status = MemberStatus.Left;
        head.ExitDate = new DateOnly(2026, 6, 30);
        await c.Db.SaveChangesAsync();
        c.Db.ChangeTracker.Clear();

        var files = new LocalFileStore(Directory.CreateTempSubdirectory("vm-admission").FullName);
        await files.SaveAsync("applications/proof.pdf", new MemoryStream([1]));
        var retention = new RetentionService(c.Db, c.Clock, Options.Create(c.Club), NullLogger<RetentionService>.Instance, files);
        c.Clock.Now = new DateTimeOffset(2027, 6, 30, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(new RetentionRunResult(1, 0, 0), await retention.RunAsync());
        c.Db.ChangeTracker.Clear();
        Assert.Empty(await c.Db.MembershipApplications.ToListAsync());
        Assert.Empty(await c.Db.ApplicationPersons.ToListAsync());
        Assert.False(await c.Db.SentMails.AnyAsync(m => m.RelatedId == id));
        Assert.False(await c.Db.OutboxMails.AnyAsync(m => m.RelatedId == id));
        Assert.Null(await files.OpenAsync("applications/proof.pdf"));
        Assert.Equal((MemberStatus.Active, "bert@example.org"), await c.Db.Members.Where(m => m.FirstName == "Bert").Select(m => new ValueTuple<MemberStatus, string>(m.Status, m.Email)).SingleAsync());
        Assert.Equal("Anna Musterfrau", (await c.Db.BankTransactions.SingleAsync()).CounterpartyName); // BAO period

        c.Clock.Now = new DateTimeOffset(2034, 1, 1, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(3, (await retention.PreviewAsync()).Where(p => p.Action == RetentionService.ActionFinancial).Sum(p => p.Records));
        Assert.Equal(3, (await retention.RunAsync()).FinancialRecordsAnonymised);
        c.Db.ChangeTracker.Clear();
        var tx = await c.Db.BankTransactions.SingleAsync();
        Assert.Equal((null, null, null, 140m), (tx.CounterpartyName, tx.CounterpartyIban, tx.RemittanceInfo, tx.Amount));
        var lines = await c.Db.CashEntries.OrderBy(e => e.Amount).ToListAsync();
        Assert.Equal([(40m, RetentionService.AnonymisedBookingText, null), (100m, RetentionService.AnonymisedCourseText, (string?)null)],
            lines.Select(l => (l.Amount, l.Text, l.Counterparty)));
        Assert.Equal(0, (await retention.RunAsync()).FinancialRecordsAnonymised);
        Assert.DoesNotContain(await c.Db.AuditEntries.Where(a => a.Entity == nameof(MembershipApplication) || a.Entity == nameof(ApplicationPerson)).Select(a => a.Changes).ToListAsync(),
            x => x.Contains("Musterfrau") || x.Contains("Beispiel") || x.Contains("example.org"));
        Assert.Null(await AuditChain.FirstBrokenAsync(c.Db));
    }

    [Fact]
    public async Task Export_contains_application_and_course_payment_but_not_the_note()
    {
        var c = await SetupAsync();
        var id = await AddAsync(c, Application(c, course: true));
        await AcceptAsync(c, id);
        await ConfirmAsync(c, id, Bank(c, await CreditAsync(c, 120m, "MV-A-2026-0001"), 30, 90, Note));
        var member = await MemberAsync(c);
        c.Db.OnboardingItems.AddRange(
            new OnboardingItem { MemberId = member.Id, Kind = OnboardingKind.CourseWebsite, CreatedAt = c.Clock.Now, DoneAt = c.Clock.Now, DoneBy = "praesidentin" },
            new OnboardingItem { MemberId = Guid.NewGuid(), Kind = OnboardingKind.TelegramGroup, CreatedAt = c.Clock.Now });
        await c.Db.SaveChangesAsync();
        var json = JsonSerializer.Serialize(await new SelfService(c.Db, c.Clock, Options.Create(c.Club)).ExportAsync(member));
        using var doc = JsonDocument.Parse(json);
        var item = Assert.Single(doc.RootElement.GetProperty("onboarding").EnumerateArray());
        Assert.Equal(["CreatedAt", "DoneAt", "DoneBy", "Kind"], item.EnumerateObject().Select(p => p.Name).Order());
        // Not the login of whoever did it: that is data about another person.
        Assert.Equal(("CourseWebsite", "Verein"), (item.GetProperty("Kind").GetString(), item.GetProperty("DoneBy").GetString()));
        Assert.Equal("MV-A-2026-0001", doc.RootElement.GetProperty("application").GetProperty("Reference").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("declarations").GetArrayLength());
        Assert.Equal(1, doc.RootElement.GetProperty("payments").GetProperty("bankTransactions").GetArrayLength());
        Assert.Equal([30m, 90m], doc.RootElement.GetProperty("payments").GetProperty("bookings").EnumerateArray().Select(b => b.GetProperty("Amount").GetDecimal()).Order());
        Assert.DoesNotContain(Note, json);
        Assert.DoesNotContain("praesidentin", json);
        Assert.DoesNotContain("kassier@example.org", json); // recipients in the Präsidium are not the member's data
    }

    private WebApplicationFactory<Program> Factory()
    {
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "aa" + Guid.NewGuid().ToString("N") };
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Db", csb.ConnectionString);
            b.UseSetting("VM_ROLE", "api");
            b.UseSetting("Db:MigrateOnStart", "true");
            b.UseSetting("Club:Iban", "AT611904300234573201");
            b.UseSetting("Mail:FromAddress", "verein@example.org");
            b.ConfigureServices(s => s.AddAuthentication(o =>
            {
                o.DefaultAuthenticateScheme = "test";
                o.DefaultChallengeScheme = "test";
            }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { }));
        });
    }

    [Fact]
    public async Task Endpoints_are_for_the_deciding_roles_only_and_follow_the_contract()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        Guid id;
        await using (var scope = f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            var a = new MembershipApplication
            {
                Status = ApplicationStatus.Applied, FirstName = "Anna", LastName = "Musterfrau", Email = "anna@example.org", BirthDate = new DateOnly(1990, 1, 1),
                FeeCategory = "single", SubmittedAt = DateTimeOffset.UtcNow,
            };
            db.MembershipApplications.Add(a);
            await db.SaveChangesAsync();
            id = a.Id;
        }
        HttpRequestMessage Req(HttpMethod m, string path, string? role, object? body)
        {
            var r = new HttpRequestMessage(m, $"/api/membership-applications/{id}/{path}");
            if (role is not null) r.Headers.Add("X-Test-Roles", role);
            r.Headers.Add("X-Test-Email", "vize@example.org");
            r.Headers.Add("X-Test-Email-Verified", "true");
            if (body is not null) r.Content = JsonContent.Create(body);
            return r;
        }

        var all = new (HttpMethod Method, string Path, object? Body)[]
        {
            (HttpMethod.Post, "acceptance-preview", new { memberType = "Ordinary" }), (HttpMethod.Post, "accept", new { subject = "a", body = "b" }),
            (HttpMethod.Get, "rejection-preview", null), (HttpMethod.Post, "reject", new { internalNote = "x", subject = "a", body = "b" }),
            (HttpMethod.Post, "close", new { internalNote = "x" }),
            (HttpMethod.Get, "payment-suggestions", null), (HttpMethod.Post, "confirm-payment", new { kind = "Bank", paidOn = "2026-01-01", membershipFee = 30 }),
        };
        foreach (var (method, path, body) in all)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(Req(method, path, null, body))).StatusCode);
            foreach (var role in new[] { "kassier", "mitglied", "rechnungspruefer" })
                Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Req(method, path, role, body))).StatusCode);
        }

        var preview = await (await http.SendAsync(Req(HttpMethod.Post, "acceptance-preview", "vizepraesident",
            new { memberType = "Ordinary", exemptionProofUntil = (string?)null, courseFee = (decimal?)null }))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["body", "courseFee", "dueOn", "feeYear", "free", "membershipFee", "reference", "subject", "total"],
            preview.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var accept = new { memberType = "Ordinary", courseFee = 0, subject = preview.GetProperty("subject").GetString(), body = preview.GetProperty("body").GetString() };
        var answers = await Task.WhenAll(http.SendAsync(Req(HttpMethod.Post, "accept", "vizepraesident", accept)), http.SendAsync(Req(HttpMethod.Post, "accept", "praesident", accept)));
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.UnprocessableEntity], answers.Select(a => a.StatusCode).Order());

        var pay = new { transactionId = (Guid?)null, kind = "Bank", paidOn = "2026-01-01", membershipFee = 30m, courseFee = 0m, accountId = (Guid?)null, note = (string?)null };
        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(Req(HttpMethod.Post, "confirm-payment", "praesident", pay))).StatusCode);
        Assert.Equal(JsonValueKind.Array, (await (await http.SendAsync(Req(HttpMethod.Get, "payment-suggestions", "praesident", null))).Content.ReadFromJsonAsync<JsonElement>()).ValueKind);
        await using var check = f.Services.CreateAsyncScope();
        var done = await check.ServiceProvider.GetRequiredService<VereinsDb>().MembershipApplications.SingleAsync();
        Assert.Equal((ApplicationStatus.Completed, "vize@example.org"), (done.Status, done.DecidedByEmail));
    }
}

internal static class AdmissionTestQueries
{
    public static Task<List<OutboxAttachment>> OutboxAttachments(this VereinsDb db) => db.Set<OutboxAttachment>().AsNoTracking().ToListAsync();
}
