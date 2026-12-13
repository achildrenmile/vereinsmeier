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
    /// Part of the anonymisation of a member, in the same save: the link goes from every document, and applications of that
    /// member alone are deleted with their scan, like the online application. The scan of a letter stays until its retention
    /// ends: it cannot be changed, and the daily job deletes it then. Returns the files to delete after the commit.
    /// </summary>
    public static async Task<List<string>> AnonymiseAsync(VereinsDb db, Guid memberId, CancellationToken ct)
    {
        var keys = new List<string>();
        var service = new ArchiveCleanup(db);
        foreach (var d in await db.ArchiveDocuments.Where(d => d.PersonIds.Contains(memberId) || d.SuggestedPersonIds.Contains(memberId)).ToListAsync(ct))
        {
            d.SuggestedPersonIds = d.SuggestedPersonIds.Where(x => x != memberId).ToList();
            d.PersonIds = d.PersonIds.Where(x => x != memberId).ToList();
            if (d.Status != DocumentStatus.Filed) continue;
            if (d.Type == ArchiveType.Application && d.PersonIds.Count == 0 && d.ResolutionId is null && d.ReceiptId is null)
            {
                if (await service.RemoveAsync(d, ct) is { } key) keys.Add(key);
            }
            else if (d.Type is ArchiveType.Letter or ArchiveType.Other)
            {
                AuditRedaction.Mark(d);
                d.Title = "Anonymisiert";
            }
        }
        return keys;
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
public sealed class ArchiveRetentionJob(VereinsDb db, IFileStore files, TimeProvider clock, ILogger<ArchiveRetentionJob> log) : IDailyMemberJob
{
    public string Name => "archive-retention";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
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
