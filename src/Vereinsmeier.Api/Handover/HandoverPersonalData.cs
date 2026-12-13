using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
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

    /// <summary>What names the person in free text and in "by whom" fields; read before the member and the logins are cleared.</summary>
    public sealed record Identity(string FirstName, string LastName, IReadOnlyCollection<string> Logins);

    public static async Task<Identity?> IdentityAsync(VereinsDb db, Guid memberId, CancellationToken ct = default)
    {
        var m = await db.Members.AsNoTracking().Where(x => x.Id == memberId).Select(x => new { x.FirstName, x.LastName }).FirstOrDefaultAsync(ct);
        if (m is null) return null;
        var links = await db.AccountLinks.AsNoTracking().Where(l => l.MemberId == memberId).Select(l => new { l.Username, l.Subject }).ToListAsync(ct);
        return new Identity(m.FirstName, m.LastName, links.SelectMany(l => new[] { l.Username, l.Subject }).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    public const string Removed = "(anonymisiert)";

    private static string Scrub(string text, Identity who)
    {
        foreach (var n in new[] { (who.FirstName + " " + who.LastName).Trim(), who.LastName, who.FirstName }.Where(n => n.Length >= 2).Distinct())
            text = Regex.Replace(text, Regex.Escape(n), Removed, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return text;
    }

    /// <summary>
    /// The member disappears from holders, deputies and successors. A closed checklist stays without the name until its own period
    /// ends: the free notes go, the person is removed from "started by", "closed by" and "done by", and own items lose names in their
    /// text. The caller saves. <paramref name="who"/> is read from the database if the caller has not cleared the member yet.
    /// </summary>
    public static async Task AnonymiseAsync(VereinsDb db, Guid memberId, Identity? who, CancellationToken ct = default)
    {
        who ??= await IdentityAsync(db, memberId, ct);
        foreach (var e in await db.EntrustedEntries.Where(e => e.HolderIds.Contains(memberId) || e.DeputyId == memberId).ToListAsync(ct))
        {
            e.HolderIds = e.HolderIds.Where(h => h != memberId).ToList();
            if (e.DeputyId == memberId) e.DeputyId = null;
        }
        var logins = who?.Logins.ToList() ?? [];
        var byLogin = logins.Select(l => l.ToLower()).ToList();
        if (byLogin.Count > 0)
            foreach (var e in await db.EntrustedEntries.Where(e => byLogin.Contains(e.UpdatedBy.ToLower())).ToListAsync(ct))
                e.UpdatedBy = Removed;
        foreach (var c in await db.HandoverChecklists.Include(c => c.Items).AsSplitQuery()
            .Where(c => c.MemberId == memberId || c.ClosedByMemberId == memberId
                || c.Items.Any(i => i.SuccessorId == memberId)
                || (byLogin.Count > 0 && (byLogin.Contains(c.StartedBy.ToLower()) || (c.ClosedBy != null && byLogin.Contains(c.ClosedBy.ToLower()))
                    || c.Items.Any(i => i.DoneBy != null && byLogin.Contains(i.DoneBy.ToLower()))))).ToListAsync(ct))
        {
            var own = c.MemberId == memberId;
            if (own) { AuditRedaction.Mark(c); c.MemberId = null; }
            if (byLogin.Contains(c.StartedBy.ToLower())) { AuditRedaction.Mark(c); c.StartedBy = Removed; }
            if (c.ClosedBy != null && byLogin.Contains(c.ClosedBy.ToLower())) { AuditRedaction.Mark(c); c.ClosedBy = Removed; }
            if (c.ClosedByMemberId == memberId) c.ClosedByMemberId = null;
            foreach (var i in c.Items)
            {
                if (own && i.Note is not null) { AuditRedaction.Mark(i); i.Note = null; }
                if (i.SuccessorId == memberId) i.SuccessorId = null;
                if (i.DoneBy != null && byLogin.Contains(i.DoneBy.ToLower())) { AuditRedaction.Mark(i); i.DoneBy = Removed; }
                if (!own) continue;
                // Free text of the own list may name the person, or others close to them.
                AuditRedaction.Mark(i);
                if (i.Kind == HandoverItemKind.Manual) { i.Title = "Eigener Punkt"; i.Hint = null; }
                else if (who is not null) { i.Title = Scrub(i.Title, who); if (i.Hint is not null) i.Hint = Scrub(i.Hint, who); }
            }
        }
        // A task on the list of somebody else can name the person, as in the task itself (ADR 0014). Only the full name is certain.
        if (who is not null && $"{who.FirstName} {who.LastName}".Trim() is { Length: > 0 } name)
            foreach (var i in await db.HandoverItems.Where(i => i.Kind == HandoverItemKind.Task && i.Title.ToLower().Contains(name.ToLower())).ToListAsync(ct))
            {
                AuditRedaction.Mark(i);
                i.Title = Regex.Replace(i.Title, $@"(?<!\w){Regex.Escape(name)}(?!\w)", Removed, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
    }

    public static Task AnonymiseAsync(VereinsDb db, Guid memberId, CancellationToken ct = default) => AnonymiseAsync(db, memberId, null, ct);

    /// <summary>The notes may be about third parties; only whether there is one. Names of other people are not part of it.</summary>
    /// <remarks>Other people in the title of a task are masked, as in the export of the tasks.</remarks>
    public static async Task<object> ExportAsync(VereinsDb db, Member member, CancellationToken ct = default)
    {
        var memberId = member.Id;
        var entries = await db.EntrustedEntries.AsNoTracking().Where(e => e.HolderIds.Contains(memberId) || e.DeputyId == memberId).OrderBy(e => e.Name).ToListAsync(ct);
        var lists = await db.HandoverChecklists.AsNoTracking().Include(c => c.Items.OrderBy(i => i.Sort)).AsSplitQuery()
            .Where(c => c.MemberId == memberId).OrderBy(c => c.StartedOn).ToListAsync(ct);
        var mask = lists.Any(c => c.Items.Any(i => i.Kind == HandoverItemKind.Task)) ? await Tasks.TaskPersonalData.MaskAsync(db, member, ct) : null;
        return new
        {
            entrusted = entries.Select(e => new { e.Id, Kind = e.Kind.ToString(), e.Name, role = e.DeputyId == memberId ? "deputy" : "holder", e.KeptAt, e.Important }),
            checklists = lists.Select(c => new
            {
                c.Id, Reason = c.Reason.ToString(), c.Function, c.EndsOn, c.StartedOn, Status = c.Status.ToString(), c.ClosedOn,
                items = c.Items.Select(i => new { Kind = i.Kind.ToString(), Title = i.Kind == HandoverItemKind.Task && mask is not null ? mask(i.Title) : i.Title, i.Hint, i.DoneOn, successorNamed = i.SuccessorId != null, noteOnRequest = i.Note != null }),
            }),
        };
    }
}
