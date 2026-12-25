using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Fees;

public enum CorrectionKind { Unassigned, NoFee, NoFeeUndone }

/// <summary>What a person decided about a bank credit after or instead of the assignment (UC-F-02). Only added, never changed.</summary>
public sealed class PaymentCorrection : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public CorrectionKind Kind { get; set; }
    public Guid BankTransactionId { get; set; }
    /// <summary>The claim the credit was taken off.</summary>
    public Guid? ClaimId { get; set; }
    public decimal Amount { get; set; }
    /// <summary>For "no fee": what the credit is instead.</summary>
    public string? Category { get; set; }
    [AuditRedacted] public string Reason { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public string By { get; set; } = "";
}

public sealed record NoFeeInput(string? Category, string? Reason);

public sealed record NoFeeLine(Guid Id, DateOnly BookingDate, decimal Amount, string? CounterpartyName, string? RemittanceInfo, string? Category, string? Reason, string? By, DateTimeOffset? At);

/// <param name="Kind">"BankLine" or "Recorded".</param>
/// <param name="Text">Where the money came from.</param>
/// <param name="Note">What happened to it since.</param>
public sealed record ClaimPaymentLine(string Kind, Guid Id, DateOnly Date, decimal Amount, string Text, string? Note, bool Voided, bool CanUndo);

/// <param name="Corrections">Plain text lines, the oldest first.</param>
public sealed record ClaimPaymentsDto(List<ClaimPaymentLine> Payments, List<string> Corrections);

/// <param name="Pending">The cash book line is above the limit: nothing has changed yet, the Präsidium has to approve.</param>
public sealed record VoidPaymentResult(bool Pending);

/// <summary>Corrects what was assigned or recorded by mistake. Books of a closed year are never changed; if a correction needed that, it is refused.</summary>
public sealed class PaymentCorrectionService(VereinsDb db, EntryVoidService voids, CashService cash, ICurrentActor actor, TimeProvider clock)
{
    private PaymentCorrection Add(CorrectionKind kind, BankTransaction tx, string reason, Guid? claimId = null, string? category = null)
    {
        var c = new PaymentCorrection { Kind = kind, BankTransactionId = tx.Id, ClaimId = claimId, Amount = tx.Amount, Category = category, Reason = reason, At = clock.GetUtcNow(), By = actor.Name };
        db.PaymentCorrections.Add(c);
        return c;
    }

