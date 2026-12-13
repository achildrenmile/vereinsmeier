using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Api.Archive;

public sealed record BatchInput(string? Name);
public sealed record SplitInput(int Page);
public sealed record ArchiveRef(Guid Id, string Label);

public sealed record ScanDto(Guid Id, Guid BatchId, string FileName, string ContentType, long Size, int PageCount, string Status, string? Failure,
    string? FailureText, int Attempts, DateTimeOffset UploadedAt, string UploadedBy, string Sha256, string? NotCuttable = null, bool CanReread = false);

public sealed record DocumentDto(Guid Id, Guid ScanId, Guid BatchId, string ScanName, int FirstPage, int LastPage, string Status,
    string SuggestedType, DateOnly? SuggestedDate, string? SuggestedTitle, string[] Reasons, List<ArchiveRef> SuggestedPersons, string? Unclear,
    string? UnclearText, string? Type, DateOnly? Date, string? Title, List<ArchiveRef> Persons, DateTimeOffset? FiledAt, string? FiledBy,
    DateOnly? RetainUntil, bool RetentionDue, Guid? ResolutionId, string? ResolutionLabel, Guid? ReceiptId, string ScanSha256, int OtherDocuments, bool RemovalPending);

public sealed record BatchDto(Guid Id, string Name, DateTimeOffset CreatedAt, string CreatedBy, int Scans, int Waiting, int Failed, int Questions, int ToConfirm, int Filed, int WaitingTooLong);

public sealed record ArchiveOverview(List<BatchDto> Batches, int Questions, int Due, ArchiveLimits Limits, int RemovalsOpen, int OpenReminderDays, string? RenderProblem);
public sealed record ArchiveLimits(long MaxFileBytes, int MaxPagesPerScan, int MaxScansPerBatch, int MaxPagesPerBatch, bool TextRecognition);

/// <summary>UC-T-06: the paper archive. Everything is for the Präsidium: applications and letters hold personal data of third parties.</summary>
public static class ArchiveEndpoints
{
    public static IServiceCollection AddArchive(this IServiceCollection services, bool runWorker)
    {
        services.AddScoped<ArchiveService>().AddScoped<ArchiveProcessor>().AddScoped<ArchiveQueries>();
        services.AddScoped<IDailyMemberJob, ArchiveRetentionJob>();
        if (runWorker) services.AddHostedService<ArchiveWorker>();
        return services;
    }

    public static RouteGroupBuilder MapArchive(this RouteGroupBuilder api)
    {
        var a = api.MapGroup("/archive").RequireAuthorization(Policies.Praesidium);
        a.MapGet("/", (ArchiveQueries q, CancellationToken ct) => q.OverviewAsync(ct));
        a.MapPost("/batches", async (BatchInput input, ArchiveService s, ArchiveQueries q, CancellationToken ct) =>
            Results.Created("", (await q.BatchesAsync(await s.CreateBatchAsync(input.Name, ct), ct))));
        a.MapGet("/batches/{id:guid}", async (Guid id, ArchiveQueries q, CancellationToken ct) => await q.BatchAsync(id, ct) is { } b ? Results.Ok(b) : Results.NotFound());
        a.MapDelete("/batches/{id:guid}", (Guid id, ArchiveService s, CancellationToken ct) => Done(s.DeleteBatchAsync(id, ct)));
        a.MapPost("/batches/{id:guid}/scans", async (Guid id, IFormFile file, ArchiveService s, IOptions<ClubOptions> club, CancellationToken ct) =>
        {
            var max = club.Value.Archive.MaxFileBytes;
            if (file.Length > max || file.Length > ArchiveOptions.HardMaxFileBytes) throw new DomainException($"Die Datei ist größer als {max / (1024 * 1024)} MB.");
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            return await s.UploadAsync(id, file.FileName, ms.ToArray(), ct);
        }).DisableAntiforgery().WithMetadata(RequestLimits.File(ArchiveOptions.HardMaxFileBytes))
          .WithFormOptions(multipartBodyLengthLimit: ArchiveOptions.HardMaxFileBytes + 64 * 1024);

        a.MapGet("/scans/{id:guid}/file", async (Guid id, VereinsDb db, IFileStore store, CancellationToken ct) =>
            await db.ArchiveScans.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) is { } scan
                ? await ReceiptFiles.ServeAsync(new Receipt { StorageKey = scan.StorageKey, OriginalFileName = scan.FileName }, store, ct) : Results.NotFound());
        a.MapPost("/scans/{id:guid}/retry", (Guid id, ArchiveService s, CancellationToken ct) => Done(s.RetryAsync(id, ct)));
        a.MapPost("/scans/{id:guid}/reread", (Guid id, ArchiveService s, CancellationToken ct) => Done(s.RereadAsync(id, ct)));
        a.MapDelete("/scans/{id:guid}", (Guid id, bool? withDocuments, ArchiveService s, CancellationToken ct) => Done(s.DeleteScanAsync(id, withDocuments == true, ct)));

