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
    /// <param name="ground">The reason in words; only for arrears and expulsion.</param>
    public async Task<Member> ExitAsync(Guid memberId, ExitReason reason, DateOnly date, Guid? resolutionId, CancellationToken ct = default, string? ground = null)
    {
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (member.Status != MemberStatus.Active) throw new DomainException("Nur aktive Mitglieder können austreten.");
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
        member.Status = MemberStatus.Left;
        member.ExitReason = reason;
        member.ExitDate = date;
        member.ExitResolutionId = resolutionId;
        await db.SaveChangesAsync(ct);
        return member;
    }
}
