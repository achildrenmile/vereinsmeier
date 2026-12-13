using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Governance;

/// <param name="Reason">Why there was neither a meeting nor a circular resolution.</param>
public sealed record DirectResolutionInput(ResolutionBody Body, string Title, string Text, int Yes, int No, int Abstain, bool? ChairVotedYes,
    bool RequiresAllPraesidium = false, List<Guid>? ConflictedMemberIds = null, List<Guid>? MemberIds = null, List<Guid>? CashEntryIds = null, string? Reason = null);

/// <summary>
/// A resolution of the Präsidium that is entered without a meeting in the app (UC-B-02). It carries a reason and is
/// marked everywhere. The general assembly decides only in a meeting.
/// </summary>
public sealed class DirectResolutionService(VereinsDb db, ResolutionService resolutions)
{
    public const string Mark = "ohne Sitzung erfasst";

    public async Task<Resolution> RecordAsync(DirectResolutionInput input, CancellationToken ct = default)
    {
        if (input.Body != ResolutionBody.Praesidium)
            throw new DomainException("Beschlüsse der Generalversammlung können nur in einer Sitzung erfasst werden.");
        var reason = Input.Required(input.Reason, "Begründung, warum es keine Sitzung gab,", 1000);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var r = await resolutions.RecordAsync(new(input.Body, input.Title, input.Text ?? "", input.Yes, input.No, input.Abstain, input.ChairVotedYes,
            input.RequiresAllPraesidium, input.ConflictedMemberIds, input.MemberIds, input.CashEntryIds), ct);
        r.WithoutMeetingReason = reason;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return r;
    }
}
