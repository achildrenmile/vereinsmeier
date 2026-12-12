using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Receipts;

public sealed record IncomingFile(string FileName, string ContentType, byte[] Content);

public sealed record IngestResult(Receipt? Receipt, bool Duplicate, string? Rejected);

public sealed record ConfirmInput(DateOnly Date, decimal Amount, string Supplier, string? Category, Guid? BankTransactionId);

public sealed class ReceiptService(VereinsDb db, IFileStore store, TimeProvider clock, ICurrentActor actor, IReceiptOcr? ocr = null)
{
    public const long MaxSize = 20 * 1024 * 1024;

    /// <summary>Stores one file as a pending receipt with a suggestion. Duplicates (same SHA256) are not stored again.</summary>
    public async Task<IngestResult> IngestAsync(IncomingFile file, ReceiptSource source, string? sender, string? note, CancellationToken ct = default)
    {
        if (!ReceiptRules.IsAllowed(file.ContentType, file.FileName))
            return new(null, false, $"Dateityp nicht unterstützt: {file.FileName}");
        if (file.Content.Length == 0 || file.Content.Length > MaxSize)
            return new(null, false, $"Datei leer oder größer als 20 MB: {file.FileName}");

        var hash = Convert.ToHexString(SHA256.HashData(file.Content)).ToLowerInvariant();
        var existing = await db.Receipts.FirstOrDefaultAsync(r => r.Sha256 == hash, ct);
        if (existing is not null) return new(existing, true, null);

        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        var key = $"inbox/{now:yyyy-MM}/{hash}{(ext.Length is > 0 and <= 6 ? ext : ".bin")}";
        await store.SaveAsync(key, new MemoryStream(file.Content), ct);

        // Values the sender gave in subject or note win; OCR only fills the gaps.
        var given = ReceiptRules.FromText(note, today);
        var recognised = new Suggestion(null, null, null);
        if (ocr is not null && (given.Date is null || given.Amount is null || given.Supplier is null))
            recognised = ReceiptRules.FromOcrText(await ocr.ReadTextAsync(file, ct), today);
        var s = new Suggestion(given.Date ?? recognised.Date, given.Amount ?? recognised.Amount, given.Supplier ?? recognised.Supplier);
        var debits = await db.BankTransactions.Where(t => t.Amount < 0).ToListAsync(ct);
        var bank = ReceiptRules.MatchBankLine(debits, s.Date ?? today, s.Amount);

        var receipt = new Receipt
        {
            Sha256 = hash, OriginalFileName = file.FileName, ContentType = file.ContentType, Size = file.Content.Length,
            StorageKey = key, Source = source, Sender = sender?.ToLowerInvariant(), Note = note, ReceivedAt = now,
            SuggestedDate = s.Date ?? bank?.BookingDate, SuggestedAmount = s.Amount,
            SuggestedSupplier = s.Supplier ?? bank?.CounterpartyName, SuggestedBankTransactionId = bank?.Id,
            SuggestedDateByOcr = given.Date is null && recognised.Date is not null,
            SuggestedAmountByOcr = given.Amount is null && recognised.Amount is not null,
            SuggestedSupplierByOcr = given.Supplier is null && recognised.Supplier is not null,
        };
        db.Receipts.Add(receipt);
        await db.SaveChangesAsync(ct);
        return new(receipt, false, null);
    }

    /// <summary>A human confirms the values; the file is moved to its filing name.</summary>
    public async Task<Receipt> ConfirmAsync(Guid id, ConfirmInput input, CancellationToken ct = default)
    {
        var r = await db.Receipts.FindAsync([id], ct) ?? throw new DomainException("Beleg nicht gefunden.");
        if (r.Status != ReceiptStatus.Pending) throw new DomainException("Beleg ist bereits bearbeitet.");
        if (input.Amount <= 0) throw new DomainException("Betrag muss größer als 0 sein.");
        if (string.IsNullOrWhiteSpace(input.Supplier)) throw new DomainException("Lieferant ist Pflicht.");
        if (input.BankTransactionId is { } txId)
        {
            _ = await db.BankTransactions.FindAsync([txId], ct) ?? throw new DomainException("Bankbuchung nicht gefunden.");
            if (await db.Receipts.AnyAsync(x => x.BankTransactionId == txId && x.Id != id, ct))
                throw new DomainException("Diese Bankbuchung hat bereits einen Beleg.");
        }

        var name = ReceiptRules.FiledName(input.Date, input.Supplier, input.Amount, r.OriginalFileName);
        var target = "archive/" + name;
        for (var i = 2; await store.OpenAsync(target, ct) is { } existing; i++)
        {
            await existing.DisposeAsync();
            target = "archive/" + Path.ChangeExtension(name, null) + $"_{i}" + Path.GetExtension(name);
        }
        await store.MoveAsync(r.StorageKey, target, ct);

        r.StorageKey = target;
        r.FiledName = target["archive/".Length..];
        r.Date = input.Date;
        r.Amount = input.Amount;
        r.Supplier = input.Supplier.Trim();
        r.Category = input.Category;
        r.BankTransactionId = input.BankTransactionId;
        r.Status = ReceiptStatus.Confirmed;
        r.ConfirmedBy = actor.Name;

        // Link the receipt to the cash book lines of that bank transaction (a split payment has two) and take over the category.
        var entries = input.BankTransactionId is { } bankId
            ? await db.CashEntries.Where(e => e.BankTransactionId == bankId).ToListAsync(ct)
            : [];
        foreach (var entry in entries)
        {
            if (await db.FiscalYears.AnyAsync(f => f.Year == entry.Date.Year, ct)) continue;
            entry.ReceiptId = r.Id;
            if (entry.Category == Cash.CashCategories.Uncategorized && !string.IsNullOrWhiteSpace(input.Category))
                entry.Category = input.Category.Trim();
        }
        await db.SaveChangesAsync(ct);
        return r;
    }

    public async Task<Receipt> RejectAsync(Guid id, CancellationToken ct = default)
    {
        var r = await db.Receipts.FindAsync([id], ct) ?? throw new DomainException("Beleg nicht gefunden.");
        if (r.Status != ReceiptStatus.Pending) throw new DomainException("Beleg ist bereits bearbeitet.");
        r.Status = ReceiptStatus.Rejected;
        await db.SaveChangesAsync(ct);
        return r;
    }
}
