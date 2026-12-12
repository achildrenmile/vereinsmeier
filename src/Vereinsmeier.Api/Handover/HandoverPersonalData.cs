using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Handover;

/// <summary>Export, erasure and retention of what the handover holds about a member.</summary>
public static class HandoverPersonalData
{
    /// <summary>Ids whose audit entries and mails concern the member.</summary>
    public static async Task<List<Guid>> IdsAsync(VereinsDb db, Guid memberId, CancellationToken ct = default)
    {
        var lists = await db.HandoverChecklists.Where(c => c.MemberId == memberId).Select(c => c.Id).ToListAsync(ct);
        var items = await db.HandoverItems.Where(i => lists.Contains(i.ChecklistId)).Select(i => i.Id).ToListAsync(ct);
        return [.. lists, .. items];
    }

    /// <summary>An open handover has to be finished before the person is anonymised: it is the record of what they gave back.</summary>
    public static async Task<List<string>> BlockersAsync(VereinsDb db, Guid memberId, CancellationToken ct = default) =>
        await db.HandoverChecklists.AnyAsync(c => c.MemberId == memberId && c.Status == HandoverStatus.Open, ct) ? ["Offene Übergabe-Checkliste"] : [];

    /// <summary>
    /// The member disappears from holders, deputies and successors. A closed checklist stays without the name until its own period
    /// ends; the free notes go, because they may name people. The caller saves.
    /// </summary>
    public static async Task AnonymiseAsync(VereinsDb db, Guid memberId, CancellationToken ct = default)
    {
        foreach (var e in await db.EntrustedEntries.Where(e => e.HolderIds.Contains(memberId) || e.DeputyId == memberId).ToListAsync(ct))
        {
            e.HolderIds = e.HolderIds.Where(h => h != memberId).ToList();
            if (e.DeputyId == memberId) e.DeputyId = null;
        }
        foreach (var c in await db.HandoverChecklists.Include(c => c.Items).AsSplitQuery()
            .Where(c => c.MemberId == memberId || c.ClosedByMemberId == memberId || c.Items.Any(i => i.SuccessorId == memberId)).ToListAsync(ct))
        {
            if (c.MemberId == memberId)
            {
                AuditRedaction.Mark(c);
                c.MemberId = null;
                foreach (var i in c.Items.Where(i => i.Note is not null))
                {
                    AuditRedaction.Mark(i);
                    i.Note = null;
                }
            }
            if (c.ClosedByMemberId == memberId) c.ClosedByMemberId = null;
            foreach (var i in c.Items.Where(i => i.SuccessorId == memberId)) i.SuccessorId = null;
        }
    }

    /// <summary>The notes may be about third parties; only whether there is one. Names of other people are not part of it.</summary>
    public static async Task<object> ExportAsync(VereinsDb db, Guid memberId, CancellationToken ct = default)
    {
        var entries = await db.EntrustedEntries.AsNoTracking().Where(e => e.HolderIds.Contains(memberId) || e.DeputyId == memberId).OrderBy(e => e.Name).ToListAsync(ct);
        var lists = await db.HandoverChecklists.AsNoTracking().Include(c => c.Items.OrderBy(i => i.Sort)).AsSplitQuery()
            .Where(c => c.MemberId == memberId).OrderBy(c => c.StartedOn).ToListAsync(ct);
        return new
        {
            entrusted = entries.Select(e => new { e.Id, Kind = e.Kind.ToString(), e.Name, role = e.DeputyId == memberId ? "deputy" : "holder", e.KeptAt, e.Important }),
            checklists = lists.Select(c => new
            {
                c.Id, Reason = c.Reason.ToString(), c.Function, c.EndsOn, c.StartedOn, Status = c.Status.ToString(), c.ClosedOn,
                items = c.Items.Select(i => new { Kind = i.Kind.ToString(), i.Title, i.Hint, i.DoneOn, successorNamed = i.SuccessorId != null, noteOnRequest = i.Note != null }),
            }),
        };
    }
}
