using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

public enum ClaimStatus { Open, Paid, Cancelled }

public sealed class FeeClaim : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MemberId { get; set; }
    public int Year { get; set; }
    public string Category { get; set; } = "";
    public decimal Amount { get; set; }
    public decimal PaidAmount { get; set; }
    public DateOnly DueDate { get; set; }
    public string Reference { get; set; } = "";
    public ClaimStatus Status { get; set; } = ClaimStatus.Open;
    /// <summary>Day of the mail, or of the printed letter if <see cref="NotifiedByLetter"/> is set.</summary>
    public DateOnly? NotifiedOn { get; set; }
    public bool NotifiedByLetter { get; set; }
    public int DunningLevel { get; set; }
    public DateOnly? LastDunningOn { get; set; }
    /// <summary>When the Präsidium was told that the claim is still open after the last reminder. Once per claim.</summary>
    public DateTimeOffset? ArrearsReportedAt { get; set; }
    /// <summary>When the Präsidium was told that the member could not be reached. Once per claim.</summary>
    public DateTimeOffset? UnreachedReportedAt { get; set; }

    /// <summary>What the member still owes; nothing after a write-off.</summary>
    public decimal Outstanding => Status == ClaimStatus.Cancelled ? 0 : Amount - PaidAmount;
}

/// <summary>A reminder that went out, by mail or as a letter that a person delivered.</summary>
public sealed class FeeReminder : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClaimId { get; set; }
    public int Level { get; set; }
    public string Label { get; set; } = "";
    /// <summary>Real day of the mail or of the delivery.</summary>
    public DateOnly SentOn { get; set; }
    public bool ByLetter { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public string RecordedBy { get; set; } = "";
}

public sealed class BankTransaction : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Bank's unique id (CAMT AcctSvcrRef / EndToEndId, or a hash for CSV) to prevent double import.</summary>
    public string ExternalId { get; set; } = "";
    public DateOnly BookingDate { get; set; }
    public decimal Amount { get; set; }
    public string? CounterpartyName { get; set; }
    public string? CounterpartyIban { get; set; }
    public string? RemittanceInfo { get; set; }
    public Guid? MatchedClaimId { get; set; }
    /// <summary>Payment for a membership application (first membership fee and/or course fee).</summary>
    public Guid? MatchedApplicationId { get; set; }
    /// <summary>A person decided that this credit is no membership fee; it is not in the queue any more (<see cref="PaymentCorrection"/>).</summary>
    public bool Ignored { get; set; }
    /// <summary>The id this line would have had before the id of a CAMT line without bank reference got date and amount. Only set while importing.</summary>
    [NotMapped, JsonIgnore]
    public string? FormerExternalId { get; set; }
}
