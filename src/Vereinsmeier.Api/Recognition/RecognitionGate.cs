using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Recognition;

/// <summary>A request must not be sent. Carries the reason for the job and a text for the person.</summary>
public sealed class RecognitionBlockedException(RecognitionFailure failure, IReadOnlyList<string> missing) : Exception(RecognitionTexts.Failure(failure))
{
    public RecognitionFailure Failure { get; } = failure;
    public IReadOnlyList<string> Missing { get; } = missing;
}

/// <summary>
/// What may leave the app: one prepared image of one released job, the model to ask, and the reserved share of the limits.
/// Only <see cref="RecognitionGate"/> creates it, and only <see cref="ClaudeRecognizer"/> accepts it, so there is no way to
/// send something without passing the gate.
/// </summary>
public sealed class ClearedImage
{
    internal ClearedImage(Guid jobId, byte[] bytes, string sha256, string contentType, RecognitionPurpose purpose, string model, DateOnly day, long reservedMicros)
        => (JobId, Bytes, Sha256, ContentType, Purpose, Model, Day, ReservedMicros) = (jobId, bytes, sha256, contentType, purpose, model, day, reservedMicros);

    /// <summary>Used for the settlement of the usage; never part of the request.</summary>
    public Guid JobId { get; }
    public byte[] Bytes { get; }
    public string Sha256 { get; }
    public string ContentType { get; }
    public RecognitionPurpose Purpose { get; }
    public string Model { get; }
    public DateOnly Day { get; }
    public long ReservedMicros { get; }
}

public sealed record RecognitionUsageDto(int ImagesToday, int DailyImageLimit, decimal CostThisMonth, decimal MonthlyCostLimit);

/// <summary>
/// The one place that decides whether an image may be sent (UC-T-05, UC-P-02). It is called when a person releases an image,
/// when the worker takes it up, and before every single request, retries included. Fails closed.
/// </summary>
public sealed class RecognitionGate(VereinsDb db, ExternalServiceGate services, IOptions<RecognitionOptions> options, TimeProvider clock)
{
    public RecognitionDestination Destination => RecognitionDestination.From(options.Value);

    /// <summary>
    /// The conditions that do not depend on an image: switched on, key set up, the destination valid, and an entry under
    /// "Dienstleister" that is complete and released by a Präsidium member. Empty: the function may be used.
    /// </summary>
    public async Task<List<string>> MissingAsync(CancellationToken ct = default)
    {
        var missing = new List<string>();
        if (!await IsEnabledAsync(ct)) missing.Add("Die Funktion ist nicht eingeschaltet");
        MissingKey(missing);
        var service = await services.CheckAsync(ExternalServices.AiRecognition, ct);
        missing.AddRange(service.Missing);
        return missing;
    }

    /// <summary>What is missing to switch the function on: everything except the switch itself.</summary>
    public async Task<List<string>> MissingToSwitchOnAsync(CancellationToken ct = default)
    {
        var missing = new List<string>();
        MissingKey(missing);
        missing.AddRange((await services.CheckAsync(ExternalServices.AiRecognition, ct)).Missing);
        return missing;
    }

    private void MissingKey(List<string> missing)
    {
        if (!options.Value.KeyConfigured) missing.Add("Der Schlüssel des Dienstes ist auf dem Server nicht eingerichtet");
        if (!Destination.Valid) missing.Add("Das Ziel (Server oder Modell) ist in der Konfiguration ungültig");
        // The SDK could add headers of its own from the environment; the function does not run if that is set.
        if (options.Value.CustomHeadersInEnvironment) missing.Add("Auf dem Server sind zusätzliche Kopfzeilen für den Dienst eingestellt (ANTHROPIC_CUSTOM_HEADERS)");
    }

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) =>
        await db.RecognitionSettings.AsNoTracking().Where(s => s.Id == RecognitionSetting.SingletonId).Select(s => s.Enabled).SingleOrDefaultAsync(ct);

    /// <summary>
    /// Checks everything for one job that the worker has claimed, reserves its share of the limits and notes the attempt on the job.
    /// Throws <see cref="RecognitionBlockedException"/> if anything is missing. Call it directly before each request.
    /// The lock of the limits is taken first and everything is read afterwards, so a worker that waited for the lock sees a switch,
    /// a withdrawal or a deletion that happened meanwhile. The job is saved in the same transaction with its row version: if
    /// somebody changed it since the worker took it, nothing is reserved and nothing is sent.
    /// </summary>
    /// <param name="job">The job as the worker holds it (tracked), in status "sending".</param>
    public async Task<ClearedImage> ClearAsync(RecognitionJob job, int attempt, CancellationToken ct = default)
    {
        var o = options.Value;
        var jobId = job.Id;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({RecognitionModel.UsageLock})", ct);

        var missing = await MissingAsync(ct);
        if (missing.Count > 0) throw new RecognitionBlockedException(RecognitionFailure.Blocked, missing);

        var current = await db.RecognitionJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct);
        if (current is null || current.Status != RecognitionStatus.Sending || current.ReleasedAt is null || string.IsNullOrEmpty(current.ReleasedBy))
            throw new RecognitionBlockedException(RecognitionFailure.Blocked, ["Das Bild ist nicht freigegeben"]);
        if (current.ReleasedFor != Destination.Fingerprint) throw new RecognitionBlockedException(RecognitionFailure.DestinationChanged, []);
        var bytes = (await db.RecognitionImages.AsNoTracking().SingleOrDefaultAsync(i => i.Id == jobId, ct))?.Bytes;
        if (bytes is null || Convert.ToHexStringLower(SHA256.HashData(bytes)) != current.ImageSha256)
            throw new RecognitionBlockedException(RecognitionFailure.ImageChanged, []);
        // The same picture is never sent twice without a new release, not even under another source. Sending is noted on the job under this lock,
        // so of two jobs with the same picture the first to get here is sent and the other is refused; a job that only waits does not count.
        if (await db.RecognitionJobs.AnyAsync(x => x.Id != jobId && x.ImageSha256 == current.ImageSha256 && x.SentAt != null, ct))
            throw new RecognitionBlockedException(RecognitionFailure.Blocked, ["Dasselbe Bild wurde schon gesendet"]);

        var worst = RecognitionLedger.WorstCaseMicros(o, current.Width, current.Height);
        var day = await RecognitionLedger.ReserveLockedAsync(db, o, ClubTime.Today(clock), worst, ct)
            ?? throw new RecognitionBlockedException(RecognitionFailure.LimitReached, []);

        // Written before the request: if the process dies now, the picture counts as sent and is not sent again.
        (job.Attempts, job.SentAt, job.Model) = (attempt, clock.GetUtcNow(), o.Model);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Withdrawn, deleted or changed since the worker took it. The transaction is rolled back, so the reservation is gone as well.
            db.ChangeTracker.Clear();
            throw new RecognitionBlockedException(RecognitionFailure.Blocked, ["Das Bild wurde inzwischen geändert"]);
        }
        await tx.CommitAsync(ct);
        return new(current.Id, bytes, current.ImageSha256, current.ContentType, current.Purpose, o.Model, day, worst);
    }

    public Task<RecognitionUsageDto> UsageAsync(CancellationToken ct = default) => RecognitionLedger.UsageAsync(db, options.Value, ClubTime.Today(clock), ct);
}

