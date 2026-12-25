using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Archive;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.CircularMails;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Handover;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Privacy;
using Vereinsmeier.Api.Receipts;
using Vereinsmeier.Api.Recognition;
using Vereinsmeier.Api.Takeover;
using Vereinsmeier.Api.Tasks;

namespace Vereinsmeier.Api.Platform;

public sealed class VereinsDb(DbContextOptions<VereinsDb> options) : DbContext(options)
{
    public DbSet<Member> Members => Set<Member>();
    public DbSet<Resolution> Resolutions => Set<Resolution>();
    public DbSet<FeeClaim> FeeClaims => Set<FeeClaim>();
    public DbSet<BankTransaction> BankTransactions => Set<BankTransaction>();
    public DbSet<FeePayment> FeePayments => Set<FeePayment>();
    public DbSet<PaymentCorrection> PaymentCorrections => Set<PaymentCorrection>();
    public DbSet<Receipt> Receipts => Set<Receipt>();
    public DbSet<CashAccount> CashAccounts => Set<CashAccount>();
    public DbSet<CashEntry> CashEntries => Set<CashEntry>();
    public DbSet<FiscalYear> FiscalYears => Set<FiscalYear>();
    public DbSet<BankStatementBalance> BankStatementBalances => Set<BankStatementBalance>();
    public DbSet<YearEndBalance> YearEndBalances => Set<YearEndBalance>();
    public DbSet<AuditFinding> AuditFindings => Set<AuditFinding>();
    public DbSet<AuditReport> AuditReports => Set<AuditReport>();
    public DbSet<Meeting> Meetings => Set<Meeting>();
    public DbSet<MeetingPerson> MeetingPersons => Set<MeetingPerson>();
    public DbSet<AssemblyInvitation> AssemblyInvitations => Set<AssemblyInvitation>();
    public DbSet<Motion> Motions => Set<Motion>();
    public DbSet<SentMail> SentMails => Set<SentMail>();
    public DbSet<CircularResolution> CircularResolutions => Set<CircularResolution>();
    public DbSet<CircularVote> CircularVotes => Set<CircularVote>();
    public DbSet<InventoryItem> InventoryItems => Set<InventoryItem>();
    public DbSet<Loan> Loans => Set<Loan>();
    public DbSet<MaintenanceRecord> MaintenanceRecords => Set<MaintenanceRecord>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<MemberTypeChange> MemberTypeChanges => Set<MemberTypeChange>();
    public DbSet<AccountLink> AccountLinks => Set<AccountLink>();
    public DbSet<LoginRemoval> LoginRemovals => Set<LoginRemoval>();
    public DbSet<OutboxMail> OutboxMails => Set<OutboxMail>();
    public DbSet<ClubSettings> ClubSettings => Set<ClubSettings>();
    public DbSet<MembershipApplication> MembershipApplications => Set<MembershipApplication>();
    public DbSet<ApplicationPerson> ApplicationPersons => Set<ApplicationPerson>();
    public DbSet<Declaration> Declarations => Set<Declaration>();
    public DbSet<ApplicationReferenceCounter> ApplicationReferenceCounters => Set<ApplicationReferenceCounter>();
    public DbSet<AuditorTerm> AuditorTerms => Set<AuditorTerm>();
    public DbSet<ClubTask> Tasks => Set<ClubTask>();
    public DbSet<TaskQuestion> TaskQuestions => Set<TaskQuestion>();
    public DbSet<OnboardingItem> OnboardingItems => Set<OnboardingItem>();
    public DbSet<TakeoverSource> TakeoverSources => Set<TakeoverSource>();
    public DbSet<TakeoverRow> TakeoverRows => Set<TakeoverRow>();
    public DbSet<TakeoverPerson> TakeoverPersons => Set<TakeoverPerson>();
    public DbSet<TakeoverRejection> TakeoverRejections => Set<TakeoverRejection>();
    public DbSet<TakeoverInvitation> TakeoverInvitations => Set<TakeoverInvitation>();

