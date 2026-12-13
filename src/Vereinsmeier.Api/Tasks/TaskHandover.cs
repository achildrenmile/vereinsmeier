using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Handover;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Tasks;

/// <summary>Brings the open tasks of a person into their handover checklist (UC-G-03, ADR 0015). It only reads.</summary>
public sealed class TaskHandover(VereinsDb db) : IHandoverTaskSource
{
    public async Task<List<HandoverTask>> OpenAsync(Guid memberId, CancellationToken ct = default) =>
        await db.Tasks.AsNoTracking().Where(t => t.ResponsibleId == memberId && t.Status == ClubTaskStatus.Open)
            .OrderBy(t => t.DueOn).ThenBy(t => t.Title).Select(t => new HandoverTask(t.Id, t.Title)).ToListAsync(ct);

    /// <summary>A task that somebody else has now ended with the day of its latest assignment.</summary>
    public async Task<Dictionary<HandoverTaskRef, DateOnly>> EndedOnAsync(IReadOnlyCollection<HandoverTaskRef> refs, CancellationToken ct = default)
    {
        if (refs.Count == 0) return [];
        var ids = refs.Select(r => r.TaskId).Distinct().ToList();
        var tasks = await db.Tasks.AsNoTracking().Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);
        var result = new Dictionary<HandoverTaskRef, DateOnly>();
        foreach (var r in refs)
            if (tasks.TryGetValue(r.TaskId, out var t))
            {
                if (t.ResponsibleId is { } now && now != r.MemberId) result[r] = t.AssignedOn;
                else if (t.ClosedOn is { } closed) result[r] = closed;
            }
        return result;
    }
}
