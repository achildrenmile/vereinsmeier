using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

public enum ResolutionBody { Praesidium, GeneralAssembly }

public enum ResolutionOutcome { Adopted, Rejected }

/// <summary>An entry in the resolution register. The date is the real day of the decision: of the meeting, otherwise of the entry. Nobody can choose it.</summary>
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
    /// <summary>
    /// Set when the Präsidium decided although fewer than the required share were present, because only members with a
    /// conflict of interest were absent. Shown with the resolution and in the minutes.
    /// </summary>
    public string? QuorumNote { get; set; }
    /// <summary>Members excluded from the vote because of a conflict of interest.</summary>
    public List<Guid> ConflictedMemberIds { get; set; } = [];
    /// <summary>
    /// Präsidium meeting: who was present when it was decided. The attendance of the meeting may change afterwards, e.g. when
    /// somebody leaves the room for a later item. Null: not recorded, then the list of the meeting counts.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<Guid>? PresentMemberIds { get; set; }
    /// <summary>Members the resolution concerns (admission, exit, contracts, …).</summary>
    public List<Guid> MemberIds { get; set; } = [];
    /// <summary>Cash book entries the resolution concerns (approval of expenses, …).</summary>
    public List<Guid> CashEntryIds { get; set; } = [];

    /// <summary>
    /// Taken over from the paper archive (UC-T-06). <see cref="Date"/> is the original date of the decision, <see cref="EnteredAt"/> the day
    /// it was entered (kept for every entry); <see cref="Number"/> comes from a series of its own, so the numbers of the current register stay without gaps.
    /// </summary>
    public bool Historic { get; set; }
    /// <summary>The number on the paper, as written there; only for <see cref="Historic"/> entries.</summary>
    public string? OriginalNumber { get; set; }
    public DateTimeOffset? EnteredAt { get; set; }
    /// <summary>
    /// The day of entry if it is not <see cref="Date"/>, e.g. for a resolution written down two days after the meeting. Null for entries
    /// from before the time was stored; they keep the date and number they were given.
    /// </summary>
    public DateOnly? EnteredLaterOn => !Historic && EnteredAt is { } at && ClubTime.Date(at) is var day && day != Date ? day : null;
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

    /// <summary>The configured share of the whole Präsidium, rounded up, at least 1.</summary>
    public static int Share(QuorumOptions quorum, int bodySize)
    {
        if (quorum.Parts < 1 || quorum.OfParts < quorum.Parts) throw new DomainException("Die Einstellung zur Beschlussfähigkeit ist ungültig.");
        return Math.Max(1, (Math.Max(bodySize, 0) * quorum.Parts + quorum.OfParts - 1) / quorum.OfParts);
    }

    /// <summary>
    /// Presence in a Präsidium meeting. Members with a conflict of interest count if they are present: the statutes ask for
    /// presence, not for a vote. If the share is missed only because members with a conflict are absent, the meeting can
    /// still decide once everybody without a conflict is present; <c>Note</c> then says that the statutes do not settle this.
    /// </summary>
    /// <param name="present">Everybody present, with and without a conflict.</param>
    /// <param name="eligible">Members of the Präsidium without a conflict, present or not.</param>
    public static (bool Met, string? Note) MeetingQuorum(QuorumOptions quorum, int bodySize, int present, int eligible, int presentEligible)
    {
        var share = Share(quorum, bodySize);
        if (presentEligible <= 0) return (false, null);
        if (present >= share) return (true, null);
        if (eligible >= bodySize || presentEligible < RequiredPresent(quorum, bodySize, eligible)) return (false, null);
        return (true, $"Anwesend waren {present} von {bodySize} Mitgliedern des Präsidiums, nötig sind {share}. Es fehlten nur Befangene. Die Statuten regeln diesen Fall nicht.");
    }

    /// <summary>
    /// How many members without a conflict of interest are needed if those with a conflict take no part: the share of the
    /// whole Präsidium, but never more than are left without a conflict, at least 1. With 2 of 3 and four members: 3; one
    /// member conflicted → the 3 others; two conflicted → both others.
    /// </summary>
    public static int RequiredPresent(QuorumOptions quorum, int bodySize, int eligible) => Math.Max(1, Math.Min(Share(quorum, bodySize), eligible));

    /// <summary>
    /// Decides a Präsidium resolution with conflicts of interest taken into account (UC-B-02).
    /// Rules:
    /// <list type="bullet">
    /// <item>Members with a conflict do not vote and do not count for the majority; for the quorum see <see cref="MeetingQuorum"/>.</item>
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
