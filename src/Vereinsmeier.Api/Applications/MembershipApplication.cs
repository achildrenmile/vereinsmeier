using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public enum ApplicationStatus
{
    /// <summary>Submitted; the email address (and for minors the guardian) is not confirmed yet.</summary>
    Unconfirmed,
    /// <summary>Confirmed and waiting for the decision.</summary>
    Applied,
    /// <summary>Accepted; becomes effective with the first membership fee.</summary>
    Accepted,
    /// <summary>The member records exist.</summary>
    Completed,
    Rejected,
    /// <summary>Accepted, but not paid in time.</summary>
    Lapsed,
}

/// <summary>
/// A membership application (ADR 0008). It is separate from <see cref="Member"/>: member records are created
/// only when the admission becomes effective, so an application can be deleted completely.
/// Personal values never reach the append-only audit log (<see cref="AuditRedactedAttribute"/>).
/// </summary>
public sealed class MembershipApplication : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public ApplicationStatus Status { get; set; } = ApplicationStatus.Unconfirmed;

    [AuditRedacted] public string FirstName { get; set; } = "";
    [AuditRedacted] public string LastName { get; set; } = "";
    [AuditRedacted] public string Email { get; set; } = "";
    [AuditRedacted] public string Phone { get; set; } = "";
    [AuditRedacted] public string? CallSign { get; set; }
    [AuditRedacted] public DateOnly BirthDate { get; set; }
    [AuditRedacted] public string Street { get; set; } = "";
    [AuditRedacted] public string PostalCode { get; set; } = "";
    [AuditRedacted] public string City { get; set; } = "";
    public string FeeCategory { get; set; } = "";
    /// <summary>Uploaded proof for an exemption, stored in <see cref="IFileStore"/>.</summary>
    public string? ProofStorageKey { get; set; }
    public string? ProofContentType { get; set; }

    /// <summary>Entered by the Präsidium from a paper form; no email confirmation.</summary>
    public bool Paper { get; set; }
    public DateTimeOffset SubmittedAt { get; set; }
    /// <summary>SHA-256 (hex) of the token in the confirmation link; the token itself is never stored.</summary>
    [AuditRedacted] public string? ConfirmTokenHash { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    [AuditRedacted] public string? GuardianName { get; set; }
    [AuditRedacted] public string? GuardianEmail { get; set; }
    [AuditRedacted] public string? GuardianTokenHash { get; set; }
    public DateTimeOffset? GuardianConfirmedAt { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
    /// <summary>When the application was rejected, lapsed or closed by hand; the retention period starts here.</summary>
    public DateTimeOffset? ClosedAt { get; set; }
    /// <summary>Address of the deciding person, for the onboarding mails.</summary>
    [AuditRedacted] public string? DecidedByEmail { get; set; }
    /// <summary>Reference of the framework resolution at the time of the decision (recorded, not enforced).</summary>
    public string? FrameworkResolution { get; set; }
    [AuditRedacted] public string? InternalNote { get; set; }
    public MemberType MemberType { get; set; } = MemberType.Supporting;
    public DateOnly? ExemptionProofUntil { get; set; }

    /// <summary>Payment reference, e.g. "MV-A-2026-0007"; assigned on acceptance.</summary>
    public string? Reference { get; set; }
    public int? FeeYear { get; set; }
    public decimal MembershipFee { get; set; }
    public DateTimeOffset? PaymentMailSentAt { get; set; }
    public DateTimeOffset? PaymentReminderSentAt { get; set; }
    /// <summary>Real date of the payment; the entry date is the day the payment was confirmed.</summary>
    public DateOnly? MembershipFeePaidOn { get; set; }

    /// <summary>Name of the booked course; null: no course.</summary>
    public string? CourseName { get; set; }
    public decimal CourseFee { get; set; }
    /// <summary>Mandatory when the fee differs from the default.</summary>
    [AuditRedacted] public string? CourseFeeReason { get; set; }
    public DateOnly? CourseFeePaidOn { get; set; }

    /// <summary>The applicant's member record after admission.</summary>
    public Guid? MemberId { get; set; }
    public DateTimeOffset? OnboardingReminderSentAt { get; set; }

    public List<ApplicationPerson> Household { get; set; } = [];
    public List<Declaration> Declarations { get; set; } = [];

    public string FullName => $"{FirstName} {LastName}";
    public decimal Total => MembershipFee + CourseFee;
    public bool CoursePaid => CourseName is not null && (CourseFee == 0 || CourseFeePaidOn is not null);
}

/// <summary>Further person of a family application (UC-M-08); becomes an own member record.</summary>
public sealed class ApplicationPerson : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ApplicationId { get; set; }
    [AuditRedacted] public string FirstName { get; set; } = "";
    [AuditRedacted] public string LastName { get; set; } = "";
    [AuditRedacted] public DateOnly BirthDate { get; set; }
    [AuditRedacted] public string? Email { get; set; }
    [AuditRedacted] public string? Phone { get; set; }
    [AuditRedacted] public string? CallSign { get; set; }
    public Guid? MemberId { get; set; }
}

public enum DeclarationKind
{
    Statutes,
    Privacy,
    Photo,
    /// <summary>Consent to advertising by mail (§ 174 (3) TKG 2021), given by the member in the own area.</summary>
    Advertising,
}

/// <summary>A declaration with the exact text shown. Moves to the member record on admission; photo and advertising consent are revocable.</summary>
public sealed class Declaration : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ApplicationId { get; set; }
    public Guid? MemberId { get; set; }
    public DeclarationKind Kind { get; set; }
    public string Text { get; set; } = "";
    public string TextVersion { get; set; } = "";
    /// <summary>Number of the published privacy information shown with a privacy declaration; null: none was published in the app.</summary>
    public int? PrivacyInformationNumber { get; set; }
    public DateTimeOffset GivenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public enum OnboardingKind { TelegramGroup, CourseTelegram, CourseWebsite }

/// <summary>Checklist item after admission (UC-M-10), ticked by hand.</summary>
public sealed class OnboardingItem : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MemberId { get; set; }
    public OnboardingKind Kind { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DoneAt { get; set; }
    public string? DoneBy { get; set; }
}
