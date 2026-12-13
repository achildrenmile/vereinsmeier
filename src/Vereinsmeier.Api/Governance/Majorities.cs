using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

/// <summary>
/// What a resolution is about, as far as a rule of its own applies. The general assembly decides on the statutes and the
/// dissolution, the Präsidium in a meeting on ending a membership because of arrears or on an expulsion.
/// </summary>
public enum ResolutionKind { Ordinary, StatuteChange, Dissolution, ArrearsEnding, Expulsion }

/// <summary>Majorities beyond the simple one (ADR 0006); the defaults follow the statutes of the first club.</summary>
public sealed class MajorityOptions
{
    /// <summary>The expulsion of a member needs a unanimous Präsidium resolution. False: any adopted one.</summary>
    public bool UnanimousExpulsion { get; set; } = true;
    /// <summary>Changing the statutes and dissolving the association need at least this share of the valid votes: 2 of 3.</summary>
    public int QualifiedYesParts { get; set; } = 2;
    public int QualifiedOfParts { get; set; } = 3;

    public string Qualified => QualifiedYesParts > 0 && QualifiedOfParts >= QualifiedYesParts ? $"{QualifiedYesParts}/{QualifiedOfParts}"
        : throw new DomainException("Die Einstellung „Club:Majorities“ ist ungültig.");
}

public sealed record MajoritiesDto(bool UnanimousExpulsion, string Qualified, string ExpulsionGround, int ArrearsMonths);

public static class Majorities
{
    /// <summary>Reached with exactly the share; abstentions are not valid votes; at least one yes.</summary>
    public static bool IsQualified(int yes, int no, int yesParts, int ofParts) => yes > 0 && ofParts * yes >= yesParts * (yes + no);

    /// <summary>
    /// Decides a resolution on the statutes or the dissolution again with its own majority; there is no casting vote.
    /// The majority that applied is stored, so a later setting changes nothing in old resolutions.
    /// </summary>
    /// <param name="voters">Präsidium meeting: how many were present and may vote. Null outside of a meeting.</param>
    public static void Apply(Resolution r, ResolutionKind kind, ClubOptions club, int? voters = null)
    {
        if (kind == ResolutionKind.Ordinary) return;
        if (!Enum.IsDefined(kind)) throw new DomainException("Unbekannte Art des Beschlusses.");
        if (IsEnding(kind))
        {
            if (r.Body != ResolutionBody.Praesidium || voters is not { } present) throw new DomainException("Über eine Beendigung oder einen Ausschluss beschließt nur das Präsidium in einer Sitzung.");
            r.Kind = kind;
            if (kind == ResolutionKind.ArrearsEnding || !club.Majorities.UnanimousExpulsion) return;
            (r.RequiredMajority, r.CastingVoteUsed) = (Unanimous, false);
            r.Outcome = IsUnanimous(r, present) ? ResolutionOutcome.Adopted : ResolutionOutcome.Rejected;
            return;
        }
        if (r.Body != ResolutionBody.GeneralAssembly) throw new DomainException("Eine Statutenänderung oder die Auflösung des Vereins beschließt nur die Generalversammlung.");
        (r.Kind, r.RequiredMajority, r.CastingVoteUsed) = (kind, club.Majorities.Qualified, false);
        r.Outcome = IsQualified(r.Yes, r.No, club.Majorities.QualifiedYesParts, club.Majorities.QualifiedOfParts) ? ResolutionOutcome.Adopted : ResolutionOutcome.Rejected;
    }

    /// <summary>For register, minutes and PDF; null for an ordinary resolution.</summary>
    public static string? Text(Resolution r) => r.Kind switch
    {
        ResolutionKind.StatuteChange => $"Statutenänderung, nötig {r.RequiredMajority} der gültigen Stimmen",
        ResolutionKind.Dissolution => $"Auflösung des Vereins, nötig {r.RequiredMajority} der gültigen Stimmen",
        ResolutionKind.ArrearsEnding => "Beendigung wegen Beitragsrückstand, einfache Mehrheit",
        ResolutionKind.Expulsion => "Ausschluss" + (r.RequiredMajority is null ? ", einfache Mehrheit" : ", einstimmig nötig (Ja von allen Anwesenden, die abstimmen dürfen)"),
        _ => null,
    };

    public const string Unanimous = "einstimmig";

    public static bool IsEnding(ResolutionKind kind) => kind is ResolutionKind.ArrearsEnding or ResolutionKind.Expulsion;

    /// <summary>Everybody present who may vote said yes. The statutes do not mention abstentions; here one is not unanimous, and neither is a missing vote.</summary>
    private static bool IsUnanimous(Resolution r, int voters) => voters > 0 && r.Yes == voters && r.No == 0 && r.Abstain == 0;

    /// <summary>
    /// A membership ends by the club only with an adopted resolution of the Präsidium that was taken in a meeting and names
    /// the member. The member concerned does not vote. An expulsion is unanimous: the absent are not needed, the
    /// quorum was checked when the meeting decided.
    /// </summary>
    public static async Task<Meeting> RequireForEndingAsync(VereinsDb db, ClubOptions club, Resolution? r, ExitReason reason, Guid memberId, CancellationToken ct)
    {
        var (kind, other, what) = reason == ExitReason.Expelled
            ? (ResolutionKind.Expulsion, ResolutionKind.ArrearsEnding, "Ein Ausschluss") : (ResolutionKind.ArrearsEnding, ResolutionKind.Expulsion, "Eine Beendigung wegen Beitragsrückstand");
        MemberLifecycleRules.RequireAdoptedPraesidiumResolution(r, what);
        if (r!.MeetingId is not { } id || await db.Meetings.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct) is not { } meeting)
            throw new DomainException($"{what} braucht einen Beschluss, der in einer Präsidiumssitzung gefasst wurde. {r.Label} ist {(r.CircularId is null ? "ohne Sitzung erfasst" : "ein Umlaufbeschluss")}.");
        if (r.Kind == other) throw new DomainException($"{r.Label} ist ein Beschluss über {(other == ResolutionKind.Expulsion ? "einen Ausschluss" : "eine Beendigung wegen Beitragsrückstand")} und gilt hier nicht.");
        if (r.Kind != kind && r.Kind != ResolutionKind.Ordinary) throw new DomainException($"{r.Label} betrifft etwas anderes.");
        if (!r.MemberIds.Contains(memberId)) throw new DomainException($"Der Beschluss {r.Label} nennt dieses Mitglied nicht.");

        var present = r.PresentMemberIds ?? meeting.PresentMemberIds;
        var voters = present.Count(p => p != memberId && !r.ConflictedMemberIds.Contains(p));
        var counts = $"Beschluss {r.Label}: Ja {r.Yes}, Nein {r.No}, Enthaltung {r.Abstain}; stimmberechtigt anwesend: {voters}, ohne die betroffene Person und ohne Befangene.";
        if (r.Yes + r.No + r.Abstain > voters && present.Contains(memberId) && !r.ConflictedMemberIds.Contains(memberId))
            throw new DomainException($"Die betroffene Person darf nicht mitstimmen. {counts}");
        if (reason == ExitReason.Expelled && club.Majorities.UnanimousExpulsion && !IsUnanimous(r, voters))
            throw new DomainException($"Ein Ausschluss braucht einen einstimmigen Beschluss: Alle anwesenden Präsidiumsmitglieder, die abstimmen dürfen, müssen mit Ja erfasst sein. Eine Enthaltung oder fehlende Stimme gilt nicht als einstimmig. {counts}");
        return meeting;
    }
}
