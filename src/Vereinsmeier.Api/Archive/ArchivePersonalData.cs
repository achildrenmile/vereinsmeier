using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Archive;

/// <summary>What the paper archive holds about a person, for the export and the anonymisation (UC-M-07, UC-P-03).</summary>
public static class ArchivePersonalData
{
    /// <summary>Filed documents the person is linked to: type, date, title, retention. The scan itself is not part of the export.</summary>
    public static async Task<object> ExportAsync(VereinsDb db, Guid memberId, CancellationToken ct) =>
        (await db.ArchiveDocuments.AsNoTracking().Where(d => d.Status == DocumentStatus.Filed && d.PersonIds.Contains(memberId)).OrderBy(d => d.Date).ToListAsync(ct))
        .Select(d => new { Type = d.Type?.ToString(), d.Date, d.Title, d.FiledAt, d.RetainUntil, Pages = $"{d.FirstPage}–{d.LastPage}" }).ToList();

    /// <summary>
    /// Part of the anonymisation of a member, in the same transaction. The link and the name in suggestions go from every document,
    /// titles of the remaining documents and the name of their scan file are replaced. Applications of that member alone are
    /// removed: their pages are cut out of the stored scan (a new file with a new hash; the other documents stay) or, when they
    /// were all of it, the file goes. If the pages cannot be removed now, the application stays as an open task for the Präsidium
    /// and is tried again every day. Undecided documents that suggested the person lose the recognised text; discarded ones that
    /// suggested the person lose their pages. Files that are no longer needed are queued in the transaction (<see cref="ArchiveFiles"/>);
    /// the caller drains the queue after the commit. The caller took the archive lock before its first save.
    /// </summary>
    public static async Task AnonymiseAsync(VereinsDb db, IFileStore? store, TimeProvider clock, ArchiveOptions options, Guid memberId, CancellationToken ct)
    {
        // Normally taken by the caller already; taking it again is free and keeps the order for any other caller.
        await ArchiveModel.LockAsync(db, ct);
        var docs = await db.ArchiveDocuments.Where(d => d.PersonIds.Contains(memberId) || d.SuggestedPersonIds.Contains(memberId)).ToListAsync(ct);
        var scanIds = docs.Select(d => d.ScanId).Distinct().ToList();
        var scans = await db.ArchiveScans.Where(s => scanIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var remove = new Dictionary<Guid, List<ArchiveDocument>>();
        foreach (var scan in scans.Values)
        {
            AuditRedaction.Mark(scan);
            scan.FileName = Anonymised + ScanExtension(scan);
        }
        foreach (var d in docs)
        {
            d.SuggestedPersonIds = d.SuggestedPersonIds.Where(x => x != memberId).ToList();
            d.PersonIds = d.PersonIds.Where(x => x != memberId).ToList();
            AuditRedaction.Mark(d);
            d.SuggestedTitle = null;
            if (d.Status is DocumentStatus.Suggested or DocumentStatus.Question)
            {
                // A person has not decided yet and nothing is deleted without one: the document stays, but without the text that named somebody.
                await db.ArchivePages.Where(p => p.ScanId == d.ScanId && p.Number >= d.FirstPage && p.Number <= d.LastPage)
                    .ExecuteUpdateAsync(u => u.SetProperty(p => p.Text, "").SetProperty(p => p.Letters, 0), ct);
                (d.Status, d.UnclearReason, d.Reasons) = (DocumentStatus.Question, Unclear.PersonRemoved, "");
                continue;
            }
            if (d.Status == DocumentStatus.Discarded)
            {
                // The pages of a discarded document are cut out when the scan is decided; if that did not work they go now.
                remove.TryAdd(d.ScanId, []);
                remove[d.ScanId].Add(d);
                continue;
            }
            if (d.Status != DocumentStatus.Filed) continue;
            if (d.Type == ArchiveType.Application && d.PersonIds.Count == 0 && d.ResolutionId is null && d.ReceiptId is null)
            {
                d.Title = Anonymised;
                remove.TryAdd(d.ScanId, []);
                remove[d.ScanId].Add(d);
            }
            else if (d.ResolutionId is null && d.ReceiptId is null) d.Title = Anonymised;
        }
        await db.SaveChangesAsync(ct);
        foreach (var (scanId, list) in remove)
        {
            if (!await ArchiveReduction.RemoveAsync(db, store, scans[scanId], list, clock, options, ct))
                foreach (var d in list) d.RemovalPending = true;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Before the transaction of an anonymisation: draws the scans of the person, so that nothing is drawn while locks are held.</summary>
    public static async Task PrepareAsync(VereinsDb db, IFileStore? store, ArchiveOptions options, ILogger? log, Guid memberId, CancellationToken ct) =>
        await ArchiveWork.PrepareAsync(db, store, options, log,
            await db.ArchiveDocuments.AsNoTracking().Where(d => d.PersonIds.Contains(memberId) || d.SuggestedPersonIds.Contains(memberId)).Select(d => d.ScanId).Distinct().ToListAsync(ct), ct);

    private const string Anonymised = "Anonymisiert";

    private static string ScanExtension(ArchiveScan scan) => scan.ContentType switch { "application/pdf" => ".pdf", "image/png" => ".png", "image/jpeg" => ".jpg", _ => "" };

    /// <summary>The open tasks: pages that are still in a stored scan although they have to go, and files that could not be deleted for days.</summary>
    public static async Task<int> OpenTasksAsync(VereinsDb db, ArchiveOptions options, CancellationToken ct) =>
        await db.ArchiveDocuments.CountAsync(d => d.RemovalPending, ct) + await ArchiveFiles.OpenAsync(db, options, ct);

    /// <summary>
    /// Tries to remove the pages of all pending documents (applications of anonymised people, documents whose retention ended,
    /// discarded pages). Returns the number that are done; the old files are deleted after the commit.
    /// </summary>
    public static async Task<int> RetryPendingAsync(VereinsDb db, IFileStore? store, TimeProvider clock, ArchiveOptions options, ILogger? log, CancellationToken ct)
    {
        var finished = 0;
        // Drawn before the transaction: nobody waits for the renderer.
        await ArchiveWork.PrepareAsync(db, store, options, log, await db.ArchiveDocuments.AsNoTracking().Where(d => d.RemovalPending).Select(d => d.ScanId).Distinct().ToListAsync(ct), ct);
        var committed = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await ArchiveModel.LockAsync(db, ct);
            var pending = await db.ArchiveDocuments.Where(d => d.RemovalPending).ToListAsync(ct);
            foreach (var group in pending.GroupBy(d => d.ScanId))
            {
                var scan = await db.ArchiveScans.FirstOrDefaultAsync(s => s.Id == group.Key, ct);
                if (scan is null) continue;
                var list = group.ToList();
                if (await ArchiveReduction.RemoveAsync(db, store, scan, list, clock, options, ct)) finished += list.Count;
            }
            await tx.CommitAsync(CancellationToken.None);
            committed = true;
        }
        finally
        {
            await ArchiveWork.FinishAsync(db, store, clock, log, committed);
        }
        await ArchiveFiles.DrainAsync(db, store, clock, log, ct: ct);
        return finished;
    }
}

/// <summary>
/// Daily: deletes filed applications, letters and other documents when their retention has ended and no person linked to them
/// is still a member or applicant. Contracts only show as due, a person deletes them; resolutions, minutes and receipts have
/// no end here.
/// </summary>
public sealed class ArchiveRetentionJob(VereinsDb db, IFileStore files, TimeProvider clock, ILogger<ArchiveRetentionJob> log, PraesidiumMail mail, IOptions<ClubOptions> club) : IDailyMemberJob
{
    public const string OpenKind = "archive-open-reminder";
    public const string RemovalKind = "archive-removal-reminder";

    public string Name => "archive-retention";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        try
        {
            ArchiveRender.CleanUp(club.Value.Archive, clock);
            if (ArchiveRender.Problem(club.Value.Archive) is { } problem) log.LogError("Paper archive: {Problem}", problem);
            await ArchiveFiles.DrainAsync(db, files, clock, log, daily: true, ct: ct);
            await ArchivePersonalData.RetryPendingAsync(db, files, clock, club.Value.Archive, log, ct);
            await RemindAsync(today, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Archive tasks could not be checked: {Error}", ex.GetType().Name);
        }
        db.ChangeTracker.Clear();
        var due = await db.ArchiveDocuments.AsNoTracking()
            .Where(d => d.Status == DocumentStatus.Filed && !d.RemovalPending && d.RetainUntil != null && d.RetainUntil <= today && (d.Type == ArchiveType.Application || d.Type == ArchiveType.Letter || d.Type == ArchiveType.Other))
            .Select(d => d.Id).ToListAsync(ct);
        var deleted = 0;
        foreach (var id in due)
        {
            try
            {
                if (await DeleteAsync(id, today, ct)) deleted++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The others must still be deleted; this one is tried again tomorrow.
                log.LogError("Archive document {Id} could not be deleted: {Error}", id, ex.GetType().Name);
            }
            db.ChangeTracker.Clear();
        }
        return deleted;
    }

    /// <summary>
    /// Undecided documents have no time limit and are never deleted without a person; but the Präsidium is reminded of batches that
    /// wait for longer than <see cref="ArchiveOptions.OpenReminderDays"/>, and of removals that did not work. The mails name no one.
    /// </summary>
    private async Task RemindAsync(DateOnly today, CancellationToken ct)
    {
        var days = Math.Max(1, club.Value.Archive.OpenReminderDays);
        var limit = ClubTime.StartOfDay(today.AddDays(-days));
        var open = await (from d in db.ArchiveDocuments.AsNoTracking()
                          join s in db.ArchiveScans.AsNoTracking() on d.ScanId equals s.Id
                          where (d.Status == DocumentStatus.Suggested || d.Status == DocumentStatus.Question) && d.CreatedAt < limit
                          select new { s.BatchId, d.Id }).ToListAsync(ct);
        var batches = open.GroupBy(x => x.BatchId).ToList();
        var removals = await db.ArchiveDocuments.CountAsync(d => d.RemovalPending, ct) + await ArchiveFiles.OpenAsync(db, club.Value.Archive, ct);
        if (batches.Count == 0 && removals == 0) return;
        var recipients = await mail.AllAsync(ct);
        if (recipients.Count == 0) return;
        var now = clock.GetUtcNow();
        foreach (var batch in batches)
        {
            if (await db.SentMails.AnyAsync(m => m.Kind == OpenKind && m.RelatedId == batch.Key && m.At >= limit, ct)) continue;
            foreach (var to in recipients)
                await mail.QueueAsync(to, "Erinnerung: Unterlagen im Papierarchiv warten auf eine Entscheidung",
                    $"Hallo,\n\nim Papierarchiv warten seit mehr als {days} Tagen {batch.Count()} Unterlagen auf eine Entscheidung. Es wird nichts ohne eine Person abgelegt oder gelöscht.\n\n"
                    + $"Papierarchiv:\n{mail.Link("/papierarchiv")}\n\nvereinsmeier", OpenKind, batch.Key, ct: ct);
        }
        if (removals > 0 && !await db.SentMails.AnyAsync(m => m.Kind == RemovalKind && m.At >= now.AddDays(-7), ct))
            foreach (var to in recipients)
                await mail.QueueAsync(to, "Offene Aufgabe im Papierarchiv: Seiten entfernen",
                    $"Hallo,\n\nim Papierarchiv gibt es {removals} offene Aufgaben: Seiten, die sich nicht aus einem Scan entfernen ließen, oder Dateien, die sich nicht löschen ließen. Bitte sieh nach.\n\n"
                    + $"Papierarchiv:\n{mail.Link("/papierarchiv")}\n\nvereinsmeier", RemovalKind, ClubSettings.SingletonId, ct: ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task<bool> DeleteAsync(Guid id, DateOnly today, CancellationToken ct)
    {
        bool removed;
        var scanId = await db.ArchiveDocuments.AsNoTracking().Where(d => d.Id == id).Select(d => (Guid?)d.ScanId).FirstOrDefaultAsync(ct);
        if (scanId is null) return false;
        await ArchiveWork.PrepareAsync(db, files, club.Value.Archive, log, [scanId.Value], ct);
        var committed = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await ArchiveModel.LockAsync(db, ct);
            var doc = await db.ArchiveDocuments.FirstOrDefaultAsync(d => d.Id == id, ct);
            if (doc is not { Status: DocumentStatus.Filed, RemovalPending: false } || doc.RetainUntil is not { } until || until > today) return false;
            // Somebody who is still a member or applicant keeps their papers.
            var people = doc.PersonIds;
            if (people.Count > 0 && await db.Members.AnyAsync(m => people.Contains(m.Id) && m.AnonymisedAt == null && m.Status != MemberStatus.Left && m.Status != MemberStatus.Rejected, ct))
                return false;
            // The entry goes only together with its pages: if they cannot be cut out now, it becomes an open task and is tried again.
            var scan = await db.ArchiveScans.FirstAsync(s => s.Id == doc.ScanId, ct);
            removed = await ArchiveReduction.RemoveAsync(db, files, scan, [doc], clock, club.Value.Archive, ct);
            if (!removed)
            {
                doc.RemovalPending = true;
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(CancellationToken.None);
            committed = true;
        }
        finally
        {
            await ArchiveWork.FinishAsync(db, files, clock, log, committed);
        }
        await ArchiveFiles.DrainAsync(db, files, clock, log, ct: ct);
        return removed;
    }
}
