using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

public sealed class DomainException(string message) : Exception(message);

/// <param name="notifier">Sends the welcome mail; optional so the rules can run without mail.</param>
public sealed class MemberService(VereinsDb db, MemberNotifier? notifier = null, IOptions<ClubOptions>? club = null, TimeProvider? clock = null,
    ICurrentActor? actor = null)
{
    /// <summary>Admission needs an adopted Präsidium resolution (statutes § 6). Assigns the next member number.</summary>
    public async Task<Member> AdmitAsync(Guid memberId, Guid resolutionId, MemberType type, CancellationToken ct = default)
    {
        MemberTypes.RequireAdmissible(club?.Value ?? new ClubOptions(), type);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var number = await MemberNumbers.NextAsync(db, ct);
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (member.Status != MemberStatus.Applied) throw new DomainException("Nur offene Anträge können aufgenommen werden.");
        var resolution = await ResolutionLookup.FindAsync(db, resolutionId, ResolutionUse.Decision, ct) ?? throw new DomainException("Beschluss nicht gefunden.");
        if (resolution.Body != ResolutionBody.Praesidium || resolution.Outcome != ResolutionOutcome.Adopted)
            throw new DomainException("Die Aufnahme braucht einen angenommenen Präsidiumsbeschluss.");

        member.Number = number;
        member.Status = MemberStatus.Active;
        member.Type = type;
        member.EntryDate = resolution.Date;
        member.AdmissionResolutionId = resolution.Id;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (notifier is not null) await notifier.WelcomeAsync(member, ct);
        return member;
    }

    public async Task<Member> RejectAsync(Guid memberId, Guid resolutionId, CancellationToken ct = default)
    {
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (member.Status != MemberStatus.Applied) throw new DomainException("Nur offene Anträge können abgelehnt werden.");
        MemberLifecycleRules.RequireRejectionResolution(await ResolutionLookup.FindAsync(db, resolutionId, ResolutionUse.Decision, ct), member);
        member.Status = MemberStatus.Rejected;
        member.ExitResolutionId = resolutionId;
        await db.SaveChangesAsync(ct);
        return member;
    }

    /// <summary>
    /// A voluntary exit needs no resolution. The club ends a membership only with a resolution of a Präsidium meeting and a
    /// reason: because of arrears from the day the statutes allow, or by an expulsion (UC-M-05).
    /// </summary>
    /// <remarks>
    /// A voluntary exit in the future is only entered: the member stays active until <see cref="CompleteExitsAsync"/> finds the date reached,
    /// and until then it can be taken back. The other kinds take effect when they are entered and cannot have a future date.
    /// </remarks>
    /// <param name="ground">The reason in words; only for arrears and expulsion.</param>
    public async Task<Member> ExitAsync(Guid memberId, ExitReason reason, DateOnly date, Guid? resolutionId, CancellationToken ct = default, string? ground = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var member = await LockedAsync(memberId, ct);
        if (member.Status != MemberStatus.Active) throw new DomainException("Nur aktive Mitglieder können austreten.");
        if (reason == ExitReason.Voluntary && member.ExitDate is { } planned)
            throw new DomainException($"Für dieses Mitglied ist schon ein Austritt am {ClubTime.Text(planned)} eingetragen. Zieh ihn zuerst zurück, wenn sich das Datum ändert.");
        InputRules.RequireDate(date, "Austrittsdatum");
        var (now, options) = ((clock ?? TimeProvider.System).GetUtcNow(), club?.Value ?? new ClubOptions());
        var resolution = resolutionId is null ? null : await ResolutionLookup.FindAsync(db, resolutionId.Value, ResolutionUse.Decision, ct);
        MembershipEnding? ending = null;
        if (reason is ExitReason.Arrears or ExitReason.Expelled)
        {
            if (resolutionId is null) throw new DomainException("Ein Ausschluss oder eine Beendigung wegen Beitragsrückstand braucht einen Beschluss.");
            var text = MembershipEndings.RequireGround(ground);
            var meeting = await Majorities.RequireForEndingAsync(db, options, resolution, reason, memberId, ct);
            if (reason == ExitReason.Arrears) await MembershipEndings.RequireArrearsAsync(db, member, date, ClubTime.Date(now), options, ct);
            ending = new MembershipEnding { MemberId = memberId, Reason = reason, ResolutionId = resolutionId.Value, MeetingOn = ClubTime.Date(meeting.StartsAt), RecordedAt = now, RecordedBy = actor?.Name ?? "system" };
            db.EndingReasons.Add(new EndingReason { EndingId = ending.Id, Text = text, WrittenAt = now, WrittenBy = ending.RecordedBy });
        }
        else if (resolutionId is not null) MemberLifecycleRules.RequireAdoptedPraesidiumResolution(resolution, "Die Beendigung");
        MemberLifecycleRules.RequireExitDate(member, reason, date, resolution, ClubTime.Date(now));
        if (ending is not null) db.MembershipEndings.Add(ending);
        if (reason != ExitReason.Voluntary || date <= ClubTime.Date(now)) member.Status = MemberStatus.Left;
        member.ExitReason = reason;
        member.ExitDate = date;
        member.ExitResolutionId = resolutionId;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return member;
    }

    /// <summary>The member stays. Possible until the day before the exit takes effect; the audit log keeps the entry that is taken back.</summary>
    public async Task<Member> WithdrawExitAsync(Guid memberId, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var member = await LockedAsync(memberId, ct);
        if (member.ExitDate is null) throw new DomainException("Für dieses Mitglied ist kein Austritt eingetragen.");
        if (!Membership.CanWithdrawExit(member, ClubTime.Today(clock ?? TimeProvider.System)))
            throw new DomainException("Zurückziehen lässt sich nur ein Austritt, der noch nicht wirksam ist. Ein Wiedereintritt läuft über einen neuen Antrag.");
        if (member.Status == MemberStatus.Left)
            // Entered before exits waited for their date: the login may already be on the list of removals as done.
            foreach (var link in await db.AccountLinks.Where(l => l.MemberId == memberId && l.RolesRemovedOn != null).ToListAsync(ct)) (link.RolesRemovedOn, link.RolesRemovedBy) = (null, null);
        member.Status = MemberStatus.Active;
        (member.ExitReason, member.ExitDate, member.ExitResolutionId) = (null, null, null);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return member;
    }

    /// <summary>Completes the exits whose date has come, also those of days on which the app did not run. The date stays the one that was entered.</summary>
    public async Task<int> CompleteExitsAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock ?? TimeProvider.System);
        var completed = 0;
        foreach (var id in await db.Members.Where(m => m.Status == MemberStatus.Active && m.ExitDate <= today).Select(m => m.Id).ToListAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var member = await LockedAsync(id, ct);
            // Taken back in the meantime.
            if (member.Status != MemberStatus.Active || member.ExitDate is not { } date || date > today) continue;
            member.Status = MemberStatus.Left;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            completed++;
        }
        return completed;
    }

    /// <summary>Two people may change the same member at once: the second one waits here and sees the new values.</summary>
    private async Task<Member> LockedAsync(Guid memberId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM members WHERE id = {memberId} FOR UPDATE", ct);
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        await db.Entry(member).ReloadAsync(ct);
        return member;
    }
}
