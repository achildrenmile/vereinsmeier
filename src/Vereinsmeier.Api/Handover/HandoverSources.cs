using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Handover;

/// <param name="Title">Shown on the checklist; the person has the task, so the text is theirs.</param>
public sealed record HandoverTask(Guid Id, string Title);

/// <summary>
/// The one place where open tasks (UC-B-05) enter the checklist. The task module implements it; until it is connected
/// <see cref="NoTasks"/> is registered and the checklist simply has no task items. Connecting it (after the task module
/// is merged) is one class and one line in <see cref="HandoverEndpoints.AddHandover"/>:
/// <c>OpenAsync</c> reads the open tasks with <c>ResponsibleId == memberId</c> and <c>Status == Open</c>,
/// <c>ClosedOnAsync</c> tells for given task ids on which day a task was closed or given to somebody else.
/// </summary>
public interface IHandoverTaskSource
{
    Task<List<HandoverTask>> OpenAsync(Guid memberId, CancellationToken ct = default);

    /// <summary>For each id of a task that is no longer open for the person: the day it stopped being open.</summary>
    Task<Dictionary<Guid, DateOnly>> ClosedOnAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct = default);
}

public sealed class NoTasks : IHandoverTaskSource
{
    public Task<List<HandoverTask>> OpenAsync(Guid memberId, CancellationToken ct = default) => Task.FromResult(new List<HandoverTask>());

    public Task<Dictionary<Guid, DateOnly>> ClosedOnAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct = default) => Task.FromResult(new Dictionary<Guid, DateOnly>());
}
