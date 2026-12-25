using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

/// <summary>History entry: the member type changed by a resolution. Append-only.</summary>
public sealed class MemberTypeChange : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MemberId { get; set; }
    public MemberType From { get; set; }
    public MemberType To { get; set; }
    /// <summary>Real date the change was recorded; never backdated.</summary>
    public DateOnly Date { get; set; }
    public Guid ResolutionId { get; set; }
    /// <summary>Time of the entry; null for changes from before it was stored.</summary>
    public DateTimeOffset? RecordedAt { get; set; }
}

public static class MemberLifecycleRules
{
    /// <summary>
    /// The Kassier is warned when an exemption proof of an active member in a proof-based category
    /// expires within the warning period (and has not expired yet). Members somebody else pays for are left out.
    /// </summary>
    public static bool ProofWarningDue(Member m, DateOnly today, ClubOptions club)
    {
        if (m.Status != MemberStatus.Active || m.ExemptionProofUntil is not { } until || m.HouseholdHeadId is not null || !club.PaysFee(m.Type)) return false;
        var category = club.FeeCategories.FirstOrDefault(c => c.Key == m.FeeCategory);
        if (category is null || !category.RequiresProof) return false;
        return today <= until && today >= WarningWindowStart(until, club);
    }

    public static DateOnly WarningWindowStart(DateOnly proofUntil, ClubOptions club) =>
        proofUntil.AddDays(-club.ExemptionProofWarningDays);

    /// <summary>A resolution decides; this only checks that it is an adopted Präsidium resolution.</summary>
    public static void RequireAdoptedPraesidiumResolution(Resolution? r, string purpose) =>
        RequireAdoptedResolution(r, ResolutionBody.Praesidium, purpose);

    public static void RequireAdoptedResolution(Resolution? r, ResolutionBody body, string purpose)
    {
        if (r is null) throw new DomainException("Beschluss nicht gefunden.");
        ResolutionLookup.Require(r, ResolutionUse.Decision);
        if (r.Body != body || r.Outcome != ResolutionOutcome.Adopted)
            throw new DomainException(body == ResolutionBody.Praesidium
                ? $"{purpose} braucht einen angenommenen Präsidiumsbeschluss."
                : $"{purpose} braucht einen angenommenen Beschluss der Generalversammlung.");
    }

    /// <summary>
    /// A rejection is written down either as an adopted "Ablehnung" or as an "Aufnahme" that was voted down, so the outcome is
    /// not checked; the Präsidium must have decided, and not about somebody else.
    /// </summary>
    public static void RequireRejectionResolution(Resolution? r, Member member)
    {
        if (r is null) throw new DomainException("Beschluss nicht gefunden.");
        ResolutionLookup.Require(r, ResolutionUse.Decision);
        if (r.Body != ResolutionBody.Praesidium) throw new DomainException("Die Ablehnung braucht einen Beschluss des Präsidiums.");
        if (r.MemberIds.Count > 0 && !r.MemberIds.Contains(member.Id)) throw new DomainException("Dieser Beschluss betrifft eine andere Person.");
    }

    /// <summary>
    /// Nothing is backdated: a voluntary exit counts from today on, a termination from its resolution on. Only a death has
    /// its real date in the past. A voluntary exit can be entered ahead until the end of the next year. The other kinds take effect
    /// when they are entered, so a later day would take vote and login away before the date on record.
    /// </summary>
    public static void RequireExitDate(Member m, ExitReason reason, DateOnly date, Resolution? resolution, DateOnly today)
    {
        if (m.EntryDate is { } entry && date < entry) throw new DomainException($"Das Datum liegt vor dem Eintritt am {entry:dd.MM.yyyy}.");
        if (reason == ExitReason.Deceased)
        {
            if (date > today) throw new DomainException("Das Datum darf nicht in der Zukunft liegen.");
            return;
        }
        if (reason is ExitReason.Arrears or ExitReason.Expelled)
        {
            if (resolution is not null && date < resolution.Date) throw new DomainException($"Das Datum liegt vor dem Beschluss vom {resolution.Date:dd.MM.yyyy}.");
            if (date > today) throw new DomainException("Das Datum darf nicht in der Zukunft liegen: Eine Beendigung durch den Verein gilt, sobald sie eingetragen ist. Bitte trag sie an dem Tag ein, an dem sie gelten soll.");
            return;
        }
        if (date < today) throw new DomainException("Der Austritt darf nicht in der Vergangenheit liegen. Trag das heutige oder ein späteres Datum ein.");
        var last = new DateOnly(today.Year + 1, 12, 31);
        if (date > last) throw new DomainException($"Der Austritt kann höchstens bis {last:dd.MM.yyyy} im Voraus eingetragen werden.");
    }

    /// <summary>A termination letter exists only for exits by termination (arrears, expulsion) decided by a resolution.</summary>
    public static bool HasTerminationLetter(Member m) =>
        m.Status == MemberStatus.Left
        && m.ExitReason is ExitReason.Arrears or ExitReason.Expelled
        && m.ExitResolutionId is not null
        && m.ExitDate is not null;
}
