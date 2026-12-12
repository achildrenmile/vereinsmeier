using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Cash;

/// <summary>Closing balance (CLBD) read from an imported camt.053 statement, booked to the main bank account.</summary>
public sealed class BankStatementBalance : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AccountId { get; set; }
    public string? Iban { get; set; }
    public DateOnly Date { get; set; }
    public decimal Amount { get; set; }
    public DateTimeOffset ImportedAt { get; set; }
    public string ImportedBy { get; set; } = "";
}

public enum BalanceSource { Manual, Camt053 }

/// <summary>
/// Year-end balance check of one account: the balance according to the bank statement (or the cash count)
/// compared with the book balance. A remaining difference must be acknowledged with a note before closing.
/// </summary>
public sealed class YearEndBalance : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Year { get; set; }
    public Guid AccountId { get; set; }
    public decimal StatementBalance { get; set; }
    public DateOnly StatementDate { get; set; }
    public BalanceSource Source { get; set; }
    public string RecordedBy { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
    /// <summary>The difference that was acknowledged; the acknowledgement is void once the difference changes.</summary>
    public decimal? AcknowledgedDifference { get; set; }
    public string? AcknowledgedNote { get; set; }
    public string? AcknowledgedBy { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }
}

public enum FindingStatus { Open, Resolved }

/// <summary>Prüfbefund of the auditors. The text belongs to the auditors; the Kassier/Präsidium only answer.</summary>
public sealed class AuditFinding : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Year { get; set; }
    public string Text { get; set; } = "";
    public Guid? CashEntryId { get; set; }
    public FindingStatus Status { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string? Response { get; set; }
    public string? RespondedBy { get; set; }
    public DateTimeOffset? RespondedAt { get; set; }
    public string? ResolvedBy { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}

public enum DischargeRecommendation { Recommended, NotRecommended }

/// <summary>Prüfbericht for a fiscal year, written by the auditors for the general assembly.</summary>
public sealed class AuditReport : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Year { get; set; }
    public DateOnly Date { get; set; }
    /// <summary>Names from the auditor terms when the report was written. Redacted in the audit log, which can never be cleaned.</summary>
    [AuditRedacted] public string Auditors { get; set; } = "";
    public string Result { get; set; } = "";
    public DischargeRecommendation Recommendation { get; set; }
    public string? Remarks { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}
