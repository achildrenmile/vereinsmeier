using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

/// <summary>History entry: the member type changed (supporting ↔ ordinary) by a resolution. Append-only.</summary>
public sealed class MemberTypeChange : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MemberId { get; set; }
    public MemberType From { get; set; }
    public MemberType To { get; set; }
    /// <summary>Real date the change was recorded; never backdated.</summary>
    public DateOnly Date { get; set; }
    public Guid ResolutionId { get; set; }
}

public static class MemberLifecycleRules
{
    /// <summary>
    /// The Kassier is warned when an exemption proof of an active member in a proof-based category
    /// expires within the warning period (and has not expired yet).
    /// </summary>
    public static bool ProofWarningDue(Member m, DateOnly today, ClubOptions club)
    {
        if (m.Status != MemberStatus.Active || m.ExemptionProofUntil is not { } until) return false;
        var category = club.FeeCategories.FirstOrDefault(c => c.Key == m.FeeCategory);
        if (category is null || !category.RequiresProof) return false;
        return today <= until && today >= WarningWindowStart(until, club);
    }

    public static DateOnly WarningWindowStart(DateOnly proofUntil, ClubOptions club) =>
        proofUntil.AddDays(-club.ExemptionProofWarningDays);

    /// <summary>A resolution decides; this only checks that it is an adopted Präsidium resolution.</summary>
    public static void RequireAdoptedPraesidiumResolution(Resolution? r, string purpose)
    {
        if (r is null) throw new DomainException("Beschluss nicht gefunden.");
        if (r.Body != ResolutionBody.Praesidium || r.Outcome != ResolutionOutcome.Adopted)
            throw new DomainException($"{purpose} braucht einen angenommenen Präsidiumsbeschluss.");
    }

    /// <summary>A termination letter exists only for exits by termination (arrears, expulsion) decided by a resolution.</summary>
    public static bool HasTerminationLetter(Member m) =>
        m.Status == MemberStatus.Left
        && m.ExitReason is ExitReason.Arrears or ExitReason.Expelled
        && m.ExitResolutionId is not null
        && m.ExitDate is not null;
}