    public DbSet<MemberFeeChange> MemberFeeChanges => Set<MemberFeeChange>();
    public DbSet<MemberCorrection> MemberCorrections => Set<MemberCorrection>();
    public DbSet<ClaimWriteOff> ClaimWriteOffs => Set<ClaimWriteOff>();
    public DbSet<ExpenseApproval> ExpenseApprovals => Set<ExpenseApproval>();
    public DbSet<DunningPause> DunningPauses => Set<DunningPause>();
    public DbSet<FeeReminder> FeeReminders => Set<FeeReminder>();
    public DbSet<MeetingAgendaClaim> MeetingAgendaClaims => Set<MeetingAgendaClaim>();
    public DbSet<MembershipEnding> MembershipEndings => Set<MembershipEnding>();
    public DbSet<EndingReason> EndingReasons => Set<EndingReason>();

    public DbSet<PrivacySettings> PrivacySettings => Set<PrivacySettings>();
    public DbSet<ProcessingActivity> ProcessingActivities => Set<ProcessingActivity>();
    public DbSet<RecordVersion> RecordVersions => Set<RecordVersion>();
    public DbSet<Processor> Processors => Set<Processor>();
    public DbSet<RecognitionSetting> RecognitionSettings => Set<RecognitionSetting>();
    public DbSet<RecognitionJob> RecognitionJobs => Set<RecognitionJob>();
    public DbSet<RecognitionImage> RecognitionImages => Set<RecognitionImage>();
    public DbSet<RecognitionUsageDay> RecognitionUsage => Set<RecognitionUsageDay>();
    public DbSet<DataSubjectRequest> DataSubjectRequests => Set<DataSubjectRequest>();
    public DbSet<DataBreach> DataBreaches => Set<DataBreach>();
    public DbSet<PrivacyInformation> PrivacyInformation => Set<PrivacyInformation>();
    public DbSet<ConsentTextVersion> ConsentTextVersions => Set<ConsentTextVersion>();
    public DbSet<PrivacyReview> PrivacyReviews => Set<PrivacyReview>();
    public DbSet<SecurityCheck> SecurityChecks => Set<SecurityCheck>();

    public DbSet<CircularMail> CircularMails => Set<CircularMail>();
    public DbSet<CircularAttachment> CircularAttachments => Set<CircularAttachment>();
    public DbSet<CircularRecipient> CircularRecipients => Set<CircularRecipient>();
    public DbSet<CircularTestMail> CircularTestMails => Set<CircularTestMail>();
    public DbSet<OfficeTerm> OfficeTerms => Set<OfficeTerm>();
    public DbSet<AuthorityReport> AuthorityReports => Set<AuthorityReport>();
    public DbSet<ClubServiceAddress> ClubServiceAddresses => Set<ClubServiceAddress>();

    public DbSet<EntrustedEntry> EntrustedEntries => Set<EntrustedEntry>();
    public DbSet<HandoverChecklist> HandoverChecklists => Set<HandoverChecklist>();
    public DbSet<HandoverItem> HandoverItems => Set<HandoverItem>();
    public DbSet<ArchiveBatch> ArchiveBatches => Set<ArchiveBatch>();
    public DbSet<ArchiveScan> ArchiveScans => Set<ArchiveScan>();
    public DbSet<ArchivePage> ArchivePages => Set<ArchivePage>();
    public DbSet<ArchiveFileDeletion> ArchiveFileDeletions => Set<ArchiveFileDeletion>();
    public DbSet<ArchiveDocument> ArchiveDocuments => Set<ArchiveDocument>();

    private const long AuditLock = 7300802;

