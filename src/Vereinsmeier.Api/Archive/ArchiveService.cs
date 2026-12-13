using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Api.Archive;

public sealed record UploadResult(Guid ScanId, bool Duplicate);

/// <param name="Body">Resolutions only: who decided.</param>
/// <param name="OriginalNumber">Resolutions only: the number on the paper, as text ("7/2019"); the register numbers the entry on its own.</param>
/// <param name="Amount">Receipts only.</param>
public sealed record FileInput(ArchiveType? Type, DateOnly? Date, string? Title, List<Guid>? PersonIds, ResolutionBody? Body = null,
    string? OriginalNumber = null, ResolutionOutcome? Outcome = null, decimal? Amount = null, string? Supplier = null, string? Category = null);

/// <summary>Batches, uploads, splitting and filing of the paper archive (UC-T-06). Every decision is a person's.</summary>
public sealed class ArchiveService(VereinsDb db, IFileStore store, TimeProvider clock, ICurrentActor actor, IOptions<ClubOptions> club,
    ILogger<ArchiveService> log)
{
    private ArchiveOptions Options => club.Value.Archive;
    private const int MaxName = 120, MaxTitle = 200, MaxPersons = 20;

    private static DomainException Refused(string message) => new(message);

    public async Task<ArchiveBatch> CreateBatchAsync(string? name, CancellationToken ct = default)
    {
        var clean = ReceiptFiles.Line(name, MaxName) ?? throw Refused("Bitte einen Namen für den Stapel eingeben.");
        var batch = new ArchiveBatch { Name = clean, CreatedAt = clock.GetUtcNow(), CreatedBy = actor.Name };
        db.ArchiveBatches.Add(batch);
        await db.SaveChangesAsync(ct);
        return batch;
    }

    /// <summary>Stores one file as it came, with its hash. The same file is stored once; limits are checked under a lock, so they hold exactly.</summary>
    public async Task<UploadResult> UploadAsync(Guid batchId, string? fileName, byte[] content, CancellationToken ct = default)
    {
        var o = Options;
        if (content.Length == 0 || content.Length > o.MaxFileBytes) throw Refused($"Die Datei ist leer oder größer als {o.MaxFileBytes / (1024 * 1024)} MB.");
        var type = ReceiptFiles.Type(content);
        if (type is not ("image/jpeg" or "image/png" or "application/pdf"))
            throw Refused("Dieser Dateityp wird nicht gelesen. Möglich sind PDF, JPEG und PNG.");
        var hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var name = ReceiptFiles.Name(fileName, type);
        var key = $"archive-scans/{clock.GetUtcNow():yyyy-MM}/{hash}-{Guid.NewGuid():N}{ReceiptFiles.Extension(type)}";

        var written = false;
        try
        {
            return await UploadUnderLockAsync(batchId, content, hash, name, type, key, () => written = true, ct);
        }
        catch
        {
            // The transaction is over; a file that no scan refers to goes, or is queued.
            if (written) await ArchiveFiles.ForgetAsync(db, store, clock, log, key);
            throw;
        }
    }

    private async Task<UploadResult> UploadUnderLockAsync(Guid batchId, byte[] content, string hash, string name, string type, string key, Action wrote, CancellationToken ct)
    {
        var o = Options;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ArchiveModel.LockAsync(db, ct);
        if (await db.ArchiveScans.AsNoTracking().FirstOrDefaultAsync(s => s.Sha256 == hash, ct) is { } known) return new(known.Id, true);
        if (!await db.ArchiveBatches.AnyAsync(b => b.Id == batchId, ct)) throw Refused("Stapel nicht gefunden.");
        if (await db.ArchiveScans.CountAsync(s => s.BatchId == batchId, ct) >= o.MaxScansPerBatch)
            throw Refused($"Ein Stapel nimmt höchstens {o.MaxScansPerBatch} Dateien auf. Bitte einen neuen Stapel anlegen.");
        if (await db.ArchiveScans.CountAsync(s => s.Status == ScanStatus.Queued || s.Status == ScanStatus.Processing, ct) >= o.MaxOpenScans)
            throw Refused("Es warten schon viele Dateien auf das Lesen. Bitte später noch einmal versuchen.");

        var scan = new ArchiveScan
        {
            BatchId = batchId, Sha256 = hash, FileName = name, ContentType = type, Size = content.Length, StorageKey = key,
            UploadedAt = clock.GetUtcNow(), UploadedBy = actor.Name,
        };
        wrote();
        await store.SaveAsync(key, new MemoryStream(content), ct);
        db.ArchiveScans.Add(scan);
        await db.SaveChangesAsync(ct);
        // Not cancellable: afterwards nobody knows whether the scan exists, so the file stays in any case.
        await tx.CommitAsync(CancellationToken.None);
        return new(scan.Id, false);
    }

    public async Task RetryAsync(Guid scanId, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var scan = await db.ArchiveScans.FirstOrDefaultAsync(s => s.Id == scanId, ct) ?? throw Refused("Datei nicht gefunden.");
        if (scan.Status != ScanStatus.Failed) throw Refused("Nur Dateien, die nicht gelesen werden konnten, lassen sich noch einmal versuchen.");
        scan.Status = ScanStatus.Queued;
        scan.Attempts = 0;
        scan.Failure = null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(CancellationToken.None);
    }

    /// <summary>
    /// Reads a file again whose pages cannot be taken out later (see <see cref="ArchiveQueries"/>): only while nothing was decided about it.
    /// The suggestions are made again; the stored file is not touched.
    /// </summary>
    public async Task RereadAsync(Guid scanId, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ArchiveModel.LockAsync(db, ct);
        var scan = await db.ArchiveScans.FirstOrDefaultAsync(s => s.Id == scanId, ct) ?? throw Refused("Datei nicht gefunden.");
        if (scan.Status != ScanStatus.Done || scan.ContentType != "application/pdf" || scan.PageFingerprints.Count == scan.PageCount)
            throw Refused("Diese Datei muss nicht neu eingelesen werden.");
        var docs = await db.ArchiveDocuments.Where(d => d.ScanId == scanId).ToListAsync(ct);
        if (docs.Any(d => d.Status is DocumentStatus.Filed or DocumentStatus.Discarded || d.RemovalPending))
            throw Refused("Aus dieser Datei wurde schon entschieden. Bitte die Seiten neu scannen und hochladen.");
        db.ArchiveDocuments.RemoveRange(docs);
        await db.ArchivePages.Where(p => p.ScanId == scanId).ExecuteDeleteAsync(ct);
        (scan.Status, scan.Attempts, scan.Failure, scan.PageCount) = (ScanStatus.Queued, 0, null, 0);
        scan.ContentPages = [];
        scan.PageFingerprints = [];
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(CancellationToken.None);
    }

    /// <summary>Removes a scan nobody filed from: the pending documents, the recognised text and the file.</summary>
    /// <param name="withDocuments">Only for a scan whose pages of an anonymised person could not be removed: the whole file goes with all its documents.</param>
    public async Task DeleteScanAsync(Guid scanId, bool withDocuments = false, CancellationToken ct = default)
    {
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await ArchiveModel.LockAsync(db, ct);
            var scan = await db.ArchiveScans.FirstOrDefaultAsync(s => s.Id == scanId, ct) ?? throw Refused("Datei nicht gefunden.");
            if (scan.Status == ScanStatus.Processing) throw Refused("Die Datei wird gerade gelesen. Bitte gleich noch einmal versuchen.");
            var pending = await db.ArchiveDocuments.AnyAsync(d => d.ScanId == scanId && d.RemovalPending, ct);
            if (await db.ArchiveDocuments.AnyAsync(d => d.ScanId == scanId && d.Status == DocumentStatus.Filed, ct) && !(withDocuments && pending))
                throw Refused("Aus dieser Datei sind schon Unterlagen abgelegt. Das Original bleibt erhalten.");
            await RemoveScanAsync(scan, ct);
            await tx.CommitAsync(CancellationToken.None);
        }
        await ArchiveFiles.DrainAsync(db, store, clock, log, ct: ct);
    }

    public async Task DeleteBatchAsync(Guid batchId, CancellationToken ct = default)
    {
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await ArchiveModel.LockAsync(db, ct);
            var batch = await db.ArchiveBatches.FirstOrDefaultAsync(b => b.Id == batchId, ct) ?? throw Refused("Stapel nicht gefunden.");
            var scans = await db.ArchiveScans.Where(s => s.BatchId == batchId).ToListAsync(ct);
            if (scans.Any(s => s.Status == ScanStatus.Processing)) throw Refused("Eine Datei des Stapels wird gerade gelesen. Bitte gleich noch einmal versuchen.");
            var ids = scans.Select(s => s.Id).ToList();
            if (await db.ArchiveDocuments.AnyAsync(d => ids.Contains(d.ScanId) && d.Status == DocumentStatus.Filed, ct))
                throw Refused("Aus diesem Stapel sind schon Unterlagen abgelegt. Die Originale bleiben erhalten.");
            foreach (var s in scans) await RemoveScanAsync(s, ct);
            db.ArchiveBatches.Remove(batch);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(CancellationToken.None);
        }
        await ArchiveFiles.DrainAsync(db, store, clock, log, ct: ct);
    }

    private async Task RemoveScanAsync(ArchiveScan scan, CancellationToken ct)
    {
        db.ArchiveDocuments.RemoveRange(await db.ArchiveDocuments.Where(d => d.ScanId == scan.Id).ToListAsync(ct));
        await db.ArchivePages.Where(p => p.ScanId == scan.Id).ExecuteDeleteAsync(ct);
        ArchiveFiles.Queue(db, scan.StorageKey, clock);
        AuditRedaction.Mark(scan);
        db.ArchiveScans.Remove(scan);
        await db.SaveChangesAsync(ct);
    }

    // --- Splitting and joining by hand ---

    /// <summary>The document starts a new one at <paramref name="page"/>; both are classified again from the stored text.</summary>
    public async Task SplitAsync(Guid id, int page, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ArchiveModel.LockAsync(db, ct);
        var doc = await OpenAsync(id, ct);
        if (page <= doc.FirstPage || page > doc.LastPage) throw Refused("An dieser Seite lässt sich nicht teilen.");
        var (members, today) = (await MembersAsync(ct), ClubTime.Today(clock));
        var pages = await PagesAsync(doc.ScanId, doc.FirstPage, doc.LastPage, ct);
        var second = new ArchiveDocument { ScanId = doc.ScanId, FirstPage = page, LastPage = doc.LastPage, CreatedAt = clock.GetUtcNow() };
        doc.LastPage = page - 1;
        ArchiveSuggestion.Apply(doc, pages.Where(p => p.Number < page), members, Options, today);
        ArchiveSuggestion.Apply(second, pages.Where(p => p.Number >= page), members, Options, today);
        db.ArchiveDocuments.Add(second);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(CancellationToken.None);
    }

    /// <summary>Joins the document with the next one of the same file.</summary>
    public async Task JoinAsync(Guid id, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ArchiveModel.LockAsync(db, ct);
        var doc = await OpenAsync(id, ct);
        var next = await db.ArchiveDocuments.Where(d => d.ScanId == doc.ScanId && d.FirstPage > doc.LastPage).OrderBy(d => d.FirstPage).FirstOrDefaultAsync(ct)
            ?? throw Refused("Es folgt keine weitere Unterlage in dieser Datei.");
        if (next.Status is not (DocumentStatus.Suggested or DocumentStatus.Question)) throw Refused("Die folgende Unterlage ist schon abgelegt oder verworfen.");
        doc.LastPage = next.LastPage;
        db.ArchiveDocuments.Remove(next);
        ArchiveSuggestion.Apply(doc, await PagesAsync(doc.ScanId, doc.FirstPage, doc.LastPage, ct), await MembersAsync(ct), Options, ClubTime.Today(clock));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(CancellationToken.None);
    }

    // --- Decisions ---

    /// <summary>
    /// A person files the document with the values they confirm; nothing else files anything. Resolutions become entries of
    /// the register with their own numbering, receipts of closed years are filed without bookings.
    /// </summary>
    public async Task<ArchiveDocument> FileAsync(Guid id, FileInput input, CancellationToken ct = default)
    {
        var type = input.Type ?? throw Refused("Bitte die Art der Unterlage wählen.");
        // A number outside the lists would be stored as it is: only the known values count.
        if (!Enum.IsDefined(type) || input.Body is { } b && !Enum.IsDefined(b) || input.Outcome is { } o && !Enum.IsDefined(o)) throw Refused("Ungültige Angabe.");
        var title = ReceiptFiles.Line(input.Title, MaxTitle) ?? throw Refused("Bitte einen Titel eingeben.");
        var today = ClubTime.Today(clock);
        InputRules.RequireDate(input.Date, "Datum");
        if (input.Date is { } d && d > today) throw Refused("Das Datum liegt in der Zukunft.");
        if (type is ArchiveType.Resolution or ArchiveType.Minutes or ArchiveType.Receipt && input.Date is null) throw Refused("Bitte das Datum der Unterlage angeben.");
        var persons = (input.PersonIds ?? []).Distinct().ToList();
        if (persons.Count > MaxPersons) throw Refused($"Bitte höchstens {MaxPersons} Personen verknüpfen.");

        string? copied = null;
        ArchiveDocument doc;
        await PrepareAsync(id, false, type == ArchiveType.Receipt, ct);
        var committed = false;
        try
        {
            doc = await FileUnderLockAsync(id, input, type, title, persons, today, key => copied = key, ct);
            committed = true;
        }
        catch
        {
            // The transaction is over; the copy for the receipts goes, or is queued.
            if (copied is not null) await ArchiveFiles.ForgetAsync(db, store, clock, log, copied);
            throw;
        }
        finally
        {
            await ArchiveWork.FinishAsync(db, store, clock, log, committed);
        }
        await ArchiveFiles.DrainAsync(db, store, clock, log, ct: ct);
        return doc;
    }

    private async Task<ArchiveDocument> FileUnderLockAsync(Guid id, FileInput input, ArchiveType type, string title, List<Guid> persons, DateOnly today, Action<string> copiedTo, CancellationToken ct)
    {
        ArchiveDocument doc;
        string? copied = null;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await ArchiveModel.LockAsync(db, ct);
            if (type == ArchiveType.Receipt) await BookingLock.SharedAsync(db, ct);
            doc = await OpenAsync(id, ct);
            if (persons.Count > 0 && await db.Members.CountAsync(m => persons.Contains(m.Id) && m.AnonymisedAt == null, ct) != persons.Count)
                throw Refused("Unbekannte Person verknüpft.");
            var scan = await db.ArchiveScans.AsNoTracking().FirstAsync(s => s.Id == doc.ScanId, ct);

            switch (type)
            {
                case ArchiveType.Resolution:
                    doc.ResolutionId = (await AddHistoricResolutionAsync(doc, input, title, persons, ct)).Id;
                    break;
                case ArchiveType.Receipt:
                    (doc.ReceiptId, copied) = await AddReceiptAsync(doc, scan, input, ct);
                    copiedTo(copied);
                    break;
            }
            doc.Type = type;
            doc.Date = input.Date;
            doc.Title = title;
            doc.PersonIds = persons;
            doc.Status = DocumentStatus.Filed;
            doc.FiledAt = clock.GetUtcNow();
            doc.FiledBy = actor.Name;
            doc.RetainUntil = ArchiveRules.RetainUntil(type, input.Date, today, Options);
            await db.SaveChangesAsync(ct);
            await CleanUpAsync(doc.ScanId, ct);
            await tx.CommitAsync(CancellationToken.None);
        }
        return doc;
    }

    /// <summary>
    /// The person decides that nothing is filed from these pages. Once every document of the file is decided, the pages that were
    /// discarded are cut out of the stored file for good (a file without a single filed document is removed).
    /// </summary>
    public async Task DiscardAsync(Guid id, CancellationToken ct = default)
    {
        await PrepareAsync(id, true, false, ct);
        var committed = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await ArchiveModel.LockAsync(db, ct);
            var doc = await OpenAsync(id, ct);
            doc.Status = DocumentStatus.Discarded;
            // The day and person of the decision, as for a filed document.
            doc.FiledAt = clock.GetUtcNow();
            doc.FiledBy = actor.Name;
            await db.SaveChangesAsync(ct);
            await CleanUpAsync(doc.ScanId, ct);
            await tx.CommitAsync(CancellationToken.None);
            committed = true;
        }
        finally
        {
            await ArchiveWork.FinishAsync(db, store, clock, log, committed);
        }
        await ArchiveFiles.DrainAsync(db, store, clock, log, ct: ct);
    }

    /// <summary>
    /// When no document of the scan is undecided any more, its recognised text goes and the discarded pages are cut out of the file:
    /// a person looked at every page and filed none of them. If all were discarded, the file goes. If the pages cannot be cut out now,
    /// the discarded documents become an open task and are tried again every day.
    /// </summary>
    private async Task CleanUpAsync(Guid scanId, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        var docs = await db.ArchiveDocuments.Where(d => d.ScanId == scanId).ToListAsync(ct);
        if (docs.Any(d => d.Status is DocumentStatus.Suggested or DocumentStatus.Question)) return;
        var scan = await db.ArchiveScans.FirstAsync(s => s.Id == scanId, ct);
        if (!docs.Any(d => d.Status == DocumentStatus.Filed))
        {
            await RemoveScanAsync(scan, ct);
            return;
        }
        var discarded = docs.Where(d => d.Status == DocumentStatus.Discarded).ToList();
        if (discarded.Count > 0 && !await ArchiveReduction.RemoveAsync(db, store, scan, [], clock, Options, ct))
            foreach (var d in discarded) d.RemovalPending = true;
        await db.ArchivePages.Where(p => p.ScanId == scanId).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Own numbering per body, counted up without gaps; the date stays the original one, the entry shows who entered it and when.</summary>
    private async Task<Resolution> AddHistoricResolutionAsync(ArchiveDocument doc, FileInput input, string title, List<Guid> persons, CancellationToken ct)
    {
        var body = input.Body ?? throw Refused("Bitte wählen, wer beschlossen hat (Präsidium oder Generalversammlung).");
        var original = ReceiptFiles.Line(input.OriginalNumber, 30);
        var next = (await db.Resolutions.Where(r => r.Historic && r.Body == body).MaxAsync(r => (int?)r.Number, ct) ?? 0) + 1;
        var r = new Resolution
        {
            Historic = true, Body = body, Date = input.Date!.Value, Number = next, OriginalNumber = original, Title = title,
            Text = Resolution.HistoricText, Outcome = input.Outcome ?? ResolutionOutcome.Adopted, MemberIds = persons,
            EnteredAt = clock.GetUtcNow(), EnteredBy = actor.Name, ArchiveDocumentId = doc.Id,
        };
        db.Resolutions.Add(r);
        return r;
    }

    /// <summary>
    /// A receipt of a closed year is filed as confirmed, without a booking and without a link to the bank. A receipt of an open
    /// year goes to the receipts inbox with the confirmed values as suggestion; the Kassier books it there as usual.
    /// </summary>
    private async Task<(Guid Id, string Key)> AddReceiptAsync(ArchiveDocument doc, ArchiveScan scan, FileInput input, CancellationToken ct)
    {
        var date = input.Date!.Value;
        if (input.Amount is not { } amount || amount <= 0) throw Refused("Bitte den Betrag des Belegs angeben.");
        InputRules.RequireAmount(amount);
        var supplier = ReceiptFiles.Line(input.Supplier, 200) ?? throw Refused("Bitte den Lieferanten angeben.");
        var category = ReceiptFiles.Line(input.Category, 100);
        var closed = await db.FiscalYears.AnyAsync(f => f.Year == date.Year, ct);

        // Only the pages of this document go to the receipts: the Kassier must not read the other documents of the same scan.
        var (bytes, contentType) = await PagesOfAsync(doc, scan, ct);
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (await db.Receipts.AnyAsync(r => r.Sha256 == hash, ct)) throw Refused("Dieser Beleg ist schon im Belegeingang oder abgelegt.");

        var now = clock.GetUtcNow();
        var ext = ReceiptFiles.Extension(contentType);
        // A neutral name: the name of the scan file may hold names of people.
        var fileName = "Papierarchiv" + ext;
        var receipt = new Receipt
        {
            Sha256 = hash, OriginalFileName = fileName, ContentType = contentType, Size = bytes.Length, Source = ReceiptSource.Upload,
            Sender = null, ReceivedAt = now, Note = $"Papierarchiv, Seite {doc.FirstPage}–{doc.LastPage}",
        };
        string key;
        if (closed)
        {
            key = await SaveCopyAsync(bytes, "archive/", ReceiptRules.FiledName(date, supplier, amount, fileName), ct);
            receipt.StorageKey = key;
            receipt.FiledName = key["archive/".Length..];
            receipt.Status = ReceiptStatus.Confirmed;
            receipt.Date = date;
            receipt.Amount = amount;
            receipt.Supplier = supplier;
            receipt.Category = category;
            receipt.ConfirmedBy = actor.Name;
        }
        else
        {
            key = await SaveCopyAsync(bytes, "inbox/" + now.ToString("yyyy-MM") + "/", $"{hash}-{Guid.NewGuid():N}{ext}", ct);
            receipt.StorageKey = key;
            receipt.SuggestedDate = date;
            receipt.SuggestedAmount = amount;
            receipt.SuggestedSupplier = supplier;
        }
        db.Receipts.Add(receipt);
        return (receipt.Id, key);
    }

    /// <summary>
    /// The content of exactly the pages of this document. A whole file (or a picture, which is one page) is taken as it is; for a
    /// part of a PDF a new file is made. If that is not possible the document is refused and the person is told what to do.
    /// </summary>
    private async Task<(byte[] Bytes, string ContentType)> PagesOfAsync(ArchiveDocument doc, ArchiveScan scan, CancellationToken ct)
    {
        var whole = doc.FirstPage == 1 && doc.LastPage == Math.Max(1, scan.PageCount);
        if (whole)
        {
            await using var source = await store.OpenAsync(scan.StorageKey, ct) ?? throw Refused("Die Datei zu diesem Scan fehlt im Speicher.");
            using var memory = new MemoryStream();
            await source.CopyToAsync(memory, ct);
            return (memory.ToArray(), scan.ContentType);
        }
        if (scan.ContentType != "application/pdf") throw Refused(NotCut);
        // The pictures were drawn before the transaction; here they are only checked and put together.
        var pages = Enumerable.Range(doc.FirstPage, doc.LastPage - doc.FirstPage + 1).ToArray();
        return (ArchiveReduction.Assemble(scan, pages, ArchiveWork.For(db)) ?? throw Refused(NotCut), "application/pdf");
    }

    private const string NotCut = "Die Seiten dieses Belegs lassen sich nicht aus der Datei herauslösen. Bitte scanne den Beleg einzeln ein oder lege ihn im Belegeingang ab.";

    private async Task<string> SaveCopyAsync(byte[] content, string folder, string name, CancellationToken ct)
    {
        for (var i = 1; ; i++)
        {
            var target = folder + (i == 1 ? name : Path.ChangeExtension(name, null) + $"_{i}" + Path.GetExtension(name));
            if (await store.OpenAsync(target, ct) is { } existing)
            {
                await existing.DisposeAsync();
                continue;
            }
            try
            {
                await store.SaveAsync(target, new MemoryStream(content), ct);
                return target;
            }
            catch (IOException)
            {
                // The name was taken in between: try the next one. Anything else is a real failure.
                if (await store.OpenAsync(target, ct) is not { } taken) throw;
                await taken.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// A filed document whose retention has ended can be deleted by hand (contracts); resolutions and receipts live elsewhere.
    /// Its pages leave the stored file together with the entry: if that does not work now, nothing is deleted.
    /// </summary>
    public async Task DeleteDocumentAsync(Guid id, CancellationToken ct = default)
    {
        if (await db.ArchiveDocuments.AsNoTracking().Where(d => d.Id == id).Select(d => (Guid?)d.ScanId).FirstOrDefaultAsync(ct) is { } scanId)
            await ArchiveWork.PrepareAsync(db, store, Options, log, [scanId], ct);
        var committed = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await ArchiveModel.LockAsync(db, ct);
            var doc = await db.ArchiveDocuments.FirstOrDefaultAsync(d => d.Id == id, ct) ?? throw Refused("Unterlage nicht gefunden.");
            if (doc.Status != DocumentStatus.Filed || doc.ResolutionId is not null || doc.ReceiptId is not null)
                throw Refused("Diese Unterlage lässt sich hier nicht löschen.");
            if (doc.RetainUntil is not { } until || until > ClubTime.Today(clock)) throw Refused("Die Aufbewahrungsfrist läuft noch.");
            var scan = await db.ArchiveScans.FirstAsync(s => s.Id == doc.ScanId, ct);
            if (!await ArchiveReduction.RemoveAsync(db, store, scan, [doc], clock, Options, ct))
                throw Refused("Die Seiten lassen sich gerade nicht aus der Datei entfernen. Bitte später noch einmal versuchen.");
            await tx.CommitAsync(CancellationToken.None);
            committed = true;
        }
        finally
        {
            await ArchiveWork.FinishAsync(db, store, clock, log, committed);
        }
        await ArchiveFiles.DrainAsync(db, store, clock, log, ct: ct);
    }

    // --- Helpers ---

    /// <summary>
    /// Before the transaction of a decision: draws the scan when this decision may need a copy of it (the last open document of the scan is
    /// decided and pages were or are discarded, or a receipt is made from a part of the scan). Nothing is drawn under a lock.
    /// </summary>
    private async Task PrepareAsync(Guid documentId, bool discarding, bool receipt, CancellationToken ct)
    {
        var doc = await db.ArchiveDocuments.AsNoTracking().Where(d => d.Id == documentId).Select(d => new { d.ScanId, d.FirstPage, d.LastPage }).FirstOrDefaultAsync(ct);
        if (doc is null) return;
        var others = await db.ArchiveDocuments.AsNoTracking().Where(d => d.ScanId == doc.ScanId && d.Id != documentId).Select(d => d.Status).ToListAsync(ct);
        var cut = !others.Any(s => s is DocumentStatus.Suggested or DocumentStatus.Question) && (discarding || others.Contains(DocumentStatus.Discarded));
        var part = receipt && await db.ArchiveScans.AsNoTracking().AnyAsync(s => s.Id == doc.ScanId && !(doc.FirstPage == 1 && doc.LastPage == Math.Max(1, s.PageCount)), ct);
        if (cut || part) await ArchiveWork.PrepareAsync(db, store, Options, log, [doc.ScanId], ct);
    }


    /// <summary>The document, locked, if nobody decided it yet.</summary>
    private async Task<ArchiveDocument> OpenAsync(Guid id, CancellationToken ct)
    {
        var doc = (await db.ArchiveDocuments.FromSql($"SELECT * FROM archive_documents WHERE id = {id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault()
            ?? throw Refused("Unterlage nicht gefunden.");
        await db.Entry(doc).ReloadAsync(ct);
        return doc.Status is DocumentStatus.Suggested or DocumentStatus.Question ? doc : throw Refused("Diese Unterlage ist schon bearbeitet.");
    }

    private async Task<List<PageText>> PagesAsync(Guid scanId, int first, int last, CancellationToken ct) =>
        (await db.ArchivePages.AsNoTracking().Where(p => p.ScanId == scanId && p.Number >= first && p.Number <= last).OrderBy(p => p.Number).ToListAsync(ct))
        .Select(p => new PageText(p.Number, p.Text)).ToList();

    private async Task<List<(Guid Id, string First, string Last)>> MembersAsync(CancellationToken ct) =>
        (await db.Members.AsNoTracking().Where(m => m.AnonymisedAt == null).Select(m => new { m.Id, m.FirstName, m.LastName }).ToListAsync(ct))
        .Select(m => (m.Id, m.FirstName, m.LastName)).ToList();
}
