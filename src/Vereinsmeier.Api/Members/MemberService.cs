using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

public sealed class DomainException(string message) : Exception(message);

/// <param name="notifier">Sends the welcome mail; optional so the rules can run without mail.</param>
public sealed class MemberService(VereinsDb db, MemberNotifier? notifier = null, IOptions<ClubOptions>? club = null, TimeProvider? clock = null)
{
    /// <summary>Admission needs an adopted Präsidium resolution (statutes § 6). Assigns the next member number.</summary>
    public async Task<Member> AdmitAsync(Guid memberId, Guid resolutionId, MemberType type, CancellationToken ct = default)
    {
        MemberTypes.RequireAdmissible(club?.Value ?? new ClubOptions(), type);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var number = await MemberNumbers.NextAsync(db, ct);
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (member.Status != MemberStatus.Applied) throw new DomainException("Nur offene Anträge können aufgenommen werden.");
        var resolution = await db.Resolutions.FindAsync([resolutionId], ct) ?? throw new DomainException("Beschluss nicht gefunden.");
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
        MemberLifecycleRules.RequireRejectionResolution(await db.Resolutions.FindAsync([resolutionId], ct), member);
        member.Status = MemberStatus.Rejected;
        member.ExitResolutionId = resolutionId;
        await db.SaveChangesAsync(ct);
        return member;
    }

    /// <summary>Voluntary exit needs no resolution; arrears and expulsion do (statutes § 9).</summary>
    public async Task<Member> ExitAsync(Guid memberId, ExitReason reason, DateOnly date, Guid? resolutionId, CancellationToken ct = default)
    {
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (member.Status != MemberStatus.Active) throw new DomainException("Nur aktive Mitglieder können austreten.");
        InputRules.RequireDate(date, "Austrittsdatum");
        if (reason is ExitReason.Arrears or ExitReason.Expelled && resolutionId is null)
            throw new DomainException("Ein Ausschluss oder eine Beendigung wegen Rückstand braucht einen Beschluss.");
        var resolution = resolutionId is null ? null : await db.Resolutions.FindAsync([resolutionId.Value], ct);
        if (resolutionId is not null) MemberLifecycleRules.RequireAdoptedPraesidiumResolution(resolution, "Die Beendigung");
        if (reason == ExitReason.Expelled) await Majorities.RequireForExpulsionAsync(db, club?.Value ?? new ClubOptions(), resolution!, memberId, ct);
        MemberLifecycleRules.RequireExitDate(member, reason, date, resolution, ClubTime.Today(clock ?? TimeProvider.System));
        member.Status = MemberStatus.Left;
        member.ExitReason = reason;
        member.ExitDate = date;
        member.ExitResolutionId = resolutionId;
        await db.SaveChangesAsync(ct);
        return member;
    }
}
