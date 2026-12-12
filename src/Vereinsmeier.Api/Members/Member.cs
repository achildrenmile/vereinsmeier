using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

public enum MemberType { Supporting, Ordinary, Honorary }

public enum MemberStatus { Applied, Active, Left, Rejected }

public enum ExitReason { Voluntary, Arrears, Expelled, Deceased }

public sealed class Member : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int? Number { get; set; }
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string Email { get; set; } = "";
    public string? Phone { get; set; }
    public string? CallSign { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? Street { get; set; }
    public string? PostalCode { get; set; }
    public string? City { get; set; }

    public MemberType Type { get; set; } = MemberType.Supporting;
    public MemberStatus Status { get; set; } = MemberStatus.Applied;
    public string FeeCategory { get; set; } = "single";

    /// <summary>Function in the Präsidium (e.g. "Präsident", "Kassier"); null for everyone else.</summary>
    public string? PraesidiumFunction { get; set; }

    /// <summary>Members of one family share a household; only the household head is charged.</summary>
    public Guid? HouseholdHeadId { get; set; }

    /// <summary>Proof for a fee exemption (pupil, student) is valid until this date.</summary>
    public DateOnly? ExemptionProofUntil { get; set; }

    public DateOnly AppliedOn { get; set; }
    public DateTimeOffset? PrivacyConsentAt { get; set; }
    public DateOnly? EntryDate { get; set; }
    public Guid? AdmissionResolutionId { get; set; }
    public DateOnly? ExitDate { get; set; }
    public ExitReason? ExitReason { get; set; }
    public Guid? ExitResolutionId { get; set; }
    /// <summary>Set when personal data was removed after the retention period (UC-M-07).</summary>
    public DateTimeOffset? AnonymisedAt { get; set; }

    public string FullName => $"{FirstName} {LastName}";
}
