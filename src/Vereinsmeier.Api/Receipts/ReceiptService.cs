using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Receipts;

public sealed record IncomingFile(string FileName, string ContentType, byte[] Content);

public sealed record IngestResult(Receipt? Receipt, bool Duplicate, string? Rejected);

public sealed record ConfirmInput(DateOnly Date, decimal Amount, string Supplier, string? Category, Guid? BankTransactionId);

public sealed class ReceiptService(VereinsDb db, IFileStore store, TimeProvider clock, ICurrentActor actor, IReceiptOcr? ocr = null,
    ILogger<ReceiptService>? log = null)
{
    public const long MaxSize = 20 * 1024 * 1024;
    private const int MaxNote = 500;

    /// <summary>Stores one file as a pending receipt with a suggestion. Duplicates (same SHA256) are not stored again.</summary>
    public async Task<IngestResult> IngestAsync(IncomingFile file, ReceiptSource source, string? sender, string? note, CancellationToken ct = default)
    {
        var type = ReceiptFiles.Type(file.Content);
        var name = ReceiptFiles.Name(file.FileName, type);
        if (file.Content.Length == 0 || file.Content.Length > MaxSize)
            return new(null, false, $"Datei leer oder größer als 20 MB: {ReceiptFiles.Line(file.FileName, 120)}");
        if (type is null)
            return new(null, false, $"Dateityp nicht unterstützt (möglich sind JPEG, PNG, HEIC und PDF): {ReceiptFiles.Line(file.FileName, 120)}");
        file = new(name, type, file.Content);
        note = ReceiptFiles.Line(note, MaxNote);

        var hash = Convert.ToHexString(SHA256.HashData(file.Content)).ToLowerInvariant();
        if (await FindAsync(hash, ct) is { } existing) return new(existing, true, null);

        var now = clock.GetUtcNow();
        var today = ClubTime.Today(clock);

        // Values the sender gave in subject or note win; OCR only fills the gaps.
        var given = ReceiptRules.FromText(note, today);
        var recognised = new Suggestion(null, null, null);
        if (ocr is not null && (given.Date is null || given.Amount is null || given.Supplier is null))
            recognised = ReceiptRules.FromOcrText(await ocr.ReadTextAsync(file, ct), today);
        var s = new Suggestion(given.Date ?? recognised.Date, given.Amount ?? recognised.Amount, given.Supplier ?? recognised.Supplier);
        var debits = await db.BankTransactions.Where(t => t.Amount < 0).ToListAsync(ct);
        var bank = ReceiptRules.MatchBankLine(debits, s.Date ?? today, s.Amount);

        // The name is never used twice, so a file left over from a failed attempt cannot block the next one.
        var key = $"inbox/{now:yyyy-MM}/{hash}-{Guid.NewGuid():N}{ReceiptFiles.Extension(type)}";
        var receipt = new Receipt
        {
            Sha256 = hash, OriginalFileName = name, ContentType = type, Size = file.Content.Length,
            StorageKey = key, Source = source, Sender = ReceiptFiles.Line(sender, 254)?.ToLowerInvariant(), Note = note, ReceivedAt = now,
            SuggestedDate = s.Date ?? bank?.BookingDate, SuggestedAmount = s.Amount,
            SuggestedSupplier = s.Supplier ?? bank?.CounterpartyName, SuggestedBankTransactionId = bank?.Id,
            SuggestedDateByOcr = given.Date is null && recognised.Date is not null,
            SuggestedAmountByOcr = given.Amount is null && recognised.Amount is not null,
            SuggestedSupplierByOcr = given.Supplier is null && recognised.Supplier is not null,
        };
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await store.SaveAsync(key, new MemoryStream(file.Content), ct);
        try
        {
            db.Receipts.Add(receipt);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            // Nothing is committed yet, so no receipt refers to the file.
            await DeleteFileAsync(key);
            db.Entry(receipt).State = EntityState.Detached;
            if (ex is not DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } }) throw;
            await tx.RollbackAsync(ct);
            return await FindAsync(hash, ct) is { } parallel ? new(parallel, true, null) : throw new DomainException("Der Beleg wurde gerade gelöscht. Bitte noch einmal hochladen.");
        }
        // Not cancellable: afterwards nobody knows whether the receipt exists, so the file stays in any case.
        await tx.CommitAsync(CancellationToken.None);
        return new(receipt, false, null);
    }

    private Task<Receipt?> FindAsync(string hash, CancellationToken ct) => db.Receipts.FirstOrDefaultAsync(r => r.Sha256 == hash, ct);

    /// <summary>A human confirms the values; the file is moved to its filing name.</summary>
    public async Task<Receipt> ConfirmAsync(Guid id, ConfirmInput input, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await BookingLock.SharedAsync(db, ct);
        var r = await LockPendingAsync(id, ct);
        if (input.Amount <= 0) throw new DomainException("Betrag muss größer als 0 sein.");
        InputRules.RequireAmount(input.Amount);
        InputRules.RequireDate(input.Date, "Belegdatum");
        var supplier = input.Supplier?.Trim();
        if (string.IsNullOrEmpty(supplier)) throw new DomainException("Lieferant ist Pflicht.");
        if (supplier.Length > 200) throw new DomainException("Lieferant ist zu lang (max. 200 Zeichen).");
        var category = string.IsNullOrWhiteSpace(input.Category) ? null : input.Category.Trim();
        if (category?.Length > 100) throw new DomainException("Kategorie ist zu lang (max. 100 Zeichen).");
        if (input.BankTransactionId is { } txId)
        {
            // The row lock makes a second receipt for the same line wait until this one is stored.
            _ = await db.BankTransactions.LockAsync(txId, ct) ?? throw new DomainException("Bankbuchung nicht gefunden.");
            if (await db.Receipts.AnyAsync(x => x.BankTransactionId == txId && x.Id != id, ct))
                throw new DomainException("Diese Bankbuchung hat bereits einen Beleg.");
        }

        // The file is copied, and the original removed only after the commit: whatever fails, the receipt finds its file.
        var (source, target) = (r.StorageKey, await CopyToArchiveAsync(r, input.Date, supplier, input.Amount, ct));
        try
        {
            r.StorageKey = target;
            r.FiledName = target["archive/".Length..];
            r.Date = input.Date;
            r.Amount = input.Amount;
            r.Supplier = supplier;
            r.Category = category;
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
                // A transfer takes the line out of the statement; that is decided in the cash book (four-eyes principle).
                if (entry.Category == CashCategories.Uncategorized && category is not null and not CashCategories.Transfer)
                    entry.Category = category;
            }
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            await DeleteFileAsync(target);
            throw;
        }
        await tx.CommitAsync(CancellationToken.None);
        await DeleteFileAsync(source);
        return r;
    }

    private async Task<string> CopyToArchiveAsync(Receipt r, DateOnly date, string supplier, decimal amount, CancellationToken ct)
    {
        await using var source = await store.OpenAsync(r.StorageKey, ct) ?? throw new DomainException("Die Datei zu diesem Beleg fehlt im Speicher.");
        var name = ReceiptRules.FiledName(date, supplier, amount, r.OriginalFileName);
        for (var i = 1; ; i++)
        {
            var target = "archive/" + (i == 1 ? name : Path.ChangeExtension(name, null) + $"_{i}" + Path.GetExtension(name));
            if (await ExistsAsync(target, ct)) continue;
            try
            {
                source.Position = 0;
                await store.SaveAsync(target, source, ct);
                return target;
            }
            catch (IOException)
            {
                // Somebody else took the name in between: try the next one. Anything else (full disk) is a real failure.
                if (!await ExistsAsync(target, ct)) throw;
            }
        }
    }

    private async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        if (await store.OpenAsync(key, ct) is not { } file) return false;
        await file.DisposeAsync();
        return true;
    }

    private async Task DeleteFileAsync(string key)
    {
        try
        {
            await store.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log?.LogError("Receipt file {Key} could not be deleted; please remove it by hand: {Error}", key, ex.GetType().Name);
        }
    }

    public async Task<Receipt> RejectAsync(Guid id, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var r = await LockPendingAsync(id, ct);
        r.Status = ReceiptStatus.Rejected;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return r;
    }

    private async Task<Receipt> LockPendingAsync(Guid id, CancellationToken ct)
    {
        var r = (await db.Receipts.FromSql($"SELECT * FROM receipts WHERE id = {id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault()
            ?? throw new DomainException("Beleg nicht gefunden.");
        await db.Entry(r).ReloadAsync(ct);
        return r.Status == ReceiptStatus.Pending ? r : throw new DomainException("Beleg ist bereits bearbeitet.");
    }
}
