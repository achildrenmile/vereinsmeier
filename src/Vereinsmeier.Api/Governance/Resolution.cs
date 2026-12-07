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

    /// <summary>Quorum: all members invited and at least the configured number present.</summary>
    public static bool HasQuorum(bool allInvited, int present, int required) => allInvited && present >= required;
}