    /// <summary>The credit waits in the queue again and the claim is as it was before. A payment recorded by hand that was linked stays recorded.</summary>
    public Task UnassignAsync(Guid transactionId, string? reason, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        var text = Input.Required(reason, "Begründung", 500);
        var tx = await db.BankTransactions.LockAsync(transactionId, ct) ?? throw new DomainException("Buchung nicht gefunden.");
        if (tx.MatchedApplicationId is not null) throw new DomainException("Diese Zahlung gehört zu einem Aufnahmeantrag. Mit ihr begann die Mitgliedschaft; sie lässt sich hier nicht zurücknehmen.");
        if (tx.MatchedClaimId is not { } claimId) throw new DomainException("Diese Gutschrift ist keinem Beitrag zugeordnet.");
        var claim = await db.FeeClaims.LockAsync(claimId, ct) ?? throw new DomainException("Beitrag nicht gefunden.");
        foreach (var e in await db.CashEntries.Where(e => e.BankTransactionId == tx.Id && e.FeeClaimId == claimId).ToListAsync(ct))
        {
            if (await ReceiptLinks.ClosedAsync(db, e.Date.Year, ct)) throw new DomainException($"Das Jahr {e.Date.Year} ist abgeschlossen, und dort steht diese Zahlung als Mitgliedsbeitrag. Die Zuordnung bleibt.");
            e.FeeClaimId = null;
            e.RestoreCategory(CashCategories.Fees);
        }
        if (await db.FeePayments.SingleOrDefaultAsync(p => p.BankTransactionId == tx.Id, ct) is { } recorded) recorded.BankTransactionId = null;
        else await BankCredits.TakeOffAsync(db, claim, tx.Amount, ct);
        tx.MatchedClaimId = null;
        Add(CorrectionKind.Unassigned, tx, text, claimId);
        return await db.SaveChangesAsync(ct);
    }, ct);

    /// <summary>A donation, interest or a transfer: out of the queue, with its category in the cash book.</summary>
    public Task MarkNoFeeAsync(Guid transactionId, NoFeeInput input, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        var category = Input.Required(input.Category, "Kategorie", 100);
        if (category == CashCategories.Uncategorized) throw new DomainException("Bitte angeben, was die Gutschrift ist, zum Beispiel „Spenden“.");
        // A fee for a year that was never kept in the app: possible, but not by accident.
        if (category == CashCategories.Fees && string.IsNullOrWhiteSpace(input.Reason)) throw new DomainException("Ist es doch ein Mitgliedsbeitrag, ordne ihn zu. Gibt es den Beitrag nicht in der App, schreibe das bitte in die Begründung.");
        if (input.Reason?.Trim().Length > 500) throw new DomainException("Die Begründung ist zu lang (max. 500 Zeichen).");
        var tx = await db.BankTransactions.LockAsync(transactionId, ct) ?? throw new DomainException("Buchung nicht gefunden.");
        if (tx.IsAssigned()) throw new DomainException("Buchung ist bereits zugeordnet.");
        if (tx.Amount <= 0) throw new DomainException("Das geht nur bei Gutschriften.");
        tx.Ignored = true;
        Add(CorrectionKind.NoFee, tx, input.Reason?.Trim() ?? "", category: category);
        // The books of a closed year stay as they are; the credit only leaves the queue.
        if (!await ReceiptLinks.ClosedAsync(db, tx.BookingDate.Year, ct))
            foreach (var e in await db.CashEntries.Where(e => e.BankTransactionId == tx.Id).ToListAsync(ct))
            {
                var before = e.Category;
                await cash.CategorizeAsync(e.Id, category, null, ct);
                e.PreviousCategory = before;
            }
        return await db.SaveChangesAsync(ct);
    }, ct);

    public Task UndoNoFeeAsync(Guid transactionId, string? reason, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        var text = Input.Required(reason, "Begründung", 500);
        var tx = await db.BankTransactions.LockAsync(transactionId, ct) ?? throw new DomainException("Buchung nicht gefunden.");
        if (!tx.Ignored) throw new DomainException("Diese Gutschrift ist nicht als „kein Beitrag“ markiert.");
        var category = await db.PaymentCorrections.Where(c => c.BankTransactionId == tx.Id && c.Kind == CorrectionKind.NoFee).OrderByDescending(c => c.At).Select(c => c.Category).FirstOrDefaultAsync(ct);
        tx.Ignored = false;
        Add(CorrectionKind.NoFeeUndone, tx, text, category: category);
        if (category is not null && !await ReceiptLinks.ClosedAsync(db, tx.BookingDate.Year, ct))
            foreach (var e in await db.CashEntries.Where(e => e.BankTransactionId == tx.Id && e.PreviousCategory != null).ToListAsync(ct)) e.RestoreCategory(category);
        return await db.SaveChangesAsync(ct);
    }, ct);

    /// <summary>A payment recorded by mistake. Cash goes through the cash book, with its rules for closed years and large amounts.</summary>
    public Task<VoidPaymentResult> VoidPaymentAsync(Guid paymentId, string? reason, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        var text = Input.Required(reason, "Begründung", 500);
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM fee_payments WHERE id = {paymentId} FOR UPDATE", ct);
        var payment = await db.FeePayments.FindAsync([paymentId], ct) ?? throw new DomainException("Zahlung nicht gefunden.");
        await db.Entry(payment).ReloadAsync(ct);
        if (payment.VoidedAt is not null) throw new DomainException("Diese Zahlung ist bereits storniert.");
        if (payment.BankTransactionId is not null) throw new DomainException("Diese Zahlung ist mit dem Kontoauszug verknüpft. Hebe zuerst diese Zuordnung auf.");
        await BankCredits.RequireNoApplicationAsync(db, payment.ClaimId, ct);
        if (payment.CashEntryId is { } entryId) return new VoidPaymentResult((await voids.VoidAsync(entryId, text, ct)).VoidPending);

        var claim = await db.FeeClaims.LockAsync(payment.ClaimId, ct) ?? throw new DomainException("Beitrag nicht gefunden.");
        (payment.VoidedAt, payment.VoidedBy, payment.VoidReason, payment.ReceiptId) = (clock.GetUtcNow(), actor.Name, text, null);
        await BankCredits.TakeOffAsync(db, claim, payment.Amount, ct);
        await db.SaveChangesAsync(ct);
        return new VoidPaymentResult(false);
    }, ct);

    /// <summary>Everything that was paid for a claim, also what was taken back.</summary>
    public async Task<ClaimPaymentsDto> ForClaimAsync(Guid claimId, CancellationToken ct = default)
    {
        var application = await BankCredits.FromApplicationAsync(db, claimId, ct);
        var recorded = await db.FeePayments.AsNoTracking().Where(p => p.ClaimId == claimId).ToListAsync(ct);
        var entryIds = recorded.Select(p => p.CashEntryId).OfType<Guid>().ToList();
        var pending = (await db.CashEntries.AsNoTracking().Where(e => entryIds.Contains(e.Id) && e.VoidReason != null && e.Status != EntryStatus.Voided).Select(e => e.Id).ToListAsync(ct)).ToHashSet();
        var lines = await db.BankTransactions.AsNoTracking().Where(t => t.MatchedClaimId == claimId || (t.MatchedApplicationId != null
            && db.CashEntries.Any(e => e.BankTransactionId == t.Id && e.FeeClaimId == claimId))).ToListAsync(ct);

        var result = lines.Select(t => new ClaimPaymentLine("BankLine", t.Id, t.BookingDate, t.Amount, $"Kontoauszug: {t.CounterpartyName} {t.RemittanceInfo}".Trim(),
                t.MatchedApplicationId is not null ? "Zahlung zum Aufnahmeantrag" : recorded.Any(p => p.BankTransactionId == t.Id) ? "gehört zur von Hand erfassten Überweisung" : null, false, t.MatchedApplicationId is null))
            .Concat(recorded.Select(p =>
            {
                var waits = p.CashEntryId is { } e && pending.Contains(e);
                var note = p.VoidedAt is { } at ? $"storniert am {ClubTime.Text(at)} von {p.VoidedBy}: {p.VoidReason}"
                    : waits ? "Storno beantragt, wartet auf Freigabe" : p.BankTransactionId is not null ? "im Kontoauszug gefunden" : null;
                return new ClaimPaymentLine("Recorded", p.Id, p.PaymentDate, p.Amount, (p.Kind == PaymentKind.Cash ? "Barzahlung" : "Überweisung von Hand erfasst") + $" ({p.RecordedBy}){(p.Note is null ? "" : $": {p.Note}")}",
                    note, p.VoidedAt is not null, p.VoidedAt is null && !waits && p.BankTransactionId is null && !application);
            })).OrderBy(l => l.Date).ToList();
        var corrections = await db.PaymentCorrections.AsNoTracking().Where(c => c.ClaimId == claimId).OrderBy(c => c.At).ToListAsync(ct);
        return new(result, corrections.Select(c => $"{ClubTime.Text(c.At)}: Zuordnung von {ArrearsService.Eur(c.Amount)} aufgehoben von {c.By}{(c.Reason == "" ? "" : $": {c.Reason}")}").ToList());
    }

    public async Task<List<NoFeeLine>> NoFeeAsync(CancellationToken ct = default)
    {
        var lines = await db.BankTransactions.AsNoTracking().Where(t => t.Ignored).OrderByDescending(t => t.BookingDate).ToListAsync(ct);
        var ids = lines.Select(t => t.Id).ToList();
        var marks = (await db.PaymentCorrections.AsNoTracking().Where(c => c.Kind == CorrectionKind.NoFee && ids.Contains(c.BankTransactionId)).ToListAsync(ct)).ToLookup(c => c.BankTransactionId);
        return lines.Select(t =>
        {
            var c = marks[t.Id].MaxBy(c => c.At);
            return new NoFeeLine(t.Id, t.BookingDate, t.Amount, t.CounterpartyName, t.RemittanceInfo, c?.Category, c?.Reason, c?.By, c?.At);
        }).ToList();
    }
}

