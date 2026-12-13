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
    /// and is tried again every day. Undecided documents that suggested the person lose the recognised text. Returns the files to
    /// delete after the commit.
    /// </summary>
    public static async Task<List<string>> AnonymiseAsync(VereinsDb db, IFileStore? store, TimeProvider clock, Guid memberId, CancellationToken ct)
    {
        // Filing and discarding take this lock first as well, so both see the same state.
        await ArchiveModel.LockAsync(db, ct);
        var keys = new List<string>();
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
            var (done, oldKey) = await ArchiveReduction.RemoveAsync(db, store, scans[scanId], list, clock, ct);
            if (done) { if (oldKey is not null) keys.Add(oldKey); }
            else foreach (var d in list) d.RemovalPending = true;
        }
        await db.SaveChangesAsync(ct);
        return keys;
    }

    private const string Anonymised = "Anonymisiert";

    private static string ScanExtension(ArchiveScan scan) => scan.ContentType switch { "application/pdf" => ".pdf", "image/png" => ".png", "image/jpeg" => ".jpg", _ => "" };

    /// <summary>The open tasks: applications of anonymised people whose pages are still in a stored scan.</summary>
    public static Task<int> OpenTasksAsync(VereinsDb db, CancellationToken ct) => db.ArchiveDocuments.CountAsync(d => d.RemovalPending, ct);

    /// <summary>Tries to remove the pages of all pending applications. Returns the number that are done; the old files are deleted here.</summary>
    public static async Task<int> RetryPendingAsync(VereinsDb db, IFileStore? store, TimeProvider clock, CancellationToken ct)
    {
        var finished = 0;
        var deleteAfter = new List<string>();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await ArchiveModel.LockAsync(db, ct);
            var pending = await db.ArchiveDocuments.Where(d => d.RemovalPending).ToListAsync(ct);
            foreach (var group in pending.GroupBy(d => d.ScanId))
            {
                var scan = await db.ArchiveScans.FirstOrDefaultAsync(s => s.Id == group.Key, ct);
                if (scan is null) continue;
                var list = group.ToList();
                var (done, oldKey) = await ArchiveReduction.RemoveAsync(db, store, scan, list, clock, ct);
                if (!done) continue;
                finished += list.Count;
                if (oldKey is not null) deleteAfter.Add(oldKey);
            }
            await tx.CommitAsync(ct);
        }
        if (store is not null) foreach (var key in deleteAfter) await store.DeleteAsync(key, ct);
        return finished;
    }
}

/// <summary>Removes a filed document, and its file with the last one. Does not save beyond the removal.</summary>
public sealed class ArchiveCleanup(VereinsDb db)
{
    /// <returns>The storage key of the scan if it was removed with the document.</returns>
    public async Task<string?> RemoveAsync(ArchiveDocument doc, CancellationToken ct)
    {
        AuditRedaction.Mark(doc);
        db.ArchiveDocuments.Remove(doc);
        await db.SaveChangesAsync(ct);
        // The file stays while any document of it is filed or still undecided.
        if (await db.ArchiveDocuments.AnyAsync(d => d.ScanId == doc.ScanId && d.Status != DocumentStatus.Discarded, ct)) return null;
        var scan = await db.ArchiveScans.FirstAsync(s => s.Id == doc.ScanId, ct);
        db.ArchiveDocuments.RemoveRange(await db.ArchiveDocuments.Where(d => d.ScanId == scan.Id).ToListAsync(ct));
        AuditRedaction.Mark(scan);
        db.ArchiveScans.Remove(scan);
        await db.SaveChangesAsync(ct);
        return scan.StorageKey;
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
            await ArchivePersonalData.RetryPendingAsync(db, files, clock, ct);
            await RemindAsync(today, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Archive tasks could not be checked: {Error}", ex.GetType().Name);
        }
        db.ChangeTracker.Clear();
        var due = await db.ArchiveDocuments.AsNoTracking()
            .Where(d => d.Status == DocumentStatus.Filed && d.RetainUntil != null && d.RetainUntil <= today && (d.Type == ArchiveType.Application || d.Type == ArchiveType.Letter || d.Type == ArchiveType.Other))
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
        var removals = await db.ArchiveDocuments.CountAsync(d => d.RemovalPending, ct);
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
                    $"Hallo,\n\nim Papierarchiv gibt es {removals} Unterlagen einer anonymisierten Person, deren Seiten sich nicht aus dem Scan entfernen ließen. Bitte sieh nach.\n\n"
                    + $"Papierarchiv:\n{mail.Link("/papierarchiv")}\n\nvereinsmeier", RemovalKind, ClubSettings.SingletonId, ct: ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task<bool> DeleteAsync(Guid id, DateOnly today, CancellationToken ct)
    {
        string? key;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await ArchiveModel.LockAsync(db, ct);
            var doc = await db.ArchiveDocuments.FirstOrDefaultAsync(d => d.Id == id, ct);
            if (doc is not { Status: DocumentStatus.Filed } || doc.RetainUntil is not { } until || until > today) return false;
            // Somebody who is still a member or applicant keeps their papers.
            var people = doc.PersonIds;
            if (people.Count > 0 && await db.Members.AnyAsync(m => people.Contains(m.Id) && m.AnonymisedAt == null && m.Status != MemberStatus.Left && m.Status != MemberStatus.Rejected, ct))
                return false;
            key = await new ArchiveCleanup(db).RemoveAsync(doc, ct);
            await tx.CommitAsync(ct);
        }
        if (key is not null) await files.DeleteAsync(key, ct);
        return true;
    }
}
