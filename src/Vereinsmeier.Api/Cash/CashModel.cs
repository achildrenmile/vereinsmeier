using System.Text.Json.Serialization;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Cash;

public enum AccountKind { Bank, Cash }

public sealed class CashAccount : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public AccountKind Kind { get; set; }
    public decimal OpeningBalance { get; set; }
    public DateOnly OpeningDate { get; set; }
    /// <summary>The bank account that statement imports are booked to.</summary>
    public bool IsMainBank { get; set; }
}

/// <summary>Voided: booked by mistake. The line stays visible with its reason and counts nowhere.</summary>
public enum EntryStatus { Draft, Approved, Voided }

/// <summary>One line of the cash book (Einnahmen-Ausgaben-Rechnung). Positive = income, negative = expense.</summary>
public sealed class CashEntry : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AccountId { get; set; }
    public DateOnly Date { get; set; }
    public decimal Amount { get; set; }
    public string Category { get; set; } = "";
    public string? Counterparty { get; set; }
    public string Text { get; set; } = "";
    public Guid? ReceiptId { get; set; }
    public Guid? BankTransactionId { get; set; }
    public Guid? FeeClaimId { get; set; }
    /// <summary>Membership application the line was paid for (course fee, UC-M-09).</summary>
    public Guid? ApplicationId { get; set; }
    public EntryStatus Status { get; set; }
    public string CreatedBy { get; set; } = "";
    /// <summary>Account (sub) of the person who entered it. Null for older entries and imports.</summary>
    [AuditRedacted, JsonIgnore]
    public string? CreatedByAccount { get; set; }
    /// <summary>The member this account was linked to, if any, and the function from the term of that day.</summary>
    [JsonIgnore]
    public Guid? CreatedByMemberId { get; set; }
    public string? CreatedByFunction { get; set; }
    /// <summary>The last person who approved; all of them are in <see cref="ExpenseApproval"/>.</summary>
    public string? ApprovedBy { get; set; }
    /// <summary>Who made an approved line a transfer, or stopped it being one; that needs the approvals again, and this person counts like the one who entered it.</summary>
    public string? CategoryChangedBy { get; set; }
    [AuditRedacted, JsonIgnore]
    public string? CategoryChangedByAccount { get; set; }
    [JsonIgnore]
    public Guid? CategoryChangedByMemberId { get; set; }
    public string? CategoryChangedByFunction { get; set; }
    /// <summary>Goes up with every such change. Earlier approvals stay, but only those of this round count.</summary>
    public int ApprovalRound { get; set; }
    /// <summary>Bank debit above the limit, booked by the import and to be confirmed afterwards ("nachträglich zu prüfen").</summary>
    public bool ReviewPending { get; set; }
    /// <summary>The category before the line became a fee or was marked as no fee, for undoing that.</summary>
    [JsonIgnore]
    public string? PreviousCategory { get; set; }
    /// <summary>Set by the request to void the line; without <see cref="VoidedAt"/> it still waits for approval and the line counts.</summary>
    [AuditRedacted] public string? VoidReason { get; set; }
    public string? VoidedBy { get; set; }
    [AuditRedacted, JsonIgnore]
    public string? VoidedByAccount { get; set; }
    [JsonIgnore]
    public Guid? VoidedByMemberId { get; set; }
    public string? VoidedByFunction { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }
    /// <summary>Counts the requests; the approvals of one are stored under the negative number, apart from those of the expense.</summary>
    [JsonIgnore]
    public int VoidRound { get; set; }

    public bool VoidPending => VoidReason is not null && Status != EntryStatus.Voided;
    /// <summary>The round whose approvals count now, see <see cref="ExpenseApproval.Round"/>.</summary>
    [JsonIgnore]
    public int CurrentRound => VoidReason is not null && VoidRound > 0 ? -VoidRound : ApprovalRound;
}

public sealed class FiscalYear : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Year { get; set; }
    public DateTimeOffset ClosedAt { get; set; }
    public string ClosedBy { get; set; } = "";
}

public static class CashCategories
{
    public const string Fees = "Mitgliedsbeiträge";
    public const string Courses = "Kursgebühren";
    public const string Uncategorized = "Nicht zugeordnet";
    public const string Transfer = "Umbuchung";
}