        a.MapGet("/questions", (ArchiveQueries q, CancellationToken ct) => q.DocumentsAsync(DocumentStatus.Question, null, null, null, ct));
        a.MapGet("/documents", (ArchiveQueries q, DocumentStatus? status, ArchiveType? type, int? year, string? text, CancellationToken ct) =>
            q.DocumentsAsync(status ?? DocumentStatus.Filed, type, year, text, ct));
        a.MapGet("/documents/{id:guid}", async (Guid id, ArchiveQueries q, CancellationToken ct) => await q.DocumentAsync(id, ct) is { } d ? Results.Ok(d) : Results.NotFound());
        a.MapPost("/documents/{id:guid}/split", (Guid id, SplitInput input, ArchiveService s, CancellationToken ct) => Done(s.SplitAsync(id, input.Page, ct)));
        a.MapPost("/documents/{id:guid}/join", (Guid id, ArchiveService s, CancellationToken ct) => Done(s.JoinAsync(id, ct)));
        a.MapPost("/documents/{id:guid}/file", async (Guid id, FileInput input, ArchiveService s, ArchiveQueries q, CancellationToken ct) =>
        {
            await s.FileAsync(id, input, ct);
            return (await q.DocumentAsync(id, ct))!;
        });
        a.MapPost("/documents/{id:guid}/discard", (Guid id, ArchiveService s, CancellationToken ct) => Done(s.DiscardAsync(id, ct)));
        a.MapDelete("/documents/{id:guid}", (Guid id, ArchiveService s, CancellationToken ct) => Done(s.DeleteDocumentAsync(id, ct)));
        // The open task after an anonymisation: remove the pages of the person from the stored scans.
        a.MapPost("/removals/retry", async (VereinsDb db, IFileStore store, TimeProvider clock, IOptions<ClubOptions> club, ILogger<ArchiveService> log, CancellationToken ct) =>
        {
            var done = await ArchivePersonalData.RetryPendingAsync(db, store, clock, club.Value.Archive, log, ct);
            return new { done, open = await ArchivePersonalData.OpenTasksAsync(db, club.Value.Archive, ct) };
        });
        return api;
    }

    private static async Task<IResult> Done(Task work)
    {
        await work;
        return Results.NoContent();
    }
}

