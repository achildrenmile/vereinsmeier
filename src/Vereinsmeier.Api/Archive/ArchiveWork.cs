using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Archive;

/// <summary>The pages of a stored scan as the renderer drew them, for the hash the scan had then.</summary>
public sealed record RenderedScan(string Sha256, Dictionary<int, RenderedPage> Pages, long Limit);

/// <summary>
/// Work around the transaction of one context. Drawing pages takes seconds, so it happens before the transaction and before any lock:
/// <see cref="PrepareAsync"/> draws every page of the given scans (checking the hash of the stored file), and under the lock
/// <see cref="ArchiveReduction"/> only checks that nothing changed meanwhile and puts the pictures together. A new file written there
/// is remembered, and <see cref="FinishAsync"/> forgets it again when the transaction did not commit.
/// </summary>
public sealed class ArchiveWork
{
    private static readonly ConditionalWeakTable<VereinsDb, ArchiveWork> Table = new();
    public static ArchiveWork For(VereinsDb db) => Table.GetValue(db, _ => new ArchiveWork());

    public Dictionary<Guid, RenderedScan> Scans { get; } = [];
    public List<string> NewKeys { get; } = [];

    public static async Task PrepareAsync(VereinsDb db, IFileStore? store, ArchiveOptions options, ILogger? log, IEnumerable<Guid> scanIds, CancellationToken ct)
    {
        var work = For(db);
        if (store is null) return;
        foreach (var id in scanIds.Distinct())
        {
            if (work.Scans.ContainsKey(id)) continue;
            var scan = await db.ArchiveScans.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
            if (scan is not { ContentType: "application/pdf", Status: ScanStatus.Done } || scan.PageCount < 1) continue;
            try
            {
                await using var source = await store.OpenAsync(scan.StorageKey, ct);
                if (source is null) continue;
                using var memory = new MemoryStream();
                await source.CopyToAsync(memory, ct);
                var bytes = memory.ToArray();
                // The stored file is never trusted: it has to be the file that was read.
                if (Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != scan.Sha256) { log?.LogWarning("Archive scan {Scan}: the stored file differs from the one that was read", id); continue; }
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(120, scan.PageCount * ArchiveRender.Steps * Math.Max(1, options.RenderPageTimeoutSeconds))));
                // Long colour scans do not fit in one copy at the best quality: the pictures get smaller step by step, down to the last
                // step (still readable), until all of them fit. Which pages stay is only known later; there the limit counts again.
                List<RenderedPage> pages = [];
                for (var step = 0; step < ArchiveRender.Steps; step++)
                {
                    pages = await ArchiveRender.RenderAsync(bytes, Enumerable.Range(1, scan.PageCount), options, limit.Token, step);
                    if (pages.Sum(p => (long)p.Jpeg.Length) <= ArchiveRender.Limit(options)) break;
                }
                work.Scans[id] = new(scan.Sha256, pages.ToDictionary(p => p.Number), ArchiveRender.Limit(options));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                log?.LogWarning("Archive scan {Scan} could not be drawn: {Error}", id, ex.GetType().Name);
            }
        }
    }

    /// <summary>Call after the transaction, committed or not: a new file of a failed transaction is deleted, or queued if that fails.</summary>
    public static async Task FinishAsync(VereinsDb db, IFileStore? store, TimeProvider clock, ILogger? log, bool committed)
    {
        var work = For(db);
        var keys = work.NewKeys.ToList();
        work.Scans.Clear();
        work.NewKeys.Clear();
        if (committed || store is null) return;
        foreach (var key in keys) await ArchiveFiles.ForgetAsync(db, store, clock, log, key);
    }
}
