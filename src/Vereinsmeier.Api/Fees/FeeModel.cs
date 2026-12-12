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
    public DateOnly? NotifiedOn { get; set; }
    public int DunningLevel { get; set; }
    public DateOnly? LastDunningOn { get; set; }
    public bool DunningPaused { get; set; }

    public decimal Outstanding => Amount - PaidAmount;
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
    public bool Ignored { get; set; }
}