/// <summary>Reads only; the recognised text is never part of an answer.</summary>
public sealed class ArchiveQueries(VereinsDb db, IOptions<ClubOptions> club, IOptions<ReceiptOcrOptions> ocr, TimeProvider clock)
{
    public async Task<ArchiveOverview> OverviewAsync(CancellationToken ct)
    {
        var scans = await db.ArchiveScans.AsNoTracking().Select(s => new { s.Id, s.BatchId, s.Status }).ToListAsync(ct);
        var docs = await db.ArchiveDocuments.AsNoTracking().Select(d => new { d.ScanId, d.Status, d.CreatedAt }).ToListAsync(ct);
        var byScan = scans.ToDictionary(s => s.Id, s => s.BatchId);
        var batches = await db.ArchiveBatches.AsNoTracking().OrderByDescending(b => b.CreatedAt).ToListAsync(ct);
        var today = ClubTime.Today(clock);
        var o = club.Value.Archive;
        var late = ClubTime.StartOfDay(today.AddDays(-Math.Max(1, o.OpenReminderDays)));
        return new(batches.Select(b =>
        {
            var mine = scans.Where(s => s.BatchId == b.Id).ToList();
            var its = docs.Where(d => byScan[d.ScanId] == b.Id).ToList();
            return new BatchDto(b.Id, b.Name, b.CreatedAt, b.CreatedBy, mine.Count, mine.Count(s => s.Status is ScanStatus.Queued or ScanStatus.Processing),
                mine.Count(s => s.Status == ScanStatus.Failed), its.Count(d => d.Status == DocumentStatus.Question), its.Count(d => d.Status == DocumentStatus.Suggested),
                its.Count(d => d.Status == DocumentStatus.Filed), its.Count(d => d.Status is DocumentStatus.Question or DocumentStatus.Suggested && d.CreatedAt < late));
        }).ToList(), docs.Count(d => d.Status == DocumentStatus.Question),
            await db.ArchiveDocuments.CountAsync(d => d.Status == DocumentStatus.Filed && d.RetainUntil != null && d.RetainUntil <= today, ct),
            new(o.MaxFileBytes, o.MaxPagesPerScan, o.MaxScansPerBatch, o.MaxPagesPerBatch, ocr.Value.Enabled),
            await ArchivePersonalData.OpenTasksAsync(db, o, ct), Math.Max(1, o.OpenReminderDays), ArchiveRender.Problem(o));
    }

    public async Task<BatchDto> BatchesAsync(ArchiveBatch b, CancellationToken ct) =>
        (await OverviewAsync(ct)).Batches.First(x => x.Id == b.Id);

    public async Task<object?> BatchAsync(Guid id, CancellationToken ct)
    {
        if (!await db.ArchiveBatches.AnyAsync(b => b.Id == id, ct)) return null;
        var scans = await db.ArchiveScans.AsNoTracking().Where(s => s.BatchId == id).OrderBy(s => s.UploadedAt).ToListAsync(ct);
        var ids = scans.Select(s => s.Id).ToList();
        var docs = await db.ArchiveDocuments.AsNoTracking().Where(d => ids.Contains(d.ScanId)).OrderBy(d => d.ScanId).ThenBy(d => d.FirstPage).ToListAsync(ct);
        return new
        {
            scans = scans.Select(s => new ScanDto(s.Id, s.BatchId, s.FileName, s.ContentType, s.Size, s.PageCount, s.Status.ToString(), s.Failure, s.Failure is null ? null : ScanFailure.Text(s.Failure),
                s.Attempts, s.UploadedAt, s.UploadedBy, s.Sha256, NotCuttable(s), CanReread(s, docs))),
            documents = await DescribeAsync(docs, scans, ct),
        };
    }

    /// <summary>
    /// Said right after reading: pages of this file cannot be taken out later (a person's data, a discarded page), because the two readers did not
    /// agree about the pages or the renderer was not there. Better to know now than when it matters.
    /// </summary>
    private string? NotCuttable(ArchiveScan s)
    {
        if (s.Status != ScanStatus.Done || s.ContentType != "application/pdf" || s.PageFingerprints.Count == s.PageCount) return null;
        var why = ArchiveRender.Problem(club.Value.Archive) is { } problem ? problem : "Die zwei Leseprogramme sind sich über die Seiten dieser Datei nicht einig.";
        return "Einzelne Seiten lassen sich aus dieser Datei später nicht entfernen. " + why + " Bitte neu scannen oder neu einlesen.";
    }

    private static bool CanReread(ArchiveScan s, List<ArchiveDocument> docs) =>
        s.Status == ScanStatus.Done && s.ContentType == "application/pdf" && s.PageFingerprints.Count != s.PageCount
        && !docs.Any(d => d.ScanId == s.Id && (d.Status is DocumentStatus.Filed or DocumentStatus.Discarded || d.RemovalPending));

