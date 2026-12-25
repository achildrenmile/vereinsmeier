using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Cash;

public sealed record ReasonInput(string? Reason);

/// <summary>
/// Takes back a line that was booked by mistake (UC-K-01). The line stays visible with reason, person and time and counts
/// nowhere. A booked amount above the limit needs the same persons as the approval of an expense; until then it counts.
/// </summary>
public static class EntryVoids
{
    public static void RequireNotVoided(CashEntry e)
    {
        if (e.Status == EntryStatus.Voided) throw new DomainException("Diese Buchung ist storniert und kann nicht mehr geändert werden.");
        if (e.VoidPending) throw new DomainException("Für diese Buchung ist ein Storno beantragt. Bitte zuerst darüber entscheiden.");
    }

    public static string? Describe(CashEntry e) => e.VoidReason is null ? null
        : e.VoidedAt is { } at ? $"storniert am {ClubTime.Text(at)} von {e.VoidedBy}: {e.VoidReason}" : $"Storno beantragt von {e.VoidedBy}: {e.VoidReason}";

    /// <summary>Money that was booked and is above the limit, in or out. A draft that never counted can be withdrawn alone.</summary>
    public static bool NeedsApproval(CashEntry e, decimal limit) => Math.Abs(e.Amount) > limit && (e.Status == EntryStatus.Approved || e.CategoryChangedBy is not null);

    /// <summary>The caller holds the booking lock and the row, and saves. A fee payment behind the line is taken off its claim; the receipt is free for the right booking.</summary>
    internal static async Task ApplyAsync(VereinsDb db, CashEntry e, DateTimeOffset now, CancellationToken ct)
    {
        (e.Status, e.VoidedAt, e.ReviewPending, e.ReceiptId) = (EntryStatus.Voided, now, false, null);
        if (await db.FeePayments.SingleOrDefaultAsync(p => p.CashEntryId == e.Id && p.VoidedAt == null, ct) is not { } payment) return;
        var claim = await db.FeeClaims.LockAsync(payment.ClaimId, ct) ?? throw new DomainException("Beitrag nicht gefunden.");
        (payment.VoidedAt, payment.VoidedBy, payment.VoidReason, payment.ReceiptId) = (now, e.VoidedBy, e.VoidReason, null);
        await BankCredits.TakeOffAsync(db, claim, payment.Amount, ct);
    }
}

public sealed class EntryVoidService(VereinsDb db, ICurrentActor actor, TimeProvider clock, IOptions<ClubOptions> club)
{
    public Task<CashEntry> VoidAsync(Guid id, string? reason, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        var text = Input.Required(reason, "Begründung", 500);
        var e = await LoadAsync(id, ct);
        EntryVoids.RequireNotVoided(e);
        if (await ReceiptLinks.ClosedAsync(db, e.Date.Year, ct)) throw new DomainException($"Das Jahr {e.Date.Year} ist abgeschlossen und kann nicht mehr geändert werden.");
        if (e.BankTransactionId is not null)
            throw new DomainException("Diese Buchung kommt aus dem Kontoauszug, das Geld ist also wirklich geflossen. Ändere stattdessen die Kategorie oder hebe bei „Beiträge“ die Zuordnung auf.");
        if (e.ApplicationId is not null) throw new DomainException("Diese Zahlung gehört zu einem Aufnahmeantrag und lässt sich hier nicht stornieren.");
        if (e.FeeClaimId is { } claimId) await BankCredits.RequireNoApplicationAsync(db, claimId, ct);

        var by = await OfficeHolder.FindAsync(db, club.Value.Offices, actor.Account, ClubTime.Today(clock), ct);
        (e.VoidReason, e.VoidedBy, e.VoidedByAccount, e.VoidedByMemberId) = (text, actor.Name, actor.Account, by.MemberId);
        e.VoidedByFunction = ExpenseApprovalRules.FunctionOf(by.Functions.Contains);
        if (EntryVoids.NeedsApproval(e, club.Value.ApprovalThreshold)) e.VoidRound++;
        else await EntryVoids.ApplyAsync(db, e, clock.GetUtcNow(), ct);
        await db.SaveChangesAsync(ct);
        return e;
    }, ct);

    /// <summary>The line stays as it was. Approvals given for the request do not count for a later one.</summary>
    public Task<CashEntry> WithdrawAsync(Guid id, CancellationToken ct = default) => BookingLock.BookAsync(db, async () =>
    {
        var e = await LoadAsync(id, ct);
        if (!e.VoidPending) throw new DomainException("Für diese Buchung ist kein Storno beantragt.");
        (e.VoidReason, e.VoidedBy, e.VoidedByAccount, e.VoidedByMemberId, e.VoidedByFunction) = (null, null, null, null, null);
        await db.SaveChangesAsync(ct);
        return e;
    }, ct);

    private async Task<CashEntry> LoadAsync(Guid id, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM cash_entries WHERE id = {id} FOR UPDATE", ct);
        var e = await db.CashEntries.FindAsync([id], ct) ?? throw new DomainException("Buchung nicht gefunden.");
        await db.Entry(e).ReloadAsync(ct);
        return e;
    }
}

public static class EntryVoidEndpoints
{
    public static RouteGroupBuilder MapEntryVoids(this RouteGroupBuilder api)
    {
        var entries = api.MapGroup("/cash/entries").RequireAuthorization(Policies.Finance);
        entries.MapPost("/{id:guid}/void", (Guid id, ReasonInput input, EntryVoidService s, CancellationToken ct) => s.VoidAsync(id, input.Reason, ct));
        entries.MapPost("/{id:guid}/void/withdraw", (Guid id, EntryVoidService s, CancellationToken ct) => s.WithdrawAsync(id, ct));
        return api;
    }
}
