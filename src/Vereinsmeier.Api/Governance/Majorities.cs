using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

/// <summary>What a resolution of the general assembly is about, as far as it changes the majority it needs.</summary>
public enum ResolutionKind { Ordinary, StatuteChange, Dissolution }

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

public sealed record MajoritiesDto(bool UnanimousExpulsion, string Qualified);

public static class Majorities
{
    /// <summary>Reached with exactly the share; abstentions are not valid votes; at least one yes.</summary>
    public static bool IsQualified(int yes, int no, int yesParts, int ofParts) => yes > 0 && ofParts * yes >= yesParts * (yes + no);

    /// <summary>
    /// Decides a resolution on the statutes or the dissolution again with its own majority; there is no casting vote.
    /// The majority that applied is stored, so a later setting changes nothing in old resolutions.
    /// </summary>
    public static void Apply(Resolution r, ResolutionKind kind, ClubOptions club)
    {
        if (kind == ResolutionKind.Ordinary) return;
        if (!Enum.IsDefined(kind)) throw new DomainException("Unbekannte Art des Beschlusses.");
        if (r.Body != ResolutionBody.GeneralAssembly) throw new DomainException("Eine Statutenänderung oder die Auflösung des Vereins beschließt nur die Generalversammlung.");
        (r.Kind, r.RequiredMajority, r.CastingVoteUsed) = (kind, club.Majorities.Qualified, false);
        r.Outcome = IsQualified(r.Yes, r.No, club.Majorities.QualifiedYesParts, club.Majorities.QualifiedOfParts) ? ResolutionOutcome.Adopted : ResolutionOutcome.Rejected;
    }

    /// <summary>For register, minutes and PDF; null for an ordinary resolution.</summary>
    public static string? Text(Resolution r) => r.Kind switch
    {
        ResolutionKind.StatuteChange => $"Statutenänderung, nötig {r.RequiredMajority} der gültigen Stimmen",
        ResolutionKind.Dissolution => $"Auflösung des Vereins, nötig {r.RequiredMajority} der gültigen Stimmen",
        _ => null,
    };

    /// <summary>
    /// Unanimous in the sense of the circular resolution: quorum met, every vote cast is yes, no abstention. In a meeting
    /// and a circular resolution the quorum was checked when it was decided; a resolution without a meeting is checked here.
    /// </summary>
    public static async Task RequireForExpulsionAsync(VereinsDb db, ClubOptions club, Resolution r, CancellationToken ct)
    {
        if (!club.Majorities.UnanimousExpulsion) return;
        var counts = $"Beschluss {r.Label}: Ja {r.Yes}, Nein {r.No}, Enthaltung {r.Abstain}.";
        if (r.Yes == 0 || r.No > 0 || r.Abstain > 0)
            throw new DomainException($"Ein Ausschluss braucht einen einstimmigen Beschluss des Präsidiums, ohne Gegenstimme und ohne Enthaltung. {counts}");
        if (r.MeetingId is not null || r.CircularId is not null) return;
        var praesidium = await db.Members.Where(m => m.Status == MemberStatus.Active && m.PraesidiumFunction != null).Select(m => m.Id).ToListAsync(ct);
        var required = Voting.RequiredPresent(club.PraesidiumQuorum, praesidium.Count, praesidium.Count(id => !r.ConflictedMemberIds.Contains(id)));
        if (r.Yes < required)
            throw new DomainException($"Ein Ausschluss braucht einen einstimmigen Beschluss eines beschlussfähigen Präsidiums (mindestens {required} Stimmen). {counts}");
    }
}
