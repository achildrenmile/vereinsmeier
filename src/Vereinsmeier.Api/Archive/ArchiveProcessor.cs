using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Api.Archive;

/// <summary>A scan that cannot be read, with the reason as one of <see cref="ScanFailure"/>.</summary>
public sealed class ScanException(string code) : Exception(code)
{
    public string Code { get; } = code;
    /// <summary>Reading it again would end the same way.</summary>
    public bool Permanent => Code is ScanFailure.TooManyPages or ScanFailure.BatchTooLarge;
}

/// <summary>
/// Reads and classifies one scan at a time (UC-T-06). A scan is claimed with one statement, so two workers never take the
/// same one; a claim that is not finished within the timeout (restart, crash) is taken back; a scan that fails three times is
/// marked as failed and waits for a person. The recognised text goes to the database only, never to the log.
/// </summary>
public sealed class ArchiveProcessor(VereinsDb db, IFileStore store, IReceiptOcr ocr, TimeProvider clock, IOptions<ClubOptions> club,
    ILogger<ArchiveProcessor> log)
{
    private ArchiveOptions Options => club.Value.Archive;

    /// <summary>Takes back abandoned claims, then processes the next waiting scan. False if there was none.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken ct = default)
    {
        await RecoverAsync(ct);
        if (await ClaimAsync(ct) is not { } claim) return false;
        await ProcessAsync(claim.Id, claim.Token, ct);
        return true;
    }

    public async Task RecoverAsync(CancellationToken ct = default)
    {
        var cutoff = clock.GetUtcNow().AddMinutes(-Math.Max(1, Options.ClaimTimeoutMinutes));
        var max = Math.Max(1, Options.MaxAttempts);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE archive_scans SET
              status = CASE WHEN attempts >= {max} THEN 'Failed' ELSE 'Queued' END,
              failure = CASE WHEN attempts >= {max} THEN {ScanFailure.Aborted} ELSE failure END,
              claim_token = NULL, claimed_at = NULL
            WHERE status = 'Processing' AND claimed_at < {cutoff}
            """, ct);
    }

    private async Task<(Guid Id, Guid Token)?> ClaimAsync(CancellationToken ct)
    {
        var token = Guid.NewGuid();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = new NpgsqlCommand("""
                UPDATE archive_scans SET status = 'Processing', claimed_at = @now, claim_token = @token, attempts = attempts + 1
                WHERE id = (SELECT id FROM archive_scans WHERE status = 'Queued' ORDER BY uploaded_at, id FOR UPDATE SKIP LOCKED LIMIT 1)
                RETURNING id
                """, (NpgsqlConnection)db.Database.GetDbConnection());
            cmd.Parameters.AddWithValue("now", clock.GetUtcNow());
            cmd.Parameters.AddWithValue("token", token);
            return await cmd.ExecuteScalarAsync(ct) is Guid id ? (id, token) : null;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task ProcessAsync(Guid id, Guid token, CancellationToken ct)
    {
        var scan = await db.ArchiveScans.AsNoTracking().FirstAsync(s => s.Id == id, ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, Options.ScanTimeoutMinutes)));
        try
        {
            var pages = await ReadPagesAsync(scan, deadline.Token);
            await CompleteAsync(id, token, pages, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown: the claim runs out by itself and the scan is taken up again, without counting this try as lost work.
            throw;
        }
        catch (OperationCanceledException)
        {
            await FailAsync(id, token, ScanFailure.Timeout, false, ct);
        }
        catch (ScanException ex)
        {
            await FailAsync(id, token, ex.Code, ex.Permanent, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Type of the error only: messages of libraries can quote the content of the file.
            log.LogWarning("Archive scan {Scan} could not be read: {Error}", id, ex.GetType().Name);
            await FailAsync(id, token, ScanFailure.Unreadable, false, ct);
        }
    }

    private async Task<List<PageText>> ReadPagesAsync(ArchiveScan scan, CancellationToken ct)
    {
        var o = Options;
        byte[] content;
        await using (var stream = await store.OpenAsync(scan.StorageKey, ct) ?? throw new ScanException(ScanFailure.Unreadable))
        {
            if (stream.Length > o.MaxFileBytes) throw new ScanException(ScanFailure.Unreadable);
            using var ms = new MemoryStream((int)stream.Length);
            await stream.CopyToAsync(ms, ct);
            content = ms.ToArray();
        }
        // The stored file is never trusted: type and hash are checked again.
        var type = ReceiptFiles.Type(content);
        if (type is not ("image/jpeg" or "image/png" or "application/pdf")
            || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant() != scan.Sha256)
            throw new ScanException(ScanFailure.Unreadable);

        if (type != "application/pdf") return [new(1, await OcrAsync(content, type, ct) ?? "", true)];

        var count = (await ArchivePdf.ReadAsync(content, 0, o.MaxPixels, ct)).PageCount;
        if (count <= 0) throw new ScanException(ScanFailure.Unreadable);
        if (count > o.MaxPagesPerScan) throw new ScanException(ScanFailure.TooManyPages);
        var others = await db.ArchiveScans.Where(s => s.BatchId == scan.BatchId && s.Id != scan.Id && s.Status == ScanStatus.Done).SumAsync(s => (int?)s.PageCount, ct) ?? 0;
        if (others + count > o.MaxPagesPerBatch) throw new ScanException(ScanFailure.BatchTooLarge);

        var pages = new List<PageText>(count);
        var sizes = new List<(double, double)>();
        var picture = new List<bool>();
        for (var n = 1; n <= count; n++)
        {
            var page = await ArchivePdf.ReadAsync(content, n, o.MaxPixels, ct);
            var text = page.Text;
            if (text is null && page.Image is { } image && ReceiptFiles.Type(image) is "image/jpeg" or "image/png")
                text = await OcrAsync(image, ReceiptFiles.Type(image)!, ct);
            sizes.Add((page.Wide, page.High));
            picture.Add(page.Text is null && page.Image is not null);
            pages.Add(new(n, text ?? "", page.Text is not null || page.Image is not null));
        }
        return await CheckedAsync(content, pages, sizes, picture, ct);
    }

    /// <summary>
    /// The second reader: the renderer that later cuts the file. Pages are numbered by one source only, so the page count and the size of every
    /// page must be the same for both, otherwise no fingerprints are kept and nothing is ever cut from this file. For each page the fingerprint
    /// is made, and "has content" comes from the drawn picture: a picture that is drawn white (the back of a sheet) is no content, text the
    /// renderer does not draw still is.
    /// </summary>
    private async Task<List<PageText>> CheckedAsync(byte[] content, List<PageText> pages, List<(double, double)> sizes, List<bool> picture, CancellationToken ct)
    {
        var o = Options;
        try
        {
            var seen = await ArchiveRender.SizesAsync(content, pages.Count, o, ct);
            for (var i = 0; i < seen.Count; i++)
                if (!SameSize(seen[i], sizes[i])) throw new InvalidDataException("The readers disagree about the size of page " + (i + 1));
            var probes = await ArchiveRender.ProbeAsync(content, pages.Count, o, ct);
            return pages.Select((p, i) => p with
            {
                Fingerprint = probes[i].Fingerprint,
                // A picture drawn white has nothing on it, whatever the text recognition made of its noise.
                HadContent = picture[i] ? !probes[i].Blank : p.Letters > 0 || p.HadContent,
            }).ToList();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Reading goes on, but the file is not cut later: nothing says that both readers see the same pages.
            log.LogWarning("Archive scan: the pages could not be checked with the renderer: {Error}", ex.GetType().Name);
            return pages;
        }
    }

    private static bool SameSize((double Wide, double High) a, (double Wide, double High) b) =>
        Math.Abs(Math.Min(a.Wide, a.High) - Math.Min(b.Wide, b.High)) <= 1.5 && Math.Abs(Math.Max(a.Wide, a.High) - Math.Max(b.Wide, b.High)) <= 1.5;

    private async Task<string?> OcrAsync(byte[] image, string type, CancellationToken ct) =>
        await ocr.ReadTextAsync(new IncomingFile("scan" + ReceiptFiles.Extension(type), type, image), ct);

    private async Task CompleteAsync(Guid id, Guid token, List<PageText> pages, CancellationToken ct)
    {
        var o = Options;
        var today = ClubTime.Today(clock);
        var members = await db.Members.AsNoTracking().Where(m => m.AnonymisedAt == null).Select(m => new { m.Id, m.FirstName, m.LastName }).ToListAsync(ct);
        var people = members.Select(m => (m.Id, m.FirstName, m.LastName)).ToList();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var scan = await LockClaimedAsync(id, token, ct);
        if (scan is null) return; // taken back and given to another run: its result counts, this one does not
        scan.PageCount = pages.Count;
        scan.Status = ScanStatus.Done;
        scan.ClaimToken = null;
        scan.ClaimedAt = null;
        scan.Failure = null;
        scan.ProcessedAt = clock.GetUtcNow();
        scan.ContentPages = pages.Where(p => p.HadContent).Select(p => p.Number).ToList();
        scan.PageFingerprints = pages.All(p => p.Fingerprint is not null) ? pages.Select(p => p.Fingerprint!).ToList() : [];
        foreach (var p in pages) db.ArchivePages.Add(new() { ScanId = id, Number = p.Number, Text = p.Text, Letters = p.Letters });

        var ranges = ArchiveRules.Split(pages);
        if (ranges.Count == 0) ranges.Add((1, pages.Count));
        foreach (var (first, last) in ranges)
        {
            var doc = new ArchiveDocument { ScanId = id, FirstPage = first, LastPage = last, CreatedAt = clock.GetUtcNow() };
            ArchiveSuggestion.Apply(doc, pages.Where(p => p.Number >= first && p.Number <= last), people, o, today);
            db.ArchiveDocuments.Add(doc);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(CancellationToken.None);
    }

    private async Task FailAsync(Guid id, Guid token, string code, bool permanent, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var scan = await LockClaimedAsync(id, token, ct);
        if (scan is null) return;
        scan.ClaimToken = null;
        scan.ClaimedAt = null;
        scan.Failure = code;
        scan.Status = permanent || scan.Attempts >= Math.Max(1, Options.MaxAttempts) ? ScanStatus.Failed : ScanStatus.Queued;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(CancellationToken.None);
    }

    /// <summary>The scan, locked, if this run still holds the claim.</summary>
    private async Task<ArchiveScan?> LockClaimedAsync(Guid id, Guid token, CancellationToken ct)
    {
        var scan = (await db.ArchiveScans.FromSql($"SELECT * FROM archive_scans WHERE id = {id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault();
        if (scan is null) return null;
        await db.Entry(scan).ReloadAsync(ct);
        return scan.Status == ScanStatus.Processing && scan.ClaimToken == token ? scan : null;
    }
}

/// <summary>Sets the suggestion of a document from the text of its pages.</summary>
public static class ArchiveSuggestion
{
    public static void Apply(ArchiveDocument doc, IEnumerable<PageText> pages, IReadOnlyCollection<(Guid Id, string First, string Last)> members,
        ArchiveOptions options, DateOnly today)
    {
        var list = pages.ToList();
        var c = ArchiveRules.Classify(list, today, options);
        doc.SuggestedType = c.Type;
        doc.SuggestedDate = c.Date;
        doc.SuggestedTitle = c.Title;
        doc.Reasons = string.Join(", ", c.Reasons);
        doc.UnclearReason = c.Unclear;
        doc.SuggestedPersonIds = ArchiveRules.FindPersons(string.Join('\n', list.Select(p => p.Text)), members);
        doc.Status = c.Unclear is null ? DocumentStatus.Suggested : DocumentStatus.Question;
    }
}

/// <summary>Runs the processor in the worker role. A restart takes up whatever was left (the claims run out).</summary>
public sealed class ArchiveWorker(IServiceScopeFactory scopes, IOptions<ClubOptions> club, ILogger<ArchiveWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var more = false;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                more = await scope.ServiceProvider.GetRequiredService<ArchiveProcessor>().ProcessNextAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Database away or similar: wait and try again; the loop never ends because of one error.
                log.LogWarning("Archive worker: {Error}", LogText.Describe(ex));
            }
            if (more) continue;
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, club.Value.Archive.PollSeconds)), stop); }
            catch (OperationCanceledException) { return; }
        }
    }
}
