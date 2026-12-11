using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class MemberLifecycleRuleTests
{
    private static readonly ClubOptions Club = new();

    private static Member Student(DateOnly? until) =>
        new() { FeeCategory = "student", Status = MemberStatus.Active, ExemptionProofUntil = until };

    [Theory]
    [InlineData("2027-01-31", "2026-12-31", false)] // 31 days before: not yet
    [InlineData("2027-01-31", "2027-01-01", true)]  // exactly 30 days before
    [InlineData("2027-01-31", "2027-01-31", true)]  // last valid day
    [InlineData("2027-01-31", "2027-02-01", false)] // expired: the fee run handles it
    public void Proof_warning_window_is_30_days(string until, string today, bool due) =>
        Assert.Equal(due, MemberLifecycleRules.ProofWarningDue(Student(DateOnly.Parse(until)), DateOnly.Parse(today), Club));

    [Fact]
    public void No_proof_warning_for_categories_without_proof_or_inactive_members()
    {
        var today = new DateOnly(2027, 1, 10);
        var until = new DateOnly(2027, 1, 31);
        Assert.False(MemberLifecycleRules.ProofWarningDue(new Member { FeeCategory = "single", Status = MemberStatus.Active, ExemptionProofUntil = until }, today, Club));
        Assert.False(MemberLifecycleRules.ProofWarningDue(new Member { FeeCategory = "student", Status = MemberStatus.Left, ExemptionProofUntil = until }, today, Club));
        Assert.False(MemberLifecycleRules.ProofWarningDue(Student(null), today, Club));
        Assert.True(MemberLifecycleRules.ProofWarningDue(Student(until), today, new ClubOptions { ExemptionProofWarningDays = 30 }));
        Assert.False(MemberLifecycleRules.ProofWarningDue(Student(until), today, new ClubOptions { ExemptionProofWarningDays = 7 }));
    }

    [Fact]
    public void Expired_student_proof_at_fee_run_means_normal_fee()
    {
        // UC-M-03 AC: the proof expires before the due date of the next fee run.
        var m = Student(new DateOnly(2027, 1, 31));
        Assert.Equal("student", FeeRules.EffectiveCategory(m, new DateOnly(2027, 1, 31), Club).Key);
        var after = FeeRules.EffectiveCategory(m, new DateOnly(2027, 2, 1), Club);
        Assert.Equal("single", after.Key);
        Assert.Equal(30m, after.Amount);
    }

    [Fact]
    public void Termination_letter_only_for_decided_terminations()
    {
        var resolution = Guid.NewGuid();
        Member Left(ExitReason r, Guid? res) => new() { Status = MemberStatus.Left, ExitReason = r, ExitDate = new DateOnly(2027, 2, 12), ExitResolutionId = res };
        Assert.True(MemberLifecycleRules.HasTerminationLetter(Left(ExitReason.Arrears, resolution)));
        Assert.True(MemberLifecycleRules.HasTerminationLetter(Left(ExitReason.Expelled, resolution)));
        Assert.False(MemberLifecycleRules.HasTerminationLetter(Left(ExitReason.Voluntary, resolution)));
        Assert.False(MemberLifecycleRules.HasTerminationLetter(Left(ExitReason.Arrears, null)));
        Assert.False(MemberLifecycleRules.HasTerminationLetter(new Member { Status = MemberStatus.Active, ExitReason = ExitReason.Arrears, ExitResolutionId = resolution }));
    }

    [Fact]
    public void Renders_termination_letters()
    {
        var club = new ClubOptions { Name = "Musterverein", Iban = "AT611904300234573201" };
        var m = new Member
        {
            Number = 7, FirstName = "Anna", LastName = "Musterfrau", Street = "Hauptplatz 1", PostalCode = "1010", City = "Wien",
            Status = MemberStatus.Left, ExitReason = ExitReason.Arrears, ExitDate = new DateOnly(2027, 2, 12),
        };
        var r = new Resolution { Body = ResolutionBody.Praesidium, Number = 3, Date = new DateOnly(2027, 2, 12), Title = "Beendigung", Outcome = ResolutionOutcome.Adopted };
        var claim = new FeeClaim { Year = 2027, Amount = 30m, DueDate = new DateOnly(2026, 12, 11), Reference = "MV-2027-0007" };
        var pdf = TerminationLetterPdf.Render(club, m, r, [claim], new DateOnly(2027, 2, 13));
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        if (Environment.GetEnvironmentVariable("VM_DEBUG_PDF") is { } path) File.WriteAllBytes(path, pdf);

        m.ExitReason = ExitReason.Expelled;
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(TerminationLetterPdf.Render(club, m, r, [], new DateOnly(2027, 2, 13)), 0, 4));

        m.ExitReason = ExitReason.Voluntary;
        Assert.Throws<InvalidOperationException>(() => TerminationLetterPdf.Render(club, m, r, [], new DateOnly(2027, 2, 13)));
    }
}

