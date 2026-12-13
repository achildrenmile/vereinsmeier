using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

public enum ResolutionBody { Praesidium, GeneralAssembly }

public enum ResolutionOutcome { Adopted, Rejected }

/// <summary>An entry in the resolution register. The date is always the real date of the decision; nothing is backdated.</summary>
public sealed class Resolution : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Number { get; set; }
    public ResolutionBody Body { get; set; }
    public DateOnly Date { get; set; }
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public int Yes { get; set; }
    public int No { get; set; }
    public int Abstain { get; set; }
    public bool CastingVoteUsed { get; set; }
    public ResolutionOutcome Outcome { get; set; }
    public ResolutionKind Kind { get; set; }
    /// <summary>The majority that applied, e.g. "2/3"; null: simple majority.</summary>
    public string? RequiredMajority { get; set; }
    public Guid? MeetingId { get; set; }
    /// <summary>Set when the resolution came from a circular resolution in writing (Umlaufbeschluss).</summary>
    public Guid? CircularId { get; set; }
    /// <summary>Set when the Präsidium entered it without a meeting. Entries from before this rule are not marked.</summary>
    public string? WithoutMeetingReason { get; set; }
    /// <summary>Business under § 15.3 statutes: needs the consent of all Präsidium members (without conflict).</summary>
    public bool RequiresAllPraesidium { get; set; }
    /// <summary>Members excluded from the vote because of a conflict of interest.</summary>
    public List<Guid> ConflictedMemberIds { get; set; } = [];
    /// <summary>Members the resolution concerns (admission, exit, contracts, …).</summary>
    public List<Guid> MemberIds { get; set; } = [];
    /// <summary>Cash book entries the resolution concerns (approval of expenses, …).</summary>
    public List<Guid> CashEntryIds { get; set; } = [];

    /// <summary>Register label, e.g. "P-2026-003".</summary>
    public string Label => $"{(Body == ResolutionBody.Praesidium ? "P" : "GV")}-{Date.Year}-{Number:000}";
}

public static class Voting
{
    /// <summary>Simple majority of votes cast; abstentions do not count. On a tie the chair's casting vote decides.</summary>
    public static (ResolutionOutcome Outcome, bool CastingVoteUsed) Decide(int yes, int no, bool? chairVotedYes)
    {
        if (yes > no) return (ResolutionOutcome.Adopted, false);
        if (no > yes) return (ResolutionOutcome.Rejected, false);
        if (yes == 0) return (ResolutionOutcome.Rejected, false);
        return chairVotedYes switch
        {
            true => (ResolutionOutcome.Adopted, true),
            false => (ResolutionOutcome.Rejected, true),
            null => (ResolutionOutcome.Rejected, false),
        };
    }

    /// <summary>Quorum: all members invited and at least the required number present.</summary>
    public static bool HasQuorum(bool allInvited, int present, int required) => allInvited && present >= required;

    /// <summary>
    /// How many members without a conflict of interest have to be present: the configured share of the whole Präsidium,
    /// rounded up, but never more than are left without a conflict, at least 1. With 2 of 3 and four members: 3; one member
    /// conflicted → the 3 others; two conflicted → both others.
    /// </summary>
    public static int RequiredPresent(QuorumOptions quorum, int bodySize, int eligible)
    {
        if (quorum.Parts < 1 || quorum.OfParts < quorum.Parts) throw new DomainException("Die Einstellung zur Beschlussfähigkeit ist ungültig.");
        var share = (Math.Max(bodySize, 0) * quorum.Parts + quorum.OfParts - 1) / quorum.OfParts;
        return Math.Max(1, Math.Min(share, eligible));
    }

    /// <summary>
    /// Decides a Präsidium resolution with conflicts of interest taken into account (UC-B-02).
    /// Rules:
    /// <list type="bullet">
    /// <item>Members with a conflict do not vote and do not count for quorum or majority.</item>
    /// <item>Simple majority of yes over no; abstentions do not count.</item>
    /// <item>Tie: the Präsident's vote decides (casting vote). If the Präsident has a conflict, there is no casting vote
    /// and no deputy casting vote either: a tie means the motion is rejected.</item>
    /// <item>§ 15.3 business (<paramref name="requiresAll"/>): every Präsidium member without a conflict must vote yes,
    /// otherwise the motion is rejected.</item>
    /// </list>
    /// </summary>
    public static (ResolutionOutcome Outcome, bool CastingVoteUsed) DecideWithConflicts(
        int yes, int no, bool? chairVotedYes, bool chairConflicted, bool requiresAll, int eligible)
    {
        if (requiresAll) return (yes >= eligible && eligible > 0 && no == 0 ? ResolutionOutcome.Adopted : ResolutionOutcome.Rejected, false);
        return Decide(yes, no, chairConflicted ? null : chairVotedYes);
    }

    /// <summary>
    /// Evaluates a circular resolution in writing (Umlaufbeschluss) once everybody has voted or the deadline has passed.
    /// Participation (configurable): by default every Präsidium member without a conflict must take part (abstaining counts
    /// as taking part); otherwise the Präsidium quorum (<see cref="RequiredPresent"/>) applies to the members who voted.
    /// Without enough participation no resolution comes about. Majority (configurable): simple majority with the chair's
    /// casting vote (none if the chair is conflicted or abstained), or unanimity (every vote cast is yes).
    /// § 15.3 business always needs a yes from every member without a conflict.
    /// </summary>
    public static CircularOutcome DecideCircular(CircularResolutionOptions rule, QuorumOptions quorum, int bodySize, int eligible,
        int yes, int no, int abstain, bool? chairVotedYes, bool chairConflicted, bool requiresAll)
    {
        var participated = yes + no + abstain;
        if (eligible <= 0) return CircularOutcome.Invalid("Kein Präsidiumsmitglied ohne Befangenheit.");
        if (rule.RequireAllToTakePart && participated < eligible)
            return CircularOutcome.Invalid($"Nicht alle Präsidiumsmitglieder ohne Befangenheit haben abgestimmt ({participated} von {eligible}).");
        var required = RequiredPresent(quorum, bodySize, eligible);
        if (!rule.RequireAllToTakePart && participated < required)
            return CircularOutcome.Invalid($"Zu wenige Stimmen abgegeben ({participated}, nötig {required}).");

        if (requiresAll || rule.RequireUnanimity)
        {
            var needed = requiresAll ? eligible : participated;
            return CircularOutcome.Valid(yes >= needed && yes > 0 && no == 0 && (requiresAll || abstain == 0)
                ? ResolutionOutcome.Adopted : ResolutionOutcome.Rejected, false);
        }
        var (outcome, casting) = Decide(yes, no, chairConflicted ? null : chairVotedYes);
        return CircularOutcome.Valid(outcome, casting);
    }
}

public sealed record CircularOutcome(bool IsValid, ResolutionOutcome Outcome, bool CastingVoteUsed, string? FailureReason)
{
    public static CircularOutcome Valid(ResolutionOutcome outcome, bool casting) => new(true, outcome, casting, null);
    public static CircularOutcome Invalid(string reason) => new(false, ResolutionOutcome.Rejected, false, reason);
}
