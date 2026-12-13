using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Fees;

/// <summary>No reminders and no termination suggestion for a member (UC-F-03), e.g. after an agreement on instalments. The claims stay open.</summary>
public sealed class DunningPause : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MemberId { get; set; }
    /// <summary>The day it was set; never backdated.</summary>
    public DateOnly StartsOn { get; set; }
    /// <summary>Last day of the pause; null: until a person ends it.</summary>
    public DateOnly? Until { get; set; }
    [AuditRedacted] public string Reason { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public string StartedBy { get; set; } = "";
    public DateTimeOffset? EndedAt { get; set; }
    public string? EndedBy { get; set; }
    [AuditRedacted] public string? EndReason { get; set; }
}

public sealed record PauseInput(string? Reason, DateOnly? Until);

public sealed record EndPauseInput(string? Reason);

public sealed record PauseDto(Guid Id, DateOnly StartsOn, DateOnly? Until, string Reason, string StartedBy)
{
    public static PauseDto From(DunningPause p) => new(p.Id, p.StartsOn, p.Until, p.Reason, p.StartedBy);
}

public sealed class DunningPauseService(VereinsDb db, ICurrentActor actor, TimeProvider clock)
{
    /// <summary>Pauses in force on the day: not ended by a person and not past their last day.</summary>
    public static IQueryable<DunningPause> InForce(VereinsDb db, DateOnly today) =>
        db.DunningPauses.Where(p => p.EndedAt == null && (p.Until == null || p.Until >= today));

    public async Task<PauseDto> StartAsync(Guid memberId, PauseInput input, CancellationToken ct = default)
    {
        var reason = Input.Required(input.Reason, "Begründung", 500);
        var today = ClubTime.Today(clock);
        if (input.Until < today) throw new DomainException("Das Ende der Pause liegt in der Vergangenheit.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Serialises two people who pause the same member at once.
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM members WHERE id = {memberId} FOR UPDATE", ct);
        var m = await db.Members.AsNoTracking().FirstOrDefaultAsync(x => x.Id == memberId, ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (m.Status != MemberStatus.Active) throw new DomainException("Nur für aktive Mitglieder ist eine Mahnpause möglich.");
        if (await InForce(db, today).AnyAsync(p => p.MemberId == memberId, ct)) throw new DomainException("Für dieses Mitglied läuft bereits eine Mahnpause.");
        var pause = new DunningPause { MemberId = memberId, StartsOn = today, Until = input.Until, Reason = reason, StartedAt = clock.GetUtcNow(), StartedBy = actor.Name };
        db.DunningPauses.Add(pause);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return PauseDto.From(pause);
    }

    public async Task EndAsync(Guid memberId, EndPauseInput input, CancellationToken ct = default)
    {
        var reason = Input.Required(input.Reason, "Begründung", 500);
        var pause = await InForce(db, ClubTime.Today(clock)).FirstOrDefaultAsync(p => p.MemberId == memberId, ct)
            ?? throw new DomainException("Für dieses Mitglied läuft keine Mahnpause.");
        (pause.EndedAt, pause.EndedBy, pause.EndReason) = (clock.GetUtcNow(), actor.Name, reason);
        await db.SaveChangesAsync(ct);
    }
}