[Trait("Category", "Integration")]
public class MemberLifecycleTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private sealed record Ctx(VereinsDb Db, FixedClock Clock, FakeMail Mail, ClubOptions Club, MemberService Members, ResolutionService Resolutions,
        MemberNotifier Notifier, MemberLifecycleService Lifecycle);

    private async Task<Ctx> SetupAsync(ClubOptions? club = null)
    {
        club ??= new ClubOptions { Name = "Musterverein", Iban = "AT611904300234573201", ReferencePrefix = "MV" };
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "l" + Guid.NewGuid().ToString("N") };
        var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(csb.ConnectionString).UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(new SystemActor(), clock)).Options);
        await db.Database.EnsureCreatedAsync();

        // Invented Präsidium.
        db.Members.AddRange(
            new Member { Number = 1, FirstName = "Paula", LastName = "Test", Email = "praesidentin@example.org", Status = MemberStatus.Active, Type = MemberType.Ordinary, PraesidiumFunction = "Präsidentin" },
            new Member { Number = 2, FirstName = "Karl", LastName = "Test", Email = "kassier@example.org", Status = MemberStatus.Active, Type = MemberType.Ordinary, PraesidiumFunction = "Kassier" },
            new Member { Number = 3, FirstName = "Ex", LastName = "Test", Email = "ex@example.org", Status = MemberStatus.Left, PraesidiumFunction = "Kassier" });
        await db.SaveChangesAsync();

        var mail = new FakeMail();
        var o = Options.Create(club);
        var notifier = new MemberNotifier(db, mail, o, clock, NullLogger<MemberNotifier>.Instance);
        return new Ctx(db, clock, mail, club, new MemberService(db, clock, o, notifier), new ResolutionService(db, clock), notifier,
            new MemberLifecycleService(db, clock, o));
    }

    private static ApplicationInput Application(string last, string email, string category = "single") =>
        new("Test", last, email, null, null, null, null, null, null, category, true, null);

    private static async Task<Member> AdmitAsync(Ctx c, string last, string category = "single", MemberType type = MemberType.Supporting)
    {
        var m = await c.Members.ApplyAsync(Application(last, $"{last.ToLowerInvariant()}@example.org", category));
        var r = await c.Resolutions.RecordAsync(new(ResolutionBody.Praesidium, $"Aufnahme {last}", "", 3, 0, 0, null));
        return await c.Members.AdmitAsync(m.Id, r.Id, type);
    }

    [Fact]
    public async Task Application_notifies_the_Praesidium_and_charges_no_fee()
    {
        var c = await SetupAsync();
        var m = await c.Members.ApplyAsync(Application("Neumann", "neumann@example.org"));

        Assert.Equal(MemberStatus.Applied, m.Status);
        Assert.Equal(["kassier@example.org", "praesidentin@example.org"], c.Mail.Sent.Select(s => s.To).Order().ToArray());
        Assert.All(c.Mail.Sent, s => Assert.Equal("Neuer Mitgliedsantrag: Test Neumann", s.Subject));
        Assert.Equal(2, await c.Db.SentMails.CountAsync(s => s.Kind == MemberNotifier.ApplicationKind && s.RelatedId == m.Id));

        // UC-M-01 AC: no fee before admission.
        var fees = new FeeService(c.Db, Options.Create(c.Club), new Vereinsmeier.Api.Cash.CashService(c.Db, new SystemActor(), c.Clock, Options.Create(c.Club)));
        Assert.DoesNotContain(await fees.PreviewAsync(2027, new DateOnly(2026, 12, 11)), l => l.MemberId == m.Id);
    }

    [Fact]
    public async Task Configured_application_recipients_replace_the_Praesidium_addresses()
    {
        var c = await SetupAsync(new ClubOptions { Name = "Musterverein", ApplicationNotificationEmails = ["antraege@example.org"] });
        await c.Members.ApplyAsync(Application("Neumann", "neumann@example.org"));
        Assert.Equal("antraege@example.org", Assert.Single(c.Mail.Sent).To);
    }

    [Fact]
    public async Task Admission_sends_a_welcome_mail()
    {
        var c = await SetupAsync();
        var m = await AdmitAsync(c, "Neumann", type: MemberType.Ordinary);
        var welcome = Assert.Single(c.Mail.Sent, s => s.To == "neumann@example.org");
        Assert.Equal("Willkommen bei Musterverein", welcome.Subject);
        Assert.Contains("ordentliches Mitglied", welcome.Body);
        Assert.Contains($"Mitgliedsnummer {m.Number}", welcome.Body);
        Assert.True(await c.Db.SentMails.AnyAsync(s => s.Kind == MemberNotifier.WelcomeKind && s.RelatedId == m.Id));
    }

    [Fact]
    public async Task Kassier_is_warned_once_30_days_before_a_proof_expires_and_the_fee_run_charges_the_normal_fee()
    {
        var c = await SetupAsync();
        var m = await AdmitAsync(c, "Studentin", "student");
        m.ExemptionProofUntil = new DateOnly(2027, 1, 31);
        await c.Db.SaveChangesAsync();
        c.Mail.Sent.Clear();

        c.Clock.Now = new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, await c.Notifier.ExemptionProofWarningsAsync());

        c.Clock.Now = new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, await c.Notifier.ExemptionProofWarningsAsync());
        var warning = Assert.Single(c.Mail.Sent);
        Assert.Equal("kassier@example.org", warning.To); // not the former Kassier who left
        Assert.Contains("31.01.2027", warning.Subject);

        c.Clock.Now = c.Clock.Now.AddDays(1);
        Assert.Equal(0, await c.Notifier.ExemptionProofWarningsAsync()); // no duplicate

        // Fee run after the proof expired: normal fee.
        var fees = new FeeService(c.Db, Options.Create(c.Club), new Vereinsmeier.Api.Cash.CashService(c.Db, new SystemActor(), c.Clock, Options.Create(c.Club)));
        var claim = Assert.Single(await fees.CreateRunAsync(2027, new DateOnly(2027, 2, 15)), x => x.MemberId == m.Id);
        Assert.Equal("single", claim.Category);
        Assert.Equal(30m, claim.Amount);

        // A renewed proof is warned again before it expires.
        m.ExemptionProofUntil = new DateOnly(2027, 9, 30);
        await c.Db.SaveChangesAsync();
        c.Mail.Sent.Clear();
        c.Clock.Now = new DateTimeOffset(2027, 8, 31, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, await c.Notifier.ExemptionProofWarningsAsync());
        Assert.Equal(0, await c.Notifier.ExemptionProofWarningsAsync());
    }

    [Fact]
    public async Task Member_type_changes_only_by_adopted_resolution_with_history_and_audit()
    {
        var c = await SetupAsync();
        var m = await AdmitAsync(c, "Neumann");
        Assert.Equal(MemberType.Supporting, m.Type);

        var rejected = await c.Resolutions.RecordAsync(new(ResolutionBody.Praesidium, "Neumann ordentlich", "", 1, 3, 0, null));
        await Assert.ThrowsAsync<DomainException>(() => c.Lifecycle.ChangeTypeAsync(m.Id, MemberType.Ordinary, rejected.Id));
        await Assert.ThrowsAsync<DomainException>(() => c.Lifecycle.ChangeTypeAsync(m.Id, MemberType.Ordinary, m.AdmissionResolutionId!.Value));
        await Assert.ThrowsAsync<DomainException>(() => c.Lifecycle.ChangeTypeAsync(m.Id, MemberType.Supporting, rejected.Id));
        Assert.Equal(MemberType.Supporting, (await c.Db.Members.FindAsync(m.Id))!.Type);

        var adopted = await c.Resolutions.RecordAsync(new(ResolutionBody.Praesidium, "Neumann ordentlich", "", 3, 0, 0, null));
        c.Clock.Now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        var change = await c.Lifecycle.ChangeTypeAsync(m.Id, MemberType.Ordinary, adopted.Id);
        Assert.Equal((MemberType.Supporting, MemberType.Ordinary, new DateOnly(2026, 12, 9)), (change.From, change.To, change.Date));
        await Assert.ThrowsAsync<DomainException>(() => c.Lifecycle.ChangeTypeAsync(m.Id, MemberType.Supporting, adopted.Id));

        var back = await c.Resolutions.RecordAsync(new(ResolutionBody.Praesidium, "Neumann Förder", "", 3, 0, 0, null));
        await c.Lifecycle.ChangeTypeAsync(m.Id, MemberType.Supporting, back.Id);

        var dto = (await c.Lifecycle.GetAsync(m.Id))!;
        Assert.Equal("Supporting", dto.Type);
        Assert.Equal(2, dto.TypeChanges.Count);
        Assert.Contains(dto.TypeChanges, t => t.From == "Supporting" && t.To == "Ordinary" && t.ResolutionLabel == adopted.Label);
        Assert.Equal(2, await c.Db.AuditEntries.CountAsync(a => a.Entity == nameof(MemberTypeChange)));
        Assert.True(await c.Db.AuditEntries.CountAsync(a => a.Entity == nameof(Member) && a.EntityId == m.Id && a.Changes.Contains("\"Type\"")) >= 2);
        Assert.Null(await AuditChain.FirstBrokenAsync(c.Db));
    }

    [Fact]
    public async Task Termination_letter_only_after_a_resolution_decided()
    {
        var c = await SetupAsync();
        var m = await AdmitAsync(c, "Neumann");
        var fees = new FeeService(c.Db, Options.Create(c.Club), new Vereinsmeier.Api.Cash.CashService(c.Db, new SystemActor(), c.Clock, Options.Create(c.Club)));
        await fees.CreateRunAsync(2027, new DateOnly(2026, 12, 11));

        // The tool suggests, nothing ends automatically.
        c.Clock.Now = new DateTimeOffset(2027, 2, 12, 10, 0, 0, TimeSpan.Zero);
        Assert.Contains(await fees.TerminationSuggestionsAsync(new DateOnly(2027, 2, 12)), x => x.MemberId == m.Id);
        Assert.Equal(MemberStatus.Active, (await c.Db.Members.FindAsync(m.Id))!.Status);
        Assert.Null(await c.Lifecycle.TerminationLetterAsync(m.Id));

        var rejected = await c.Resolutions.RecordAsync(new(ResolutionBody.Praesidium, "Beendigung Neumann", "", 1, 3, 0, null));
        await Assert.ThrowsAsync<DomainException>(() => c.Members.ExitAsync(m.Id, ExitReason.Arrears, new DateOnly(2027, 2, 12), rejected.Id));

        var adopted = await c.Resolutions.RecordAsync(new(ResolutionBody.Praesidium, "Beendigung Neumann", "", 3, 0, 0, null));
        await c.Members.ExitAsync(m.Id, ExitReason.Arrears, new DateOnly(2027, 2, 12), adopted.Id);
        var letter = await c.Lifecycle.TerminationLetterAsync(m.Id);
        Assert.NotNull(letter);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(letter.Value.Pdf, 0, 4));
        Assert.True((await c.Lifecycle.GetAsync(m.Id))!.TerminationLetterAvailable);

        // Voluntary exit: no termination letter.
        var v = await AdmitAsync(c, "Freiwillig");
        await c.Members.ExitAsync(v.Id, ExitReason.Voluntary, new DateOnly(2027, 3, 31), null);
        Assert.Null(await c.Lifecycle.TerminationLetterAsync(v.Id));
    }
}
