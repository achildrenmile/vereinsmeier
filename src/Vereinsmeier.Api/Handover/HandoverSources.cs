namespace Vereinsmeier.Api.Handover;

/// <param name="Title">Shown on the checklist; the person has the task, so the text is theirs.</param>
public sealed record HandoverTask(Guid Id, string Title);

/// <param name="MemberId">The departing person; null after they were anonymised.</param>
public sealed record HandoverTaskRef(Guid TaskId, Guid? MemberId);

/// <summary>The one place where open tasks (UC-B-05) enter the checklist. The task module implements it.</summary>
public interface IHandoverTaskSource
{
    Task<List<HandoverTask>> OpenAsync(Guid memberId, CancellationToken ct = default);

    /// <summary>For each task that the person does not have open any more, because it was closed or given to somebody else: the day.</summary>
    Task<Dictionary<HandoverTaskRef, DateOnly>> EndedOnAsync(IReadOnlyCollection<HandoverTaskRef> refs, CancellationToken ct = default);
}
