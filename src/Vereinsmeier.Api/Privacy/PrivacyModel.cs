using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

/// <summary>An approved or published version: it can be added, but never changed or deleted.</summary>
public interface IImmutableRecord;

/// <summary>Can be corrected (audited), but never deleted.</summary>
public interface IPermanentRecord;

/// <summary>Contact person and other data protection settings (one row).</summary>
public sealed class PrivacySettings : IAudited
{
    public static readonly Guid SingletonId = new("00000000-0000-0000-0000-000000000002");
    /// <summary>Starting value of the setting; the Präsidium decides and can change it in the app.</summary>
    public const int DefaultRequestRetentionMonths = 36;
    public const int DefaultReviewReminderMonths = 1;

    public Guid Id { get; set; } = SingletonId;
    /// <summary>Postal address, email and register number of the association (Art. 30(1)(a) GDPR).</summary>
    public string ControllerDetails { get; set; } = "";
    [AuditRedacted] public string? ContactName { get; set; }
    [AuditRedacted] public string? ContactEmail { get; set; }
    [AuditRedacted] public string? ContactPhone { get; set; }
    /// <summary>Answered requests are deleted after this time.</summary>
    public int RequestRetentionMonths { get; set; } = DefaultRequestRetentionMonths;
    /// <summary>Months between two reminders to do the yearly review while it is overdue (UC-P-06). The first reminder is sent at once.</summary>
    public int ReviewReminderMonths { get; set; } = DefaultReviewReminderMonths;
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>An entry of the record of processing activities being edited (Art. 30(1) GDPR). Approved versions are <see cref="RecordVersion"/>.</summary>
public sealed class ProcessingActivity : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Key of the template for processing done by this app; null for processing outside the app.</summary>
    public string? TemplateKey { get; set; }
    public int Position { get; set; }
    public string Title { get; set; } = "";
    public string Purpose { get; set; } = "";
    public string LegalBasis { get; set; } = "";
    public string PersonCategories { get; set; } = "";
    public string DataCategories { get; set; } = "";
    public string Recipients { get; set; } = "";
    /// <summary>Transfers to third countries and their safeguards, or that there are none.</summary>
    public string ThirdCountries { get; set; } = "";
    /// <summary>Erasure periods of processing outside the app, or remarks; those of the app come from <see cref="RetentionPeriods"/>.</summary>
    public string ErasureNote { get; set; } = "";
    public string SecurityMeasures { get; set; } = "";
    /// <summary>The periods from the settings when a person last checked the entry; a difference marks it "prüfen".</summary>
    public string ReviewedPeriods { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>An approved version of the whole record. Never changed afterwards.</summary>
public sealed class RecordVersion : IAudited, IImmutableRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Number { get; set; }
    /// <summary>The real date of the approval, set by the server.</summary>
    public DateOnly ApprovedOn { get; set; }
    public DateTimeOffset ApprovedAt { get; set; }
    public string ApprovedBy { get; set; } = "";
    public Guid? ResolutionId { get; set; }
    public string? ResolutionLabel { get; set; }
    /// <summary>JSON of <see cref="RecordSnapshot"/>. Contains the contact person, so the audit log only holds <see cref="ContentSha256"/>.</summary>
    [AuditRedacted] public string Content { get; set; } = "{}";
    public string ContentSha256 { get; set; } = "";
}

public enum ProcessorKind
{
    /// <summary>Processes data on behalf of the club; needs an agreement (Art. 28 GDPR).</summary>
    Processor,
    /// <summary>Receives data as a controller of its own, e.g. a bank.</summary>
    Recipient,
}

/// <summary>An external service or recipient (UC-P-02).</summary>
public sealed class Processor : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public ProcessorKind Kind { get; set; }
    /// <summary>Optional service of this app, see <see cref="ExternalServices"/>; null for everything else.</summary>
    public string? ServiceKey { get; set; }
    public string Purpose { get; set; } = "";
    public string DataCategories { get; set; } = "";
    public string Place { get; set; } = "";
    /// <summary>Null: not answered yet.</summary>
    public bool? ThirdCountry { get; set; }
    public string Safeguards { get; set; } = "";
    public DateOnly? AgreementDate { get; set; }
    public string? AgreementUrl { get; set; }
    public string? AgreementFileKey { get; set; }
    public string? AgreementContentType { get; set; }
    /// <summary>Entries of the record that use this service.</summary>
    public List<Guid> ActivityIds { get; set; } = [];
    public DateOnly? EndedOn { get; set; }
    public DateTimeOffset? ReleasedAt { get; set; }
    public string? ReleasedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

public enum RequestKind { Access, Rectification, Erasure, Restriction, Portability, Objection, ConsentWithdrawal }

public enum RequestOutcome { Fulfilled, PartlyFulfilled, Refused }

/// <summary>
/// A data subject request (UC-P-03). Holds only what is needed to answer it and to prove the answer, and is deleted
/// after <see cref="PrivacySettings.RequestRetentionMonths"/>. No personal value reaches the audit log.
/// </summary>
public sealed class DataSubjectRequest : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public RequestKind Kind { get; set; }
    public DateOnly ReceivedOn { get; set; }
    /// <summary>Null for persons who are no members; removed when the member is anonymised.</summary>
    [AuditRedacted] public Guid? MemberId { get; set; }
    [AuditRedacted] public string Name { get; set; } = "";
    [AuditRedacted] public string? Email { get; set; }
    [AuditRedacted] public string? Note { get; set; }
    public DateOnly? IdentityCheckedOn { get; set; }
    public string? IdentityCheckedBy { get; set; }
    [AuditRedacted] public string? IdentityMethod { get; set; }
    /// <summary>0 to 2 further months (Art. 12(3) GDPR).</summary>
    public int ExtensionMonths { get; set; }
    /// <summary>The day the extension was recorded, possibly after the first deadline.</summary>
    public DateOnly? ExtendedOn { get; set; }
    [AuditRedacted] public string? ExtensionReason { get; set; }
    /// <summary>When the person was told about the extension and its reason.</summary>
    public DateOnly? ExtensionNoticeOn { get; set; }
    /// <summary>The deadline the reminder was sent for; an extended deadline is reminded again.</summary>
    public DateOnly? RemindedFor { get; set; }
    public DateTimeOffset? ErasedAt { get; set; }
    public string? ErasedBy { get; set; }
    public DateOnly? AnsweredOn { get; set; }
    public string? AnsweredBy { get; set; }
    public RequestOutcome? Outcome { get; set; }
    [AuditRedacted] public string? Answer { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

public enum BreachRisk { NotAssessed, Unlikely, Likely, High }

/// <summary>
/// An entry of the breach register (UC-P-04, Art. 33(5) GDPR). It must not name persons: it stays for good, and
/// corrections are audited with old and new value.
/// </summary>
public sealed class DataBreach : IAudited, IPermanentRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Number { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>When the club became aware of it; the 72 hours start here.</summary>
    public DateTimeOffset KnownAt { get; set; }
    /// <summary>When it happened, as far as known.</summary>
    public string OccurredText { get; set; } = "";
    public string DataCategories { get; set; } = "";
    public string PersonCategories { get; set; } = "";
    public int? PersonCount { get; set; }
    public int? RecordCount { get; set; }
    public string Consequences { get; set; } = "";
    public string Measures { get; set; } = "";

    public BreachRisk Risk { get; set; }
    public string RiskReason { get; set; } = "";
    public string? AssessedBy { get; set; }
    public DateTimeOffset? AssessedAt { get; set; }

    /// <summary>When a person reported it to the authority; the app never does.</summary>
    public DateTimeOffset? ReportedAt { get; set; }
    public string? ReportReference { get; set; }
    public string? LateReason { get; set; }
    public string? NoReportReason { get; set; }
    public DateOnly? PersonsInformedOn { get; set; }
    public string? PersonsNotInformedReason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset? ClosedAt { get; set; }
    public string? ClosedBy { get; set; }
}

/// <summary>A published version of the privacy information (Art. 13 GDPR). Never changed afterwards.</summary>
public sealed class PrivacyInformation : IAudited, IImmutableRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Number { get; set; }
    public string Text { get; set; } = "";
    public DateOnly PublishedOn { get; set; }
    public DateTimeOffset PublishedAt { get; set; }
    public string PublishedBy { get; set; } = "";
    public Guid? ResolutionId { get; set; }
    public string? ResolutionLabel { get; set; }
}

/// <summary>The declaration texts of the application form under one version label. Never changed afterwards.</summary>
public sealed class ConsentTextVersion : IAudited, IImmutableRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Version { get; set; } = "";
    public string StatutesText { get; set; } = "";
    public string PrivacyText { get; set; } = "";
    public string PhotoText { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
    public string RecordedBy { get; set; } = "";
}

public static class PrivacyMapping
{
    public static void AddPrivacy(this ModelBuilder b)
    {
        b.Entity<PrivacySettings>();
        b.Entity<ProcessingActivity>(e => e.HasIndex(a => a.TemplateKey).IsUnique());
        b.Entity<RecordVersion>(e =>
        {
            e.HasIndex(v => v.Number).IsUnique();
            // text, not jsonb: the hash covers the exact characters.
            e.Property(v => v.Content).HasColumnType("text");
        });
        b.Entity<Processor>(e =>
        {
            e.HasIndex(p => p.ServiceKey).IsUnique();
            e.Property(p => p.Kind).HasConversion<string>();
            e.Property<uint>("RowVersion").IsRowVersion();
        });
        b.Entity<DataSubjectRequest>(e =>
        {
            e.HasIndex(r => r.MemberId);
            e.HasIndex(r => r.AnsweredOn);
            e.Property(r => r.Kind).HasConversion<string>();
            e.Property(r => r.Outcome).HasConversion<string>();
            // Two people cannot answer or erase at the same time.
            e.Property<uint>("RowVersion").IsRowVersion();
        });
        b.Entity<DataBreach>(e =>
        {
            e.HasIndex(x => x.Number).IsUnique();
            e.Property(x => x.Risk).HasConversion<string>();
            e.Property<uint>("RowVersion").IsRowVersion();
        });
        b.Entity<PrivacyInformation>(e => e.HasIndex(i => i.Number).IsUnique());
        b.Entity<ConsentTextVersion>(e => e.HasIndex(v => v.Version).IsUnique());
    }

    /// <summary>Called before every save.</summary>
    public static void GuardRecords(DbContext db)
    {
        foreach (var e in db.ChangeTracker.Entries())
        {
            if (e.Entity is IImmutableRecord && e.State is (EntityState.Modified or EntityState.Deleted))
                throw new InvalidOperationException($"{e.Entity.GetType().Name} is immutable.");
            if (e.Entity is IFinishable && e.State is (EntityState.Modified or EntityState.Deleted) && e.OriginalValues.GetValue<DateTimeOffset?>(nameof(IFinishable.CompletedAt)) is not null)
                throw new InvalidOperationException($"{e.Entity.GetType().Name} is completed and fixed.");
            if (e.Entity is IPermanentRecord && e.State == EntityState.Deleted)
                throw new InvalidOperationException($"{e.Entity.GetType().Name} must not be deleted.");
        }
    }
}