/// <summary>Counts what was sent. A request is reserved at its worst case before it leaves and settled with the real usage afterwards.</summary>
public static class RecognitionLedger
{
    /// <summary>Upper bound for the cost of one request: the tokens of the picture and the prompt, and the longest answer.</summary>
    public static long WorstCaseMicros(RecognitionOptions o, int width, int height)
    {
        var imageTokens = (long)Math.Ceiling(width * (double)height / 750) + 1;
        const int promptTokens = 1500; // system prompt, instruction and schema, with room to spare
        return (long)Math.Ceiling((imageTokens + promptTokens) * o.InputPricePerMillion + o.MaxOutputTokens * o.OutputPricePerMillion);
    }

    public static long Micros(RecognitionOptions o, long inputTokens, long outputTokens) =>
        (long)Math.Ceiling(inputTokens * o.InputPricePerMillion + outputTokens * o.OutputPricePerMillion);

    /// <summary>Counts the image and the worst case. The caller holds the lock in its own transaction and commits it. Returns the day, or null if a limit would be exceeded.</summary>
    public static async Task<DateOnly?> ReserveLockedAsync(VereinsDb db, RecognitionOptions o, DateOnly day, long micros, CancellationToken ct)
    {
        var limit = (long)(o.MonthlyCostLimit * 1_000_000m);
        var first = new DateOnly(day.Year, day.Month, 1);
        var images = await db.RecognitionUsage.Where(u => u.Day == day).Select(u => u.Images).SingleOrDefaultAsync(ct);
        var month = await db.RecognitionUsage.Where(u => u.Day >= first && u.Day <= day).SumAsync(u => (long?)u.CostMicros, ct) ?? 0;
        if (images >= o.DailyImageLimit || month + micros > limit) return null;
        await db.Database.ExecuteSqlAsync($@"INSERT INTO recognition_usage (day, images, input_tokens, output_tokens, cost_micros) VALUES ({day}, 1, 0, 0, {micros})
            ON CONFLICT (day) DO UPDATE SET images = recognition_usage.images + 1, cost_micros = recognition_usage.cost_micros + {micros}", ct);
        return day;
    }

    /// <summary>Replaces the reservation by the real usage. Without usage (the request did not arrive) the reservation stays: the cost is unknown.</summary>
    public static async Task SettleAsync(VereinsDb db, RecognitionOptions o, ClearedImage image, int? inputTokens, int? outputTokens, bool arrivedWithoutCost, CancellationToken ct)
    {
        var actual = inputTokens is null || outputTokens is null ? (arrivedWithoutCost ? 0 : image.ReservedMicros) : Micros(o, inputTokens.Value, outputTokens.Value);
        var delta = actual - image.ReservedMicros;
        var (input, output) = ((long)(inputTokens ?? 0), (long)(outputTokens ?? 0));
        await db.Database.ExecuteSqlAsync($@"UPDATE recognition_usage SET cost_micros = cost_micros + {delta}, input_tokens = input_tokens + {input},
            output_tokens = output_tokens + {output} WHERE day = {image.Day}", ct);
    }

    public static async Task<RecognitionUsageDto> UsageAsync(VereinsDb db, RecognitionOptions o, DateOnly day, CancellationToken ct)
    {
        var first = new DateOnly(day.Year, day.Month, 1);
        var images = await db.RecognitionUsage.AsNoTracking().Where(u => u.Day == day).Select(u => u.Images).SingleOrDefaultAsync(ct);
        var month = await db.RecognitionUsage.AsNoTracking().Where(u => u.Day >= first && u.Day <= day).SumAsync(u => (long?)u.CostMicros, ct) ?? 0;
        return new(images, o.DailyImageLimit, month / 1_000_000m, o.MonthlyCostLimit);
    }
}
