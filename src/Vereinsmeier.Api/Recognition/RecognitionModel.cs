using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Recognition;

/// <summary>Where a recognised image belongs. The service knows nothing else about its callers (the paper archive can use it later).</summary>
public static class RecognitionOwners
{
    /// <summary>The image is a page of a source of the member takeover (UC-T-05); <see cref="RecognitionJob.OwnerId"/> is the source.</summary>
    public const string TakeoverSource = "takeover-source";
}

/// <summary>What the model is asked to read; selects prompt and schema.</summary>
public enum RecognitionPurpose { MemberList }

public enum RecognitionStatus
{
    /// <summary>Stored, shown to a person, not released: nothing has left the app.</summary>
    Uploaded,
    /// <summary>Released by a person; waits for the worker.</summary>
    Released,
    /// <summary>Claimed by one worker; the request is on its way or was sent. A job never goes back from here without a new release.</summary>
    Sending,
    /// <summary>A suggestion is there; nobody has confirmed it.</summary>
    Done,
    /// <summary>Not sent or no usable answer (<see cref="RecognitionJob.Failure"/>). The image stays for manual entry.</summary>
    Failed,
    /// <summary>The model declined the request. The image stays for manual entry.</summary>
    Refused,
    /// <summary>A person entered or confirmed the values; they are in the staging area now.</summary>
    Confirmed,
}

/// <summary>Why a job has no suggestion. Stored as a code; the German text comes from <see cref="RecognitionTexts"/>, never from the provider.</summary>
public enum RecognitionFailure
{
    None, Blocked, LimitReached, DestinationChanged, ImageChanged, Timeout, RateLimited, ProviderError, NotAccepted, Refused, Truncated, InvalidAnswer, Interrupted,
}

/// <summary>The on/off switch of the function (one row). It is off until the Präsidium switches it on, and only while the gate allows it.</summary>
public sealed class RecognitionSetting : IAudited
{
    public static readonly Guid SingletonId = new("00000000-0000-0000-0000-000000000002");
    public Guid Id { get; set; } = SingletonId;
    public bool Enabled { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>
/// One image that may be read by the model. The image in <see cref="RecognitionImage"/> is exactly what is shown to the
/// person and what would be sent: scaled and without metadata. The result is a suggestion until a person confirms.
/// </summary>
public sealed class RecognitionJob : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string OwnerKind { get; set; } = "";
    public Guid OwnerId { get; set; }
    public RecognitionPurpose Purpose { get; set; }
    public RecognitionStatus Status { get; set; }
    /// <summary>SHA-256 of the prepared image: names the image in the audit log without its content.</summary>
    public string ImageSha256 { get; set; } = "";
    public string ContentType { get; set; } = "image/jpeg";
    public int Width { get; set; }
    public int Height { get; set; }
    public int SizeBytes { get; set; }
    public DateTimeOffset UploadedAt { get; set; }
    public string UploadedBy { get; set; } = "";

    public DateTimeOffset? ReleasedAt { get; set; }
    public string? ReleasedBy { get; set; }
    /// <summary>The destination (model and server) the person saw when releasing. A request goes only there.</summary>
    public string? ReleasedFor { get; set; }
    /// <summary>All images released together by one click share the id.</summary>
    public Guid? BatchId { get; set; }

    public DateTimeOffset? ClaimedAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public string? Model { get; set; }
    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public RecognitionFailure Failure { get; set; }

    /// <summary>JSON <see cref="RecognitionResult"/>; personal data, so the audit log records the change but not the value.</summary>
    [AuditRedacted] public string? Result { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public string? ConfirmedBy { get; set; }
}

/// <summary>The bytes of the prepared image, apart from the job so that lists do not load them.</summary>
public sealed class RecognitionImage
{
    /// <summary>The id of the job.</summary>
    public Guid Id { get; set; }
    public byte[] Bytes { get; set; } = [];
}

/// <summary>What was sent per day. No personal data, so it outlives the takeover and the limits cannot be reset by deleting jobs.</summary>
public sealed class RecognitionUsageDay
{
    public DateOnly Day { get; set; }
    public int Images { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    /// <summary>Millionths of a US dollar (price per million tokens times tokens).</summary>
    public long CostMicros { get; set; }
}

public static class RecognitionModel
{
    /// <summary>Held while the limits are checked and the usage is reserved.</summary>
    public const long UsageLock = 7300831;

    public static void Configure(ModelBuilder b)
    {
        b.Entity<RecognitionJob>(e =>
        {
            e.HasIndex(j => new { j.OwnerKind, j.OwnerId });
            e.HasIndex(j => j.Status);
            e.HasIndex(j => j.ImageSha256);
            // Postgres xmin as row version: of two workers that take the same picture, exactly one wins.
            e.Property<uint>("Version").IsRowVersion();
            e.Property(j => j.Purpose).HasConversion<string>();
            e.Property(j => j.Status).HasConversion<string>();
            e.Property(j => j.Failure).HasConversion<string>();
        });
        b.Entity<RecognitionImage>(e => e.HasOne<RecognitionJob>().WithOne().HasForeignKey<RecognitionImage>(i => i.Id).OnDelete(DeleteBehavior.Cascade));
        b.Entity<RecognitionUsageDay>(e => e.HasKey(u => u.Day));
    }
}
