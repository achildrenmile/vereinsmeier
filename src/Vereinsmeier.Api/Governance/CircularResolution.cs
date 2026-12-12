using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

public enum CircularStatus { Open, Decided, Failed }

public enum VoteChoice { Yes, No, Abstain }

/// <summary>
/// Circular resolution in writing (Umlaufbeschluss) of the Präsidium. Every eligible member votes individually in the app;
/// when everybody has voted or the deadline has passed, the result is evaluated and – if valid – becomes a numbered
/// resolution dated on the real day of the decision.
/// </summary>
public sealed class CircularResolution : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public string StartedBy { get; set; } = "";
    public Guid StartedByMemberId { get; set; }
    public DateTimeOffset Deadline { get; set; }
    public bool RequiresAllPraesidium { get; set; }
    /// <summary>Präsidium members at the start; the circular is decided by this group (minus conflicted members).</summary>
    public List<Guid> PraesidiumMemberIds { get; set; } = [];
    /// <summary>Who had the function with the casting vote at the start; more than one: nobody can cast it. Null: started before this was stored.</summary>
    public List<Guid>? ChairMemberIds { get; set; }
    public List<Guid> ConflictedMemberIds { get; set; } = [];
    public List<Guid> MemberIds { get; set; } = [];
    public List<Guid> CashEntryIds { get; set; } = [];
    public CircularStatus Status { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? FailureReason { get; set; }
    public Guid? ResolutionId { get; set; }

    public IEnumerable<Guid> EligibleMemberIds => PraesidiumMemberIds.Except(ConflictedMemberIds);
}

/// <summary>One member's vote in a circular resolution, with the login that cast it and the real time.</summary>
public sealed class CircularVote : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CircularId { get; set; }
    public Guid MemberId { get; set; }
    public VoteChoice Choice { get; set; }
    public DateTimeOffset At { get; set; }
    public string Actor { get; set; } = "";
}
