using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Api.Cash;

/// <summary>Exactly one of the two is given.</summary>
public sealed record ReceiptTargetInput(Guid? CashEntryId, Guid? BankTransactionId);

/// <param name="CashEntryId">A cash book line; for a bank line that was split, one of its parts.</param>
/// <param name="BankLine">The bank line behind the booking, to recognise the suggestion for a receipt.</param>
/// <param name="BankTransactionId">Only for a bank line without a cash book line, e.g. because there is no main bank account.</param>
public sealed record ReceiptTargetDto(Guid? CashEntryId, Guid? BankTransactionId, DateOnly Date, decimal Amount, string? Category, string? Counterparty, string Text, Guid? BankLine);

public sealed record FreeReceiptDto(Guid Id, ReceiptStatus Status, DateOnly Date, decimal? Amount, string Name);

/// <param name="Text">What the receipt belongs to; null: nothing yet.</param>
/// <param name="CanUnlink">Not for a fee payment and not in a closed year.</param>
public sealed record ReceiptLinkDto(string? Text, bool CanUnlink);

/// <summary>
/// One receipt belongs to one booking: a cash book line, a bank line with all its parts, or a recorded fee payment
/// (UC-K-01, UC-R-03). Every link is set by a person.
/// </summary>
public static class ReceiptLinks
{
    private const long LockKey = 0x766D_0006;

    /// <summary>Two people must not use the same receipt or the same booking at once. Needs a transaction; the lock lasts until its end. Taken after the booking lock and before any row.</summary>
    internal static Task LockAsync(VereinsDb db, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockKey})", ct);

    /// <summary>Receipts that do not belong to anything yet.</summary>
    public static IQueryable<Receipt> Free(VereinsDb db) => db.Receipts.Where(r => r.BankTransactionId == null
        && !db.CashEntries.Any(e => e.ReceiptId == r.Id) && !db.FeePayments.Any(p => p.ReceiptId == r.Id));

    /// <summary>Call it inside a transaction before a receipt is written to a booking.</summary>
    public static async Task RequireFreeAsync(VereinsDb db, Guid receiptId, CancellationToken ct)
    {
        await LockAsync(db, ct);
        if (!await Free(db).AnyAsync(r => r.Id == receiptId, ct)) throw new DomainException("Dieser Beleg gehört bereits zu einer anderen Buchung.");
    }

    public static async Task RequireConfirmedAsync(VereinsDb db, Guid receiptId, CancellationToken ct)
    {
        var r = await db.Receipts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == receiptId, ct) ?? throw new DomainException("Beleg nicht gefunden.");
        if (r.Status != ReceiptStatus.Confirmed) throw new DomainException("Nur ein geprüfter und abgelegter Beleg kann mit einer Buchung verknüpft werden.");
    }

    /// <summary>
    /// Writes a free receipt to the booking and takes over its category where the booking has none. The caller saves
    /// and owns the transaction. Parts of a bank line in a closed year stay as they are.
    /// </summary>
    public static async Task AttachAsync(VereinsDb db, Receipt receipt, ReceiptTargetInput target, string? category, CancellationToken ct)
    {
        if (target.CashEntryId is null == target.BankTransactionId is null) throw new DomainException("Bitte genau eine Buchung auswählen.");
        await RequireFreeAsync(db, receipt.Id, ct);
        var bankId = target.BankTransactionId;
        List<CashEntry> entries = [];
        if (target.CashEntryId is { } entryId)
        {
            var entry = await db.CashEntries.FindAsync([entryId], ct) ?? throw new DomainException("Buchung nicht gefunden.");
            await db.Entry(entry).ReloadAsync(ct);
            if (await ClosedAsync(db, entry.Date.Year, ct)) throw new DomainException($"Das Jahr {entry.Date.Year} ist abgeschlossen und kann nicht mehr geändert werden.");
            EntryVoids.RequireNotVoided(entry);
            entries = [entry];
            bankId = entry.BankTransactionId;
        }
        if (bankId is { } txId)
        {
            _ = await db.BankTransactions.LockAsync(txId, ct) ?? throw new DomainException("Bankbuchung nicht gefunden.");
            if (await db.Receipts.AnyAsync(r => r.BankTransactionId == txId && r.Id != receipt.Id, ct)) throw new DomainException("Diese Bankbuchung hat bereits einen Beleg.");
            // A payment for membership and course is split into two lines that share the receipt.
            entries = await db.CashEntries.Where(e => e.BankTransactionId == txId).ToListAsync(ct);
        }
        if (entries.Any(e => e.ReceiptId is not null)) throw new DomainException("Diese Buchung hat bereits einen Beleg.");
        receipt.BankTransactionId = bankId;
        foreach (var e in entries)
        {
            if (await ClosedAsync(db, e.Date.Year, ct)) continue;
            e.ReceiptId = receipt.Id;
            // A transfer takes the line out of the statement; that is decided in the cash book (four-eyes principle).
            if (e.Category == CashCategories.Uncategorized && category?.Trim() is { Length: > 0 } given and not CashCategories.Transfer) e.Category = given;
        }
    }

    public static Task<bool> ClosedAsync(VereinsDb db, int year, CancellationToken ct) => db.FiscalYears.AnyAsync(f => f.Year == year, ct);
}

