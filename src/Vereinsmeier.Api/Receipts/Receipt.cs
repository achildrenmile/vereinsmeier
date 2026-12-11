using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Receipts;

public enum ReceiptSource { Mail, Upload }

public enum ReceiptStatus { Pending, Confirmed, Rejected }

/// <summary>A receipt file plus the tool's suggestion and the Kassier's confirmed values.</summary>
public sealed class Receipt : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Sha256 { get; set; } = "";
    public string OriginalFileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
    public string StorageKey { get; set; } = "";
    public ReceiptSource Source { get; set; }
    public string? Sender { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }

    public ReceiptStatus Status { get; set; } = ReceiptStatus.Pending;

    // Suggestion (never booked automatically)
    public DateOnly? SuggestedDate { get; set; }
    public decimal? SuggestedAmount { get; set; }
    public string? SuggestedSupplier { get; set; }
    public Guid? SuggestedBankTransactionId { get; set; }
    /// <summary>The suggested value was recognised by OCR on the file (not given in subject or note).</summary>
    public bool SuggestedDateByOcr { get; set; }
    public bool SuggestedAmountByOcr { get; set; }
    public bool SuggestedSupplierByOcr { get; set; }

    // Confirmed by a human
    public DateOnly? Date { get; set; }
    public decimal? Amount { get; set; }
    public string? Supplier { get; set; }
    public string? Category { get; set; }
    public Guid? BankTransactionId { get; set; }
    public string? FiledName { get; set; }
    public string? ConfirmedBy { get; set; }
}
