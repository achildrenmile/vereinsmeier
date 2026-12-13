using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

/// <summary>Präsidium meeting or general assembly.</summary>
public sealed class Meeting : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public ResolutionBody Body { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public string? Location { get; set; }
    public string? OnlineLink { get; set; }
    public List<string> Agenda { get; set; } = [];
    public DateTimeOffset? InvitationSentAt { get; set; }
    public int InvitedCount { get; set; }
    /// <summary>General assembly: members without a recorded invitation. Computed while open, fixed at closing; null: not known.</summary>
    public int? NotInvitedCount { get; set; }
    public List<Guid> PresentMemberIds { get; set; } = [];
    public string? Minutes { get; set; }
    /// <summary>
    /// Member types with a vote in this general assembly, fixed at its first resolution or at closing, so later settings
    /// do not change it. Null: not fixed yet, or closed before this was stored; then the settings apply.
    /// </summary>
    public List<MemberType>? VotingTypes { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}

public sealed class Motion : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MeetingId { get; set; }
    public Guid? MemberId { get; set; }
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTimeOffset SubmittedAt { get; set; }
}

/// <summary>Every mail the tool sends is recorded (recipient, subject, time, error).</summary>
public sealed class SentMail
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public string To { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Kind { get; set; } = "";
    public Guid? RelatedId { get; set; }
    public string? Error { get; set; }
    /// <summary>The outbox row that delivers this mail (null for mails sent before the outbox existed).</summary>
    public Guid? OutboxMailId { get; set; }
}
