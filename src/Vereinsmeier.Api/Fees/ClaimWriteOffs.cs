using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Fees;

/// <summary>
/// The Präsidium gave up the open rest of a claim (UC-F-03). The claim stays with its payments and gets the status
/// <see cref="ClaimStatus.Cancelled"/>; nothing is deleted.
/// </summary>
public sealed class ClaimWriteOff : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClaimId { get; set; }
    /// <summary>What was open on that day.</summary>
    public decimal Amount { get; set; }
    [AuditRedacted] public string Reason { get; set; } = "";
    public Guid? ResolutionId { get; set; }
    public DateTimeOffset At { get; set; }
    public string By { get; set; } = "";
    /// <summary>Account id (sub) and the member it was linked to; the name can change.</summary>
    [AuditRedacted] public string? ByAccount { get; set; }
    public Guid? ByMemberId { get; set; }
}

public sealed record WriteOffInput(string? Reason, Guid? ResolutionId);

/// <param name="PaidAmount">What was paid in total, including a payment that came after the write-off.</param>
public sealed record WriteOffDto(Guid ClaimId, Guid MemberId, string Name, int Year, string Reference, decimal ClaimAmount, decimal PaidAmount, decimal Amount,
    string Reason, string? Resolution, DateTimeOffset At, string By);

public sealed record LatePaymentInput(Guid ClaimId);

public sealed class ClaimWriteOffService(VereinsDb db, ICurrentActor actor, TimeProvider clock)
{
    public async Task WriteOffAsync(Guid claimId, WriteOffInput input, CancellationToken ct = default)
    {
        var reason = Input.Required(input.Reason, "Begründung", 500);
        if (input.ResolutionId is { } rid)
        {
            var resolution = await ResolutionLookup.FindAsync(db, rid, ResolutionUse.Decision, ct) ?? throw new DomainException("Beschluss nicht gefunden.");
            if (resolution.Outcome != ResolutionOutcome.Adopted) throw new DomainException("Dieser Beschluss wurde nicht angenommen.");
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // A payment that is being recorded at the same time must not get lost.
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM fee_claims WHERE id = {claimId} FOR UPDATE", ct);
        var claim = await db.FeeClaims.FindAsync([claimId], ct) ?? throw new DomainException("Forderung nicht gefunden.");
        await db.Entry(claim).ReloadAsync(ct);
        if (claim.Status != ClaimStatus.Open || claim.Outstanding <= 0) throw new DomainException("Nur eine offene Forderung kann abgeschrieben werden.");
        db.ClaimWriteOffs.Add(new ClaimWriteOff
        {
            ClaimId = claim.Id, Amount = claim.Outstanding, Reason = reason, ResolutionId = input.ResolutionId, At = clock.GetUtcNow(), By = actor.Name,
            ByAccount = actor.Account, ByMemberId = await AccountMemberAsync(ct),
        });
        claim.Status = ClaimStatus.Cancelled;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task<Guid?> AccountMemberAsync(CancellationToken ct) => actor.Account is not { } account ? null
        : await db.AccountLinks.Where(l => l.Subject == account && l.Status == LinkStatus.Confirmed).Select(l => l.MemberId).FirstOrDefaultAsync(ct);

    /// <summary>All write-offs, or those of one member; the newest first.</summary>
    public async Task<List<WriteOffDto>> ListAsync(Guid? memberId = null, CancellationToken ct = default) =>
        (await (
            from w in db.ClaimWriteOffs.AsNoTracking()
            join c in db.FeeClaims.AsNoTracking() on w.ClaimId equals c.Id
            join m in db.Members.AsNoTracking() on c.MemberId equals m.Id
            join r in db.Resolutions.AsNoTracking() on w.ResolutionId equals r.Id into rs
            from r in rs.DefaultIfEmpty()
            where memberId == null || c.MemberId == memberId
            orderby w.At descending
            select new { w, c, m, r }).ToListAsync(ct))
        .Select(x => new WriteOffDto(x.c.Id, x.m.Id, x.m.FullName.Trim(), x.c.Year, x.c.Reference, x.c.Amount, x.c.PaidAmount, x.w.Amount, x.w.Reason,
            x.r is null ? null : $"{x.r.Label} {x.r.Title}", x.w.At, x.w.By)).ToList();

    /// <summary>
    /// References of written-off claims. The import never assigns a credit that names one of them; it waits for a person,
    /// also when the amount would fit another claim of the same member.
    /// </summary>
    public static Task<List<string>> ReferencesAsync(VereinsDb db, CancellationToken ct = default) =>
        db.FeeClaims.Where(c => c.Status == ClaimStatus.Cancelled).Select(c => c.Reference).ToListAsync(ct);

    /// <summary>A person decides that a credit belongs to a written-off claim. The claim counts as paid once the full amount is there.</summary>
    public async Task AssignLatePaymentAsync(Guid transactionId, Guid claimId, CancellationToken ct = default)
    {
        await using var dbTx = await db.Database.BeginTransactionAsync(ct);
        await BookingLock.SharedAsync(db, ct);
        var tx = await db.BankTransactions.LockAsync(transactionId, ct) ?? throw new DomainException("Buchung nicht gefunden.");
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM fee_claims WHERE id = {claimId} FOR UPDATE", ct);
        var claim = await db.FeeClaims.FindAsync([claimId], ct) ?? throw new DomainException("Forderung nicht gefunden.");
        await db.Entry(claim).ReloadAsync(ct);
        if (claim.Status != ClaimStatus.Cancelled) throw new DomainException("Diese Forderung ist nicht abgeschrieben.");
        if (tx.IsAssigned()) throw new DomainException("Buchung ist bereits zugeordnet.");
        if (tx.Amount <= 0) throw new DomainException("Nur Gutschriften können zugeordnet werden.");
        PaymentMatcher.Apply(new MatchResult(tx, claim, MatchKind.Reference));
        foreach (var entry in await db.CashEntries.Where(e => e.BankTransactionId == tx.Id).ToListAsync(ct))
        {
            if (await db.FiscalYears.AnyAsync(f => f.Year == entry.Date.Year, ct))
                throw new DomainException($"Das Jahr {entry.Date.Year} ist abgeschlossen und kann nicht mehr geändert werden.");
            entry.Category = CashCategories.Fees;
            entry.FeeClaimId = claim.Id;
        }
        await db.SaveChangesAsync(ct);
        await dbTx.CommitAsync(ct);
    }
}

public static class ClaimWriteOffEndpoints
{
    public static RouteGroupBuilder MapClaimWriteOffs(this RouteGroupBuilder api)
    {
        var fees = api.MapGroup("/fees").RequireAuthorization(Policies.Finance);
        fees.MapGet("/write-offs", (ClaimWriteOffService s, CancellationToken ct) => s.ListAsync(ct: ct));
        fees.MapPost("/claims/{id:guid}/write-off", async (Guid id, WriteOffInput input, ClaimWriteOffService s, CancellationToken ct) =>
        {
            await s.WriteOffAsync(id, input, ct);
            return Results.NoContent();
        }).RequireAuthorization(Policies.Praesidium);
        fees.MapPost("/bank-transactions/{id:guid}/assign-written-off", async (Guid id, LatePaymentInput input, ClaimWriteOffService s, CancellationToken ct) =>
        {
            await s.AssignLatePaymentAsync(id, input.ClaimId, ct);
            return Results.NoContent();
        });
        api.MapGet("/members/{id:guid}/write-offs", (Guid id, ClaimWriteOffService s, CancellationToken ct) => s.ListAsync(id, ct)).RequireAuthorization(Policies.Praesidium);
        return api;
    }
}