    public async Task<List<DocumentDto>> DocumentsAsync(DocumentStatus status, ArchiveType? type, int? year, string? text, CancellationToken ct)
    {
        var query = db.ArchiveDocuments.AsNoTracking().Where(d => d.Status == status);
        if (type is { } t) query = status == DocumentStatus.Filed ? query.Where(d => d.Type == t) : query.Where(d => d.SuggestedType == t);
        if (year is { } y)
        {
            InputRules.RequireYear(y);
            query = query.Where(d => d.Date != null && d.Date.Value.Year == y);
        }
        if (!string.IsNullOrWhiteSpace(text))
        {
            var pattern = "%" + text.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(d => d.Title != null && EF.Functions.ILike(d.Title, pattern, "\\"));
        }
        var docs = await query.OrderBy(d => d.CreatedAt).ThenBy(d => d.ScanId).ThenBy(d => d.FirstPage).Take(500).ToListAsync(ct);
        var scanIds = docs.Select(d => d.ScanId).Distinct().ToList();
        var scans = await db.ArchiveScans.AsNoTracking().Where(s => scanIds.Contains(s.Id)).ToListAsync(ct);
        return await DescribeAsync(docs, scans, ct);
    }

    public async Task<DocumentDto?> DocumentAsync(Guid id, CancellationToken ct)
    {
        var doc = await db.ArchiveDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (doc is null) return null;
        var scans = await db.ArchiveScans.AsNoTracking().Where(s => s.Id == doc.ScanId).ToListAsync(ct);
        return (await DescribeAsync([doc], scans, ct))[0];
    }

    private async Task<List<DocumentDto>> DescribeAsync(IReadOnlyCollection<ArchiveDocument> docs, IReadOnlyCollection<ArchiveScan> scans, CancellationToken ct)
    {
        var personIds = docs.SelectMany(d => d.PersonIds.Concat(d.SuggestedPersonIds)).Distinct().ToList();
        var names = personIds.Count == 0 ? [] : await db.Members.AsNoTracking().Where(m => personIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, m => m.AnonymisedAt == null ? m.FirstName + " " + m.LastName : RetentionService.AnonymisedName, ct);
        var resolutionIds = docs.Where(d => d.ResolutionId != null).Select(d => d.ResolutionId!.Value).ToList();
        var labels = resolutionIds.Count == 0 ? [] : (await db.Resolutions.AsNoTracking().Where(r => resolutionIds.Contains(r.Id)).ToListAsync(ct)).ToDictionary(r => r.Id, r => r.Label);
        var today = ClubTime.Today(clock);
        var byScan = scans.ToDictionary(s => s.Id);
        // A scan stays as long as one of its documents is kept, so every document shows how many others share its scan.
        var ofScan = (await db.ArchiveDocuments.AsNoTracking().Where(d => byScan.Keys.Contains(d.ScanId) && d.Status != DocumentStatus.Discarded)
            .GroupBy(d => d.ScanId).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct)).ToDictionary(x => x.Key, x => x.N);
        ArchiveRef Ref(Guid id) => new(id, names.GetValueOrDefault(id, RetentionService.AnonymisedName));
        return docs.Select(d =>
        {
            var s = byScan[d.ScanId];
            return new DocumentDto(d.Id, d.ScanId, s.BatchId, s.FileName, d.FirstPage, d.LastPage, d.Status.ToString(), d.SuggestedType.ToString(), d.SuggestedDate,
                d.SuggestedTitle, d.Reasons.Length == 0 ? [] : d.Reasons.Split(", "), d.SuggestedPersonIds.Select(Ref).ToList(), d.UnclearReason, d.UnclearReason is null ? null : Unclear.Text(d.UnclearReason),
                d.Type?.ToString(), d.Date, d.Title, d.PersonIds.Select(Ref).ToList(), d.FiledAt, d.FiledBy, d.RetainUntil, d.Status == DocumentStatus.Filed && d.RetainUntil <= today,
                d.ResolutionId, d.ResolutionId is { } r ? labels.GetValueOrDefault(r) : null, d.ReceiptId, s.Sha256, Math.Max(0, ofScan.GetValueOrDefault(d.ScanId) - 1), d.RemovalPending);
        }).ToList();
    }
}
