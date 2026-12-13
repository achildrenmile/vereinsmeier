using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Archive;

/// <summary>Section "Club:Archive" (UC-T-06). Every limit is a hard one: a larger upload is refused, never cut.</summary>
public sealed class ArchiveOptions
{
    /// <summary>The web server never reads a request body larger than this, whatever the setting.</summary>
    public const long HardMaxFileBytes = 50 * 1024 * 1024;

    private long maxFileBytes = 25 * 1024 * 1024;
    /// <summary>One scan file (JPEG, PNG or PDF); at most <see cref="HardMaxFileBytes"/>.</summary>
    public long MaxFileBytes { get => maxFileBytes; set => maxFileBytes = Math.Clamp(value, 1, HardMaxFileBytes); }
    public int MaxPagesPerScan { get; set; } = 60;
    public int MaxScansPerBatch { get; set; } = 50;
    public int MaxPagesPerBatch { get; set; } = 400;
    /// <summary>Scans that wait or are being read, over all batches. More uploads are refused until the worker has caught up.</summary>
    public int MaxOpenScans { get; set; } = 200;
    /// <summary>Pictures with more pixels are stored, but not read.</summary>
    public long MaxPixels { get; set; } = 50_000_000;
    /// <summary>Whole reading of one scan, all pages.</summary>
    public int ScanTimeoutMinutes { get; set; } = 10;
    /// <summary>A scan that is "being read" for longer than this counts as abandoned (restart, crash) and is taken up again.</summary>
    public int ClaimTimeoutMinutes { get; set; } = 15;
    /// <summary>Tries per scan; after that it is marked as failed and waits for a person.</summary>
    public int MaxAttempts { get; set; } = 3;
    public int PollSeconds { get; set; } = 5;
    /// <summary>Undecided documents have no time limit, but a batch that waits longer than this many days is reminded of. Nothing is deleted without a person.</summary>
    public int OpenReminderDays { get; set; } = 30;

    /// <summary>Renderer for the picture copy of a cut file (poppler's pdftoppm, called as a separate program) and its page-size helper.</summary>
    public string RenderCommand { get; set; } = "pdftoppm";
    public string InfoCommand { get; set; } = "pdfinfo";
    /// <summary>The long side of a rendered page in pixels (A4 at about 250 dpi); every page is scaled to fit, whatever its size.</summary>
    public int RenderLongSide { get; set; } = 2923;
    public int RenderJpegQuality { get; set; } = 75;
    /// <summary>Size of the pictures of a copy together; 0 is 40 MB.</summary>
    public long PictureLimitBytes { get; set; }
    /// <summary>Address space of one renderer run, in MiB (at least 64). Keep it below the memory limit of the container.</summary>
    public int RenderMemoryMiB { get; set; } = 512;
    /// <summary>Private working folder of the renderer (it may hold a whole scan). Default: "archive-work" below the file store.</summary>
    public string? RenderPath { get; set; }
    /// <summary>One page, rendering and the check that it is not empty.</summary>
    public int RenderPageTimeoutSeconds { get; set; } = 30;
    /// <summary>Days of failed tries after which a file that cannot be deleted becomes an open task.</summary>
    public int FileDeletionOpenDays { get; set; } = 3;

    /// <summary>Points a type needs, and the lead over the next one, before a suggestion counts as clear (see ArchiveRules).</summary>
    public int ClearScore { get; set; } = 4;
    public int ClearMargin { get; set; } = 2;

    // Retention in years, counted from the later of document date and filing day; 0 keeps the document for good.
    // Resolutions and minutes are proof of the club's decisions. Receipts are kept by the receipts area (BAO § 132).
    public int ResolutionYears { get; set; }
    public int MinutesYears { get; set; }
    public int ApplicationYears { get; set; } = 3;
    public int ContractYears { get; set; } = 7;
    public int LetterYears { get; set; } = 3;
    public int OtherYears { get; set; } = 3;

