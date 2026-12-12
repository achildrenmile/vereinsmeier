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

public enum EntryStatus { Draft, Approved }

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
    public string? ApprovedBy { get; set; }
    /// <summary>Who made an approved line a transfer, or stopped it being one; somebody else has to approve that.</summary>
    public string? CategoryChangedBy { get; set; }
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
