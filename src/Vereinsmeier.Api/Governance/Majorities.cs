using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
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
    /// Unanimous: everybody present who may vote is recorded with yes. An abstention, a no or a missing vote is not. The
    /// member concerned and members with a conflict do not count. Who was not at the meeting is not needed; the quorum was
    /// checked when the meeting decided. Without a meeting there is no attendance, so the whole Präsidium of that day counts.
    /// </summary>
    public static async Task RequireForExpulsionAsync(VereinsDb db, ClubOptions club, Resolution r, Guid memberId, CancellationToken ct)
    {
        if (!club.Majorities.UnanimousExpulsion) return;
        var meeting = r.MeetingId is { } id ? await db.Meetings.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct) : null;
        var body = meeting?.PresentMemberIds
            ?? (r.CircularId is { } c ? await db.CircularResolutions.Where(x => x.Id == c).Select(x => x.PraesidiumMemberIds).FirstOrDefaultAsync(ct) : null)
            ?? (await OfficeDirectory.PraesidiumAsync(db, club.Offices, r.Date, ct)).Select(m => m.Id).ToList();
        var voters = body.Count(p => p != memberId && !r.ConflictedMemberIds.Contains(p));
        var counts = $"Beschluss {r.Label}: Ja {r.Yes}, Nein {r.No}, Enthaltung {r.Abstain}; stimmberechtigt {(meeting is null ? "im Präsidium" : "anwesend")}: {voters}, ohne die betroffene Person und ohne Befangene.";
        if (r.Yes + r.No + r.Abstain > voters && body.Contains(memberId) && !r.ConflictedMemberIds.Contains(memberId))
            throw new DomainException($"Die betroffene Person darf über den eigenen Ausschluss nicht mitstimmen. {counts}");
        if (voters == 0 || r.Yes != voters || r.No > 0 || r.Abstain > 0)
            throw new DomainException($"Ein Ausschluss braucht einen einstimmigen Beschluss: Alle {(meeting is null ? "" : "anwesenden ")}Präsidiumsmitglieder, die abstimmen dürfen, müssen mit Ja erfasst sein. Eine Enthaltung oder fehlende Stimme gilt nicht als einstimmig. {counts}");
    }
}