    public int YearsFor(ArchiveType type) => Math.Max(0, type switch
    {
        ArchiveType.Resolution => ResolutionYears,
        ArchiveType.Minutes => MinutesYears,
        ArchiveType.Application => ApplicationYears,
        ArchiveType.Contract => ContractYears,
        ArchiveType.Letter => LetterYears,
        ArchiveType.Other => OtherYears,
        _ => 0,
    });
}

public enum ArchiveType { Resolution, Minutes, Receipt, Application, Contract, Letter, Other }

public enum ScanStatus { Queued, Processing, Done, Failed }

public enum DocumentStatus
{
    /// <summary>Classified clearly; waits for a person to confirm.</summary>
    Suggested,
    /// <summary>Unclear: waits in the question queue until a person answers.</summary>
    Question,
    Filed,
    /// <summary>A person decided that nothing is to be filed (blank page, doubled sheet).</summary>
    Discarded,
}

/// <summary>A pile of scans that belong together, e.g. one folder.</summary>
public sealed class ArchiveBatch : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [AuditRedacted] public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

/// <summary>An uploaded file as it came in. The content is never changed; the hash proves it.</summary>
public sealed class ArchiveScan : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BatchId { get; set; }
    public string Sha256 { get; set; } = "";
    [AuditRedacted] public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
    public string StorageKey { get; set; } = "";
    public int PageCount { get; set; }
    public ScanStatus Status { get; set; } = ScanStatus.Queued;
    public int Attempts { get; set; }
    public DateTimeOffset? ClaimedAt { get; set; }
    public Guid? ClaimToken { get; set; }
    /// <summary>One of <see cref="ScanFailure"/>; never a text from the file.</summary>
    public string? Failure { get; set; }
    public DateTimeOffset UploadedAt { get; set; }
    public string UploadedBy { get; set; } = "";
    public DateTimeOffset? ProcessedAt { get; set; }
    /// <summary>Set when pages were removed from the stored file (anonymisation of a person); the hash then differs from the upload. Without names.</summary>
    public DateTimeOffset? ReducedAt { get; set; }
    /// <summary>Numbers of the pages that had a text layer or a picture when the scan was read. No content: only used to refuse a copy in which such a page comes out empty.</summary>
    public List<int> ContentPages { get; set; } = [];
    /// <summary>
    /// One fingerprint (512 hex digits) per page, made from the picture of the renderer when the scan was read, empty if the two readers did
    /// not agree about the pages. A page is kept in a copy only if it is drawn the same way later; no content, not personal data.
    /// </summary>
    public List<string> PageFingerprints { get; set; } = [];
}

public static class ScanFailure
{
    public const string Unreadable = "unreadable";
    public const string TooManyPages = "too-many-pages";
    public const string BatchTooLarge = "batch-too-large";
    public const string Timeout = "timeout";
    public const string Aborted = "aborted";

    public static string Text(string? code) => code switch
    {
        Unreadable => "Die Datei lässt sich nicht lesen.",
        TooManyPages => "Die Datei hat zu viele Seiten.",
        BatchTooLarge => "Der Stapel hat zu viele Seiten.",
        Timeout => "Das Lesen hat zu lange gedauert.",
        Aborted => "Das Lesen wurde mehrfach unterbrochen.",
        null => "",
        _ => "Das Lesen ist fehlgeschlagen.",
    };
}

/// <summary>
/// The recognised text of one page, kept only while documents of the scan are undecided. Personal data of third parties:
/// never logged, never in the audit log, deleted when the last document of the scan is filed or discarded.
/// </summary>
public sealed class ArchivePage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ScanId { get; set; }
    public int Number { get; set; }
    public string Text { get; set; } = "";
    public int Letters { get; set; }
}