    /// <summary>
    /// Saves with audited changes run one after the other (advisory lock until the transaction ends), so that
    /// two parallel saves cannot continue the audit chain from the same entry.
    /// </summary>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        PrivacyMapping.GuardRecords(this);
        MailOutbox.LinkSentMails(this);
        var audited = ChangeTracker.Entries().Any(e => e.Entity is IAudited && e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted);
        if (!audited) return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);

        await using var own = Database.CurrentTransaction is null ? await Database.BeginTransactionAsync(cancellationToken) : null;
        await Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({AuditLock})", cancellationToken);
        var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (own is not null) await own.CommitAsync(cancellationToken);
        return saved;
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Member>(e =>
        {
            e.HasIndex(m => m.Number).IsUnique();
            e.HasIndex(m => m.Email);
            e.Property(m => m.Type).HasConversion<string>();
            e.Property(m => m.Status).HasConversion<string>();
            e.Property(m => m.ExitReason).HasConversion<string>();
            e.Ignore(m => m.FullName);
        });
        b.Entity<Resolution>(e =>
        {
            e.HasIndex(r => new { r.Body, r.Historic, r.Date, r.Number }).IsUnique();
            e.Ignore(r => r.EnteredLaterOn);
            // The own series of taken-over resolutions (UC-T-06) counts up without repeating a number.
            e.HasIndex(r => new { r.Body, r.Number }).IsUnique().HasFilter("historic");
            e.Property(r => r.Body).HasConversion<string>();
            e.Property(r => r.Outcome).HasConversion<string>();
            e.Property(r => r.Kind).HasConversion<string>().HasDefaultValue(ResolutionKind.Ordinary);
            e.Ignore(r => r.Label);
        });
        b.Entity<FeeClaim>(e =>
        {
            e.HasIndex(c => new { c.MemberId, c.Year }).IsUnique();
            e.HasIndex(c => c.Reference).IsUnique();
            e.Property(c => c.Status).HasConversion<string>();
            e.Property(c => c.Amount).HasPrecision(10, 2);
            e.Property(c => c.PaidAmount).HasPrecision(10, 2);
            e.Ignore(c => c.Outstanding);
        });
        b.Entity<BankTransaction>(e =>
        {
            e.HasIndex(t => t.ExternalId).IsUnique();
            e.HasIndex(t => t.MatchedApplicationId);
            e.Property(t => t.Amount).HasPrecision(12, 2);
        });
        b.Entity<FeePayment>(e =>
        {
            e.HasIndex(p => p.ClaimId);
            e.HasIndex(p => p.BankTransactionId).IsUnique();
            e.Property(p => p.Kind).HasConversion<string>();
            e.Property(p => p.Amount).HasPrecision(10, 2);
        });
        b.Entity<PaymentCorrection>(e =>
        {
            e.HasIndex(c => c.BankTransactionId);
            e.HasIndex(c => c.ClaimId);
            e.Property(c => c.Kind).HasConversion<string>();
            e.Property(c => c.Amount).HasPrecision(12, 2);
        });
        b.Entity<Receipt>(e =>
        {
            e.HasIndex(r => r.Sha256).IsUnique();
            e.HasIndex(r => r.BankTransactionId);
            e.Property(r => r.Source).HasConversion<string>();
            e.Property(r => r.Status).HasConversion<string>();
            e.Property(r => r.SuggestedAmount).HasPrecision(12, 2);
            e.Property(r => r.Amount).HasPrecision(12, 2);
        });
        b.Entity<CashAccount>(e =>
        {
            e.Property(a => a.Kind).HasConversion<string>();
            e.Property(a => a.OpeningBalance).HasPrecision(12, 2);
        });
        b.Entity<CashEntry>(e =>
        {
            e.HasIndex(x => new { x.AccountId, x.Date });
            // Not unique: one payment for membership and course fee is split into two lines.
            e.HasIndex(x => x.BankTransactionId);
            e.HasIndex(x => x.ApplicationId);
            e.Property(x => x.Status).HasConversion<string>();
            e.Property(x => x.Amount).HasPrecision(12, 2);
        });
        // Nobody approves the same entry twice.
        b.Entity<ExpenseApproval>(e => e.HasIndex(a => new { a.EntryId, a.Round, a.Account }).IsUnique());
        b.Entity<FiscalYear>(e => e.HasIndex(f => f.Year).IsUnique());
        b.Entity<BankStatementBalance>(e =>
        {
            e.HasIndex(x => new { x.AccountId, x.Date }).IsUnique();
            e.Property(x => x.Amount).HasPrecision(12, 2);
        });
        b.Entity<YearEndBalance>(e =>
        {
            e.HasIndex(x => new { x.Year, x.AccountId }).IsUnique();
            e.Property(x => x.Source).HasConversion<string>();
            e.Property(x => x.StatementBalance).HasPrecision(12, 2);
            e.Property(x => x.AcknowledgedDifference).HasPrecision(12, 2);
        });
        b.Entity<AuditFinding>(e =>
        {
            e.HasIndex(x => x.Year);
            e.Property(x => x.Status).HasConversion<string>();
        });
        b.Entity<AuditReport>(e =>
        {
            e.HasIndex(x => x.Year).IsUnique();
            e.Property(x => x.Recommendation).HasConversion<string>();
        });
        b.Entity<Meeting>(e =>
        {
            e.Property(m => m.Body).HasConversion<string>();
            e.PrimitiveCollection(m => m.VotingTypes).ElementType(t => t.HasConversion<string>());
        });
        b.Entity<MeetingPerson>(e =>
        {
            e.HasIndex(p => new { p.MeetingId, p.MemberId }).IsUnique();
            e.HasIndex(p => p.MemberId);
        });
        b.Entity<AssemblyInvitation>(e =>
        {
            e.HasIndex(i => new { i.MeetingId, i.MemberId }).IsUnique();
            e.HasIndex(i => i.MemberId);
        });
        b.Entity<Motion>(e => e.HasIndex(m => m.MeetingId));
        b.Entity<CircularResolution>(e =>
        {
            e.Property(c => c.Status).HasConversion<string>();
            e.Ignore(c => c.EligibleMemberIds);
            e.HasIndex(c => c.Status);
            // Postgres xmin as row version: two evaluations of the same circular cannot both succeed.
            e.Property<uint>("Version").IsRowVersion();
        });
        b.Entity<CircularVote>(e =>
        {
            e.HasIndex(v => new { v.CircularId, v.MemberId }).IsUnique();
            e.Property(v => v.Choice).HasConversion<string>();
        });
        b.Entity<SentMail>(e =>
        {
            e.HasIndex(m => m.RelatedId);
            e.HasIndex(m => m.OutboxMailId);
        });
        b.Entity<OutboxMail>(e =>
        {
            e.HasIndex(m => new { m.Status, m.NextAttemptAt });
            e.Property(m => m.Status).HasConversion<string>();
            e.HasMany(m => m.Attachments).WithOne().HasForeignKey(a => a.OutboxMailId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<OutboxAttachment>().ToTable("outbox_attachments");
        b.Entity<ClubSettings>(e =>
        {
            e.Property(s => s.ApprovalThreshold).HasPrecision(12, 2);
            e.Property(s => s.FeeCategories).HasColumnType("text");
            e.Property(s => s.DunningLevels).HasColumnType("text");
            e.Property(s => s.MailTemplates).HasColumnType("text");
            e.Property(s => s.Application).HasColumnType("text");
            e.Property(s => s.Course).HasColumnType("text");
            e.Property(s => s.MemberTypes).HasColumnType("text").HasDefaultValue("");
            e.Property(s => s.Auditors).HasColumnType("text").HasDefaultValue("");
            e.Property(s => s.CircularMail).HasColumnType("text").HasDefaultValue("");
            e.Property(s => s.Offices).HasColumnType("text").HasDefaultValue("");
            e.Property(s => s.Tasks).HasColumnType("text").HasDefaultValue("");
            e.Property(s => s.Handover).HasColumnType("text").HasDefaultValue("");
            e.Property(s => s.Statutes).HasColumnType("text").HasDefaultValue("");
        });
        b.Entity<MembershipApplication>(e =>
        {
            e.HasIndex(a => a.Email);
            e.HasIndex(a => a.Status);
            e.HasIndex(a => a.Reference).IsUnique();
            e.HasIndex(a => a.ConfirmTokenHash).IsUnique();
            e.HasIndex(a => a.GuardianTokenHash).IsUnique();
            e.HasIndex(a => a.MemberId);
            e.Property(a => a.Status).HasConversion<string>();
            e.Property(a => a.MemberType).HasConversion<string>();
            e.Property(a => a.MembershipFee).HasPrecision(10, 2);
            e.Property(a => a.CourseFee).HasPrecision(10, 2);
            e.Ignore(a => a.FullName);
            e.Ignore(a => a.Total);
            e.Ignore(a => a.CoursePaid);
            e.HasMany(a => a.Household).WithOne().HasForeignKey(p => p.ApplicationId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(a => a.Declarations).WithOne().HasForeignKey(d => d.ApplicationId).OnDelete(DeleteBehavior.Cascade);
            // Postgres xmin as row version: two people cannot decide the same application twice.
            e.Property<uint>("Version").IsRowVersion();
        });
        b.Entity<ApplicationReferenceCounter>(e =>
        {
            e.HasKey(c => c.Year);
            e.Property(c => c.Year).ValueGeneratedNever();
        });
        b.Entity<Declaration>(e =>
        {
            e.HasIndex(d => d.MemberId);
            e.Property(d => d.Kind).HasConversion<string>();
        });
        b.Entity<OnboardingItem>(e =>
        {
            e.HasIndex(i => new { i.MemberId, i.Kind }).IsUnique();
            e.Property(i => i.Kind).HasConversion<string>();
        });
        b.Entity<InventoryItem>(e =>
        {
            e.HasIndex(i => i.Number).IsUnique();
            e.Property(i => i.Condition).HasConversion<string>();
            e.Property(i => i.Value).HasPrecision(12, 2);
            e.Ignore(i => i.Label);
        });
        b.Entity<Loan>(e =>
        {
            e.HasIndex(l => new { l.ItemId, l.ReturnedOn });
            e.HasIndex(l => l.ItemId).IsUnique().HasFilter("returned_on IS NULL");
            e.Property(l => l.ReturnCondition).HasConversion<string>();
        });
        b.Entity<MaintenanceRecord>(e => e.HasIndex(r => r.ItemId));
        b.Entity<AuditorTerm>(e =>
        {
            e.HasIndex(t => t.MemberId);
            e.HasIndex(t => t.Email);
            e.HasIndex(t => t.ResolutionId);
            e.Property(t => t.Appointment).HasConversion<string>();
            // Postgres xmin as row version: two people cannot end or change the same term at once.
            e.Property<uint>("Version").IsRowVersion();
        });
        b.Entity<MemberTypeChange>(e =>
        {
            e.HasIndex(c => c.MemberId);
            e.Property(c => c.From).HasConversion<string>();
            e.Property(c => c.To).HasConversion<string>();
        });
        b.Entity<MemberFeeChange>(e => e.HasIndex(c => c.MemberId));
        b.Entity<MemberCorrection>(e => e.HasIndex(c => c.MemberId));
        b.Entity<ClaimWriteOff>(e =>
        {
            e.HasIndex(w => w.ClaimId).IsUnique();
            e.Property(w => w.Amount).HasPrecision(10, 2);
        });
        b.Entity<DunningPause>(e => e.HasIndex(p => p.MemberId));
        b.Entity<FeeReminder>(e => e.HasIndex(r => r.ClaimId));
        b.Entity<MeetingAgendaClaim>(e =>
        {
            e.HasIndex(a => a.MeetingId);
            e.HasIndex(a => a.ClaimId);
        });
        b.Entity<MembershipEnding>(e =>
        {
            e.HasIndex(x => x.MemberId);
            e.HasIndex(x => x.ResolutionId);
            e.Property(x => x.Reason).HasConversion<string>();
            e.Property(x => x.InformedBy).HasConversion<string>();
        });
        b.Entity<EndingReason>(e => e.HasIndex(r => r.EndingId));
        TakeoverModel.Configure(b);
        ArchiveModel.Configure(b);
        RecognitionModel.Configure(b);
        b.Entity<LoginRemoval>().Property(r => r.Reason).HasConversion<string>();
        b.Entity<AccountLink>(e =>
        {
            e.HasIndex(l => l.Subject).IsUnique();
            e.HasIndex(l => l.MemberId).IsUnique().HasFilter("status = 'Confirmed'");
            e.Property(l => l.Status).HasConversion<string>();
        });
        b.AddPrivacy();
        b.AddCircularMails();
        b.AddReviews();
        b.AddOffices();
        b.AddTasks();
        b.AddHandover();
        b.Entity<AuditEntry>(e =>
        {
            e.HasIndex(a => new { a.Entity, a.EntityId });
            // text, not jsonb: jsonb normalises the JSON and would break the hash chain.
            e.Property(a => a.Changes).HasColumnType("text");
        });
    }
}
