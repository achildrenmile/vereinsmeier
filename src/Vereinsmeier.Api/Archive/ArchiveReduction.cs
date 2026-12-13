using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Archive;

/// <summary>
/// The one way pages leave a stored scan: anonymisation of a person, retention, deleting a document by hand and discarding.
/// A new file is made without them (a picture copy of the pages that stay, see <see cref="ArchiveRender"/>), the upload is replaced
/// (new hash, new key; the hash of the original stays in the audit entry of the scan) and the page numbers of the documents that stay
/// move up. Pages that a person discarded go with it. The caller holds the archive lock and the transaction, saves the rest, and
/// drains <see cref="ArchiveFiles"/> after the commit.
/// </summary>
public static class ArchiveReduction
{
    private static readonly TimeSpan MinimumLimit = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The scan after the pages of <paramref name="remove"/> (and of all discarded documents) are gone. False if that is not possible
    /// now: nothing has changed then, and the caller makes it an open task or refuses.
    /// </summary>
    public static async Task<bool> RemoveAsync(VereinsDb db, IFileStore? store, ArchiveScan scan, IReadOnlyCollection<ArchiveDocument> remove, TimeProvider clock, ArchiveOptions options, CancellationToken ct)
    {
        var all = await db.ArchiveDocuments.Where(d => d.ScanId == scan.Id && d.Status != DocumentStatus.Discarded).OrderBy(d => d.FirstPage).ToListAsync(ct);
        var removeIds = remove.Select(d => d.Id).ToHashSet();
        var remaining = all.Where(d => !removeIds.Contains(d.Id)).ToList();

        if (remaining.Count == 0)
        {
            // Nothing of the file is needed any more.
            foreach (var d in await db.ArchiveDocuments.Where(d => d.ScanId == scan.Id).ToListAsync(ct))
            {
                AuditRedaction.Mark(d);
                db.ArchiveDocuments.Remove(d);
            }
            await db.ArchivePages.Where(p => p.ScanId == scan.Id).ExecuteDeleteAsync(ct);
            ArchiveFiles.Queue(db, scan.StorageKey, clock);
            AuditRedaction.Mark(scan);
            db.ArchiveScans.Remove(scan);
            await db.SaveChangesAsync(ct);
            return true;
        }
        if (store is null || scan.ContentType != "application/pdf") return false;

        string? newKey = null;
        int[] keep;
        byte[] copy;
        string sha;
        var pageRows = await db.ArchivePages.AsNoTracking().Where(p => p.ScanId == scan.Id).ToListAsync(ct);
        try
        {
            keep = remaining.SelectMany(d => Enumerable.Range(d.FirstPage, d.LastPage - d.FirstPage + 1)).Distinct().Order().ToArray();
            await using var source = await store.OpenAsync(scan.StorageKey, ct);
            if (source is null) return false;
            using var memory = new MemoryStream();
            await source.CopyToAsync(memory, ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(MinimumLimit.TotalSeconds, keep.Length * Math.Max(1, options.RenderPageTimeoutSeconds))));
            var expect = scan.ContentPages.Concat(pageRows.Where(p => p.Letters > 0).Select(p => p.Number)).ToHashSet();
            copy = await ArchiveRender.PictureCopyAsync(memory.ToArray(), keep.Select(n => new RenderPage(n, expect.Contains(n))).ToList(), options, limit.Token);
            sha = Convert.ToHexString(SHA256.HashData(copy)).ToLowerInvariant();
            if (await db.ArchiveScans.AnyAsync(s => s.Sha256 == sha && s.Id != scan.Id, ct)) return false;
            newKey = $"archive-scans/{clock.GetUtcNow():yyyy-MM}/{sha}-{Guid.NewGuid():N}.pdf";
            await store.SaveAsync(newKey, new MemoryStream(copy), ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or UnauthorizedAccessException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Nothing was changed yet: the pages stay, and the caller makes it an open task.
            if (newKey is not null) { try { await store.DeleteAsync(newKey, CancellationToken.None); } catch (Exception) { /* a file nobody refers to */ } }
            return false;
        }

        var number = keep.Select((old, i) => (old, @new: i + 1)).ToDictionary(x => x.old, x => x.@new);
        foreach (var d in remove)
        {
            AuditRedaction.Mark(d);
            db.ArchiveDocuments.Remove(d);
        }
        // Pages that a person decided not to keep are gone from the new file as well.
        foreach (var d in await db.ArchiveDocuments.Where(d => d.ScanId == scan.Id && d.Status == DocumentStatus.Discarded && !removeIds.Contains(d.Id)).ToListAsync(ct))
        {
            AuditRedaction.Mark(d);
            db.ArchiveDocuments.Remove(d);
        }
        foreach (var d in remaining) (d.FirstPage, d.LastPage) = (number[d.FirstPage], number[d.LastPage]);
        // The recognised text of undecided documents moves with its pages; the numbers are unique, so the rows are made again.
        if (pageRows.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            await db.ArchivePages.Where(p => p.ScanId == scan.Id).ExecuteDeleteAsync(ct);
            foreach (var p in pageRows.Where(p => number.ContainsKey(p.Number)))
                db.ArchivePages.Add(new ArchivePage { ScanId = scan.Id, Number = number[p.Number], Text = p.Text, Letters = p.Letters });
        }
        ArchiveFiles.Queue(db, scan.StorageKey, clock);
        // Not marked: the audit entry keeps the hash of the file before and after.
        scan.ContentPages = scan.ContentPages.Where(number.ContainsKey).Select(n => number[n]).ToList();
        (scan.Sha256, scan.Size, scan.PageCount, scan.StorageKey, scan.ReducedAt) = (sha, copy.Length, keep.Length, newKey, clock.GetUtcNow());
        await db.SaveChangesAsync(ct);
        return true;
    }
}