/// <summary>A document cut out of a scan: a range of pages with a suggestion, and once filed the values a person confirmed.</summary>
public sealed class ArchiveDocument : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ScanId { get; set; }
    public int FirstPage { get; set; }
    public int LastPage { get; set; }
    public DocumentStatus Status { get; set; }

    public ArchiveType SuggestedType { get; set; } = ArchiveType.Other;
    public DateOnly? SuggestedDate { get; set; }
    [AuditRedacted] public string? SuggestedTitle { get; set; }
    public List<Guid> SuggestedPersonIds { get; set; } = [];
    /// <summary>Names of the rules that fired, comma separated: the explanation of the suggestion.</summary>
    public string Reasons { get; set; } = "";
    /// <summary>Why a person has to look: one of <see cref="Unclear"/>; null for a clear suggestion.</summary>
    public string? UnclearReason { get; set; }

    // Confirmed by a person.
    public ArchiveType? Type { get; set; }
    public DateOnly? Date { get; set; }
    [AuditRedacted] public string? Title { get; set; }
    public List<Guid> PersonIds { get; set; } = [];
    public DateTimeOffset? FiledAt { get; set; }
    public string? FiledBy { get; set; }
    /// <summary>Null: kept for good.</summary>
    public DateOnly? RetainUntil { get; set; }
    public Guid? ResolutionId { get; set; }
    public Guid? ReceiptId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>The person of this document was anonymised and its pages still have to be removed from the stored file: an open task for the Präsidium.</summary>
    public bool RemovalPending { get; set; }
}

public static class Unclear
{
    public const string FewHints = "few-hints";
    public const string Contradiction = "contradiction";
    public const string NoDate = "no-date";
    public const string ManyDates = "many-dates";
    public const string NoText = "no-text";
    public const string PersonRemoved = "person-removed";

    public static string Text(string? code) => code switch
    {
        FewHints => "Zu wenige eindeutige Hinweise im Text.",
        Contradiction => "Der Text passt zu mehreren Arten von Unterlagen.",
        NoDate => "Es wurde kein Datum erkannt.",
        ManyDates => "Es stehen mehrere Daten oben auf der Seite.",
        NoText => "Es wurde kein Text erkannt.",
        PersonRemoved => "Eine genannte Person wurde anonymisiert, der erkannte Text dieser Seiten wurde gelöscht.",
        null => "",
        _ => "Bitte prüfen.",
    };
}

/// <summary>
/// A stored file that has to go: written in the same transaction as the change that makes it superfluous, and deleted after the
/// commit, by the daily job at the latest, until it is gone. Not personal data (a storage key has a hash and a random part).
/// </summary>
public sealed class ArchiveFileDeletion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string StorageKey { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Days (daily runs) on which deleting failed.</summary>
    public int FailedDays { get; set; }
    public DateOnly? LastFailedOn { get; set; }
}

public static class ArchiveModel
{
    public static void Configure(ModelBuilder b)
    {
        b.Entity<ArchiveFileDeletion>(e => e.HasIndex(f => f.StorageKey).IsUnique());
        b.Entity<ArchiveBatch>();
        b.Entity<ArchiveScan>(e =>
        {
            // The same file is read once; a second upload is recognised before anything is stored.
            e.HasIndex(s => s.Sha256).IsUnique();
            e.HasIndex(s => new { s.Status, s.UploadedAt });
            e.HasIndex(s => s.BatchId);
            e.Property(s => s.Status).HasConversion<string>();
            e.HasOne<ArchiveBatch>().WithMany().HasForeignKey(s => s.BatchId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ArchivePage>(e =>
        {
            e.HasIndex(p => new { p.ScanId, p.Number }).IsUnique();
            e.HasOne<ArchiveScan>().WithMany().HasForeignKey(p => p.ScanId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ArchiveDocument>(e =>
        {
            e.HasIndex(d => d.ScanId);
            e.HasIndex(d => d.Status);
            e.Property(d => d.Status).HasConversion<string>();
            e.Property(d => d.SuggestedType).HasConversion<string>();
            e.Property(d => d.Type).HasConversion<string>();
            e.HasOne<ArchiveScan>().WithMany().HasForeignKey(d => d.ScanId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    /// <summary>Serialises numbering and filing. Lock order: this one first, the audit lock last.</summary>
    public static Task LockAsync(VereinsDb db, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(7300840)", ct);
}