public sealed class ReceiptLinkService(VereinsDb db, CashService cash)
{
    public Task LinkAsync(Guid receiptId, ReceiptTargetInput target, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        await ReceiptLinks.RequireConfirmedAsync(db, receiptId, ct);
        var receipt = (await db.Receipts.FindAsync([receiptId], ct))!;
        await ReceiptLinks.AttachAsync(db, receipt, target, receipt.Category, ct);
        return await db.SaveChangesAsync(ct);
    }, ct);

    /// <summary>Corrects a wrong link. Receipt and booking stay; the category is not changed back.</summary>
    public Task UnlinkAsync(Guid receiptId, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        await ReceiptLinks.LockAsync(db, ct);
        var receipt = await db.Receipts.FindAsync([receiptId], ct) ?? throw new DomainException("Beleg nicht gefunden.");
        await db.Entry(receipt).ReloadAsync(ct);
        if (await db.FeePayments.AnyAsync(p => p.ReceiptId == receiptId, ct)) throw new DomainException("Der Beleg gehört zu einer erfassten Beitragszahlung und bleibt dort.");
        var entries = await db.CashEntries.Where(e => e.ReceiptId == receiptId).ToListAsync(ct);
        if (entries.Count == 0 && receipt.BankTransactionId is null) throw new DomainException("Der Beleg ist mit keiner Buchung verknüpft.");
        foreach (var e in entries)
        {
            if (await ReceiptLinks.ClosedAsync(db, e.Date.Year, ct)) throw new DomainException($"Das Jahr {e.Date.Year} ist abgeschlossen und kann nicht mehr geändert werden.");
            e.ReceiptId = null;
        }
        receipt.BankTransactionId = null;
        return await db.SaveChangesAsync(ct);
    }, ct);

    /// <summary>A new booking, with a confirmed receipt if one is given.</summary>
    public Task<CashEntry> AddEntryAsync(EntryInput input, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        if (input.ReceiptId is { } receiptId)
        {
            await ReceiptLinks.RequireConfirmedAsync(db, receiptId, ct);
            await ReceiptLinks.RequireFreeAsync(db, receiptId, ct);
        }
        return await cash.AddAsync(input, ct);
    }, ct);

    /// <summary>Receipt and category in one step: if one is refused, the other stays as it was.</summary>
    public Task<CashEntry> CategorizeAsync(Guid entryId, string category, Guid? receiptId, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        if (receiptId is { } id) await LinkAsync(id, new(entryId, null), ct);
        return await cash.CategorizeAsync(entryId, category, null, ct);
    }, ct);

    /// <summary>Bookings without a receipt in open years, the newest first.</summary>
    public async Task<List<ReceiptTargetDto>> TargetsAsync(CancellationToken ct = default)
    {
        var closed = await db.FiscalYears.Select(f => f.Year).ToListAsync(ct);
        var entries = await db.CashEntries.AsNoTracking().Where(e => e.ReceiptId == null && e.Status != EntryStatus.Voided && !closed.Contains(e.Date.Year)).ToListAsync(ct);
        var lines = await db.BankTransactions.AsNoTracking()
            .Where(t => !closed.Contains(t.BookingDate.Year) && !db.CashEntries.Any(e => e.BankTransactionId == t.Id) && !db.Receipts.Any(r => r.BankTransactionId == t.Id)).ToListAsync(ct);
        return entries.GroupBy(e => e.BankTransactionId ?? e.Id)
            .Select(g => new ReceiptTargetDto(g.First().Id, null, g.First().Date, g.Sum(e => e.Amount), string.Join(" + ", g.Select(e => e.Category).Distinct()), g.First().Counterparty, g.First().Text, g.First().BankTransactionId))
            .Concat(lines.Select(t => new ReceiptTargetDto(null, t.Id, t.BookingDate, t.Amount, null, t.CounterpartyName, t.RemittanceInfo ?? "", t.Id)))
            .OrderByDescending(t => t.Date).ToList();
    }

    /// <param name="pending">Include receipts that still wait for confirmation (allowed for fee payments only).</param>
    public async Task<List<FreeReceiptDto>> FreeAsync(bool pending, CancellationToken ct = default) =>
        (await ReceiptLinks.Free(db).AsNoTracking().Where(r => r.Status == ReceiptStatus.Confirmed || (pending && r.Status == ReceiptStatus.Pending)).ToListAsync(ct))
        .Select(r => new FreeReceiptDto(r.Id, r.Status, r.Date ?? r.SuggestedDate ?? ClubTime.Date(r.ReceivedAt), r.Amount ?? r.SuggestedAmount, r.Supplier ?? r.SuggestedSupplier ?? r.OriginalFileName))
        .OrderByDescending(r => r.Date).ToList();

    public async Task<ReceiptLinkDto?> GetAsync(Guid receiptId, CancellationToken ct = default)
    {
        var receipt = await db.Receipts.AsNoTracking().FirstOrDefaultAsync(r => r.Id == receiptId, ct);
        if (receipt is null) return null;
        var payment = await (
            from p in db.FeePayments.AsNoTracking()
            join c in db.FeeClaims.AsNoTracking() on p.ClaimId equals c.Id
            where p.ReceiptId == receiptId
            select new { p.PaymentDate, c.Reference }).FirstOrDefaultAsync(ct);
        if (payment is not null) return new($"Beitragszahlung {payment.Reference} vom {ClubTime.Text(payment.PaymentDate)}", false);
        var entries = await db.CashEntries.AsNoTracking().Where(e => e.ReceiptId == receiptId).OrderBy(e => e.Date).ToListAsync(ct);
        if (entries.Count > 0)
        {
            var years = entries.Select(e => e.Date.Year).Distinct().ToList();
            return new($"Buchung vom {ClubTime.Text(entries[0].Date)}: {string.Join(" + ", entries.Select(e => e.Category).Distinct())}", !await db.FiscalYears.AnyAsync(f => years.Contains(f.Year), ct));
        }
        if (receipt.BankTransactionId is { } txId && await db.BankTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.Id == txId, ct) is { } line)
            return new($"Bankbuchung vom {ClubTime.Text(line.BookingDate)}", true);
        return new(null, false);
    }
}

public static class ReceiptLinkEndpoints
{
    public static RouteGroupBuilder MapReceiptLinks(this RouteGroupBuilder api)
    {
        var receipts = api.MapGroup("/receipts").RequireAuthorization(Policies.Finance);
        receipts.MapGet("/targets", (ReceiptLinkService s, CancellationToken ct) => s.TargetsAsync(ct));
        receipts.MapGet("/free", (bool? pending, ReceiptLinkService s, CancellationToken ct) => s.FreeAsync(pending ?? false, ct));
        receipts.MapGet("/{id:guid}/link", async (Guid id, ReceiptLinkService s, CancellationToken ct) => await s.GetAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());
        receipts.MapPost("/{id:guid}/link", async (Guid id, ReceiptTargetInput input, ReceiptLinkService s, CancellationToken ct) =>
        {
            await s.LinkAsync(id, input, ct);
            return Results.NoContent();
        });
        receipts.MapPost("/{id:guid}/unlink", async (Guid id, ReceiptLinkService s, CancellationToken ct) =>
        {
            await s.UnlinkAsync(id, ct);
            return Results.NoContent();
        });
        return api;
    }
}