public static class PaymentCorrectionEndpoints
{
    public static RouteGroupBuilder MapPaymentCorrections(this RouteGroupBuilder api)
    {
        var fees = api.MapGroup("/fees").RequireAuthorization(Policies.Finance);
        fees.MapGet("/claims/{id:guid}/payment-history", (Guid id, PaymentCorrectionService s, CancellationToken ct) => s.ForClaimAsync(id, ct));
        fees.MapPost("/payments/{id:guid}/void", (Guid id, ReasonInput input, PaymentCorrectionService s, CancellationToken ct) => s.VoidPaymentAsync(id, input.Reason, ct));
        fees.MapGet("/bank-transactions/no-fee", (PaymentCorrectionService s, CancellationToken ct) => s.NoFeeAsync(ct));
        fees.MapPost("/bank-transactions/{id:guid}/unassign", async (Guid id, ReasonInput input, PaymentCorrectionService s, CancellationToken ct) =>
        {
            await s.UnassignAsync(id, input.Reason, ct);
            return Results.NoContent();
        });
        fees.MapPost("/bank-transactions/{id:guid}/no-fee", async (Guid id, NoFeeInput input, PaymentCorrectionService s, CancellationToken ct) =>
        {
            await s.MarkNoFeeAsync(id, input, ct);
            return Results.NoContent();
        });
        fees.MapPost("/bank-transactions/{id:guid}/no-fee/undo", async (Guid id, ReasonInput input, PaymentCorrectionService s, CancellationToken ct) =>
        {
            await s.UndoNoFeeAsync(id, input.Reason, ct);
            return Results.NoContent();
        });
        return api;
    }
}
