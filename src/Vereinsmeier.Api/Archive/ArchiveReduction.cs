using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Archive;

/// <summary>
/// Removes the pages of documents from a stored scan: a new file is made without them, the upload is replaced (new hash, new key)
/// and the page numbers of the documents that stay are moved up. Used when the person of a document was anonymised.
/// The caller holds the archive lock and the transaction, saves, and deletes the returned old file after the commit.
/// </summary>
public static class ArchiveReduction
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    /// <summary>The scan after the pages of <paramref name="remove"/> are gone; false if that is not possible now (nothing changed).</summary>
    /// <returns>The key of the old file when the file was replaced.</returns>
    public static async Task<(bool Done, string? OldKey)> RemoveAsync(VereinsDb db, IFileStore? store, ArchiveScan scan, IReadOnlyCollection<ArchiveDocument> remove, TimeProvider clock, CancellationToken ct)
    {
        var all = await db.ArchiveDocuments.Where(d => d.ScanId == scan.Id && d.Status != DocumentStatus.Discarded).OrderBy(d => d.FirstPage).ToListAsync(ct);
        var removeIds = remove.Select(d => d.Id).ToHashSet();
        var remaining = all.Where(d => !removeIds.Contains(d.Id)).ToList();

        if (remaining.Count == 0)
        {
            // Nothing of the file is needed any more.
            var key = scan.StorageKey;
            foreach (var d in await db.ArchiveDocuments.Where(d => d.ScanId == scan.Id).ToListAsync(ct))
            {
                AuditRedaction.Mark(d);
                db.ArchiveDocuments.Remove(d);
            }
            AuditRedaction.Mark(scan);
            db.ArchiveScans.Remove(scan);
            await db.SaveChangesAsync(ct);
            return (true, key);
        }
        if (store is null || scan.ContentType != "application/pdf") return (false, null);

        string? newKey = null;
        int[] keep;
        byte[] reduced;
        string sha;
        try
        {
            keep = remaining.SelectMany(d => Enumerable.Range(d.FirstPage, d.LastPage - d.FirstPage + 1)).Distinct().Order().ToArray();
            await using var source = await store.OpenAsync(scan.StorageKey, ct);
            if (source is null) return (false, null);
            using var memory = new MemoryStream();
            await source.CopyToAsync(memory, ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit);
            reduced = await ArchivePdf.KeepPagesAsync(memory.ToArray(), keep, limit.Token);
            sha = Convert.ToHexString(SHA256.HashData(reduced)).ToLowerInvariant();
            if (await db.ArchiveScans.AnyAsync(s => s.Sha256 == sha && s.Id != scan.Id, ct)) return (false, null);
            newKey = $"archive-scans/{clock.GetUtcNow():yyyy-MM}/{sha}-{Guid.NewGuid():N}.pdf";
            await store.SaveAsync(newKey, new MemoryStream(reduced), ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Nothing was changed yet: the pages stay, and the caller makes it an open task.
            if (newKey is not null) await store.DeleteAsync(newKey, CancellationToken.None);
            return (false, null);
        }

        var number = keep.Select((old, i) => (old, @new: i + 1)).ToDictionary(x => x.old, x => x.@new);
        foreach (var d in remove)
        {
            AuditRedaction.Mark(d);
            db.ArchiveDocuments.Remove(d);
        }
        // Pages that a person decided not to keep are gone from the new file as well.
        foreach (var d in await db.ArchiveDocuments.Where(d => d.ScanId == scan.Id && d.Status == DocumentStatus.Discarded).ToListAsync(ct))
        {
            AuditRedaction.Mark(d);
            db.ArchiveDocuments.Remove(d);
        }
        foreach (var d in remaining) (d.FirstPage, d.LastPage) = (number[d.FirstPage], number[d.LastPage]);
        // The recognised text of undecided documents moves with its pages; the numbers are unique, so the rows are made again.
        var pages = await db.ArchivePages.Where(p => p.ScanId == scan.Id).ToListAsync(ct);
        if (pages.Count > 0)
        {
            db.ArchivePages.RemoveRange(pages);
            await db.SaveChangesAsync(ct);
            foreach (var p in pages.Where(p => number.ContainsKey(p.Number)))
                db.ArchivePages.Add(new ArchivePage { ScanId = scan.Id, Number = number[p.Number], Text = p.Text, Letters = p.Letters });
        }
        var oldKey = scan.StorageKey;
        (scan.Sha256, scan.Size, scan.PageCount, scan.StorageKey, scan.ReducedAt) = (sha, reduced.Length, keep.Length, newKey, clock.GetUtcNow());
        await db.SaveChangesAsync(ct);
        return (true, oldKey);
    }
}
