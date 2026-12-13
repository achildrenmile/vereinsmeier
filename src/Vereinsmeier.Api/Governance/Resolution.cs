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
    public Guid? MeetingId { get; set; }
    /// <summary>Set when the resolution came from a circular resolution in writing (Umlaufbeschluss).</summary>
    public Guid? CircularId { get; set; }
    /// <summary>Business under § 15.3 statutes: needs the consent of all Präsidium members (without conflict).</summary>
    public bool RequiresAllPraesidium { get; set; }
    /// <summary>Members excluded from the vote because of a conflict of interest.</summary>
    public List<Guid> ConflictedMemberIds { get; set; } = [];
    /// <summary>Members the resolution concerns (admission, exit, contracts, …).</summary>
    public List<Guid> MemberIds { get; set; } = [];
    /// <summary>Cash book entries the resolution concerns (approval of expenses, …).</summary>
    public List<Guid> CashEntryIds { get; set; } = [];

    /// <summary>
    /// Taken over from the paper archive (UC-T-06). <see cref="Date"/> is the original date of the decision, <see cref="EnteredAt"/> the day
    /// it was entered; <see cref="Number"/> comes from a series of its own, so the numbers of the current register stay without gaps.
    /// </summary>
    public bool Historic { get; set; }
    /// <summary>The number on the paper, as written there; only for <see cref="Historic"/> entries.</summary>
    public string? OriginalNumber { get; set; }
    public DateTimeOffset? EnteredAt { get; set; }
    public string? EnteredBy { get; set; }
    /// <summary>The scan the entry was taken from.</summary>
    public Guid? ArchiveDocumentId { get; set; }

    public const string HistoricText = "Aus dem Papierarchiv übernommen. Der Wortlaut steht im Scan.";

    /// <summary>Register label, e.g. "P-2026-003"; taken-over resolutions "P-Ü-003" (own series, no year).</summary>
    public string Label => $"{(Body == ResolutionBody.Praesidium ? "P" : "GV")}-{(Historic ? "Ü" : Date.Year.ToString())}-{Number:000}";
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

    /// <summary>Quorum: all members invited and at least the configured number present.</summary>
    public static bool HasQuorum(bool allInvited, int present, int required) => allInvited && present >= required;

    /// <summary>
    /// Quorum without the members that have a conflict of interest: the configured ratio
    /// (quorum / Präsidium size, e.g. 3 of 4) applied to the members that may vote, rounded up, at least 1.
    /// Example: quorum 3 of 4, one member conflicted → 3 of the remaining 3 must be present.
    /// </summary>
    public static int RequiredPresent(int quorum, int bodySize, int eligible)
    {
        if (eligible <= 0) return 1;
        if (bodySize <= 0 || eligible >= bodySize) return Math.Min(quorum, Math.Max(eligible, 1));
        return Math.Max(1, (int)Math.Ceiling((double)quorum * eligible / bodySize));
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
    public static CircularOutcome DecideCircular(CircularResolutionOptions rule, int quorum, int bodySize, int eligible,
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
