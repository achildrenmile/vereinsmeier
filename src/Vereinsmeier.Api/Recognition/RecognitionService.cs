using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Api.Recognition;

public sealed record RecognitionStatusDto(bool Enabled, bool KeyConfigured, string Provider, string Host, string Model, string Country, bool EntryComplete,
    List<string> Missing, List<string> MissingToSwitchOn, bool Active, RecognitionUsageDto Usage, string Destination);

public sealed record RecognitionJobDto(Guid Id, RecognitionStatus Status, int Width, int Height, int SizeBytes, string Sha256, DateTimeOffset UploadedAt, string UploadedBy,
    DateTimeOffset? ReleasedAt, string? ReleasedBy, DateTimeOffset? SentAt, string? Model, RecognitionFailure Failure, string? FailureText, RecognitionResult? Result);

public sealed record ReleaseImagesInput(List<Guid>? Ids, string? Destination);
public sealed record ReleaseResultDto(Guid Id, bool Released, string? Reason);
public sealed record RecognitionEnabledInput(bool Enabled);
public sealed record ConfirmRowsInput(List<Dictionary<TakeoverField, string>>? Rows);

/// <summary>UC-T-05: pictures of paper lists, their release, and the confirmation of what was read. A person decides at every step.</summary>
public sealed class RecognitionService(VereinsDb db, RecognitionGate gate, IOptions<RecognitionOptions> options, ICurrentActor actor, TimeProvider clock, TakeoverImport takeover)
{
    private static readonly SemaphoreSlim PrepareSlot = new(1);
    public const int MaxRelease = 50;
    private static readonly TakeoverSourceKind[] PictureSources = [TakeoverSourceKind.MemberList, TakeoverSourceKind.ApplicationForms];
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<RecognitionStatusDto> StatusAsync(CancellationToken ct = default)
    {
        var o = options.Value;
        var d = gate.Destination;
        var missing = await gate.MissingAsync(ct);
        var toSwitchOn = await gate.MissingToSwitchOnAsync(ct);
        var enabled = await gate.IsEnabledAsync(ct);
        // Only the state of the key is shown, never the key.
        return new(enabled, o.KeyConfigured, d.Provider, d.Host, d.Model, d.Country, toSwitchOn.Count == 0 || (toSwitchOn.Count == 1 && toSwitchOn[0].StartsWith("Freigabe", StringComparison.Ordinal)),
            missing, toSwitchOn, missing.Count == 0, await gate.UsageAsync(ct), d.Fingerprint);
    }

    public async Task<RecognitionStatusDto> SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        if (enabled)
        {
            var missing = await gate.MissingToSwitchOnAsync(ct);
            if (missing.Count > 0) throw new DomainException("Die Bilderkennung kann nicht eingeschaltet werden. Es fehlt: " + string.Join(", ", missing) + ".");
        }
        var s = await db.RecognitionSettings.FindAsync([RecognitionSetting.SingletonId], ct);
        if (s is null) db.RecognitionSettings.Add(s = new RecognitionSetting());
        // Switching off ends every release in the same transaction, so that switching on again does not bring an old release back.
        if (!enabled) await EndReleasesAsync(db, ct);
        s.Enabled = enabled;
        s.UpdatedAt = clock.GetUtcNow();
        s.UpdatedBy = actor.Name;
        await SaveEndingReleasesAsync(db, ct);
        return await StatusAsync(ct);
    }

    /// <summary>
    /// Ends the release of every picture that waits or is on its way: a waiting one is back to "not released", one that is
    /// between two attempts loses its release, so that the next attempt is refused. The caller saves, in the same transaction as the change that ends the releases.
    /// </summary>
    internal static void EndAllReleases(IEnumerable<RecognitionJob> active)
    {
        foreach (var job in active)
        {
            if (job.Status == RecognitionStatus.Released) RecognitionProcessor.Unrelease(job, RecognitionFailure.Blocked);
            else (job.ReleasedAt, job.ReleasedBy, job.ReleasedFor) = (null, null, null);
        }
    }

    /// <summary>Ends the releases when the entry of the service under "Dienstleister" is changed, withdrawn or deleted. The caller saves with <see cref="SaveEndingReleasesAsync"/>.</summary>
    public static async Task EndReleasesAsync(VereinsDb db, CancellationToken ct) =>
        EndAllReleases(await db.RecognitionJobs.Where(j => j.Status == RecognitionStatus.Released || (j.Status == RecognitionStatus.Sending && j.ReleasedAt != null)).ToListAsync(ct));

    /// <summary>
    /// Saves a change that ends releases, and wins against a worker that takes a picture in the same moment: if a job was
    /// changed meanwhile (a conflict on its row version), the jobs are read again and the releases are ended again. Ending a release must never fail.
    /// </summary>
    public static async Task SaveEndingReleasesAsync(VereinsDb db, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException ex) when (attempt < 10 && ex.Entries.All(e => e.Entity is RecognitionJob))
            {
                foreach (var entry in ex.Entries) await entry.ReloadAsync(ct);
                await EndReleasesAsync(db, ct);
            }
        }
    }

    // Images

    public async Task<RecognitionJobDto> UploadAsync(Guid sourceId, byte[] file, CancellationToken ct = default)
    {
        var o = options.Value;
        var source = await db.TakeoverSources.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sourceId, ct) ?? throw new DomainException("Quelle nicht gefunden.");
        if (!PictureSources.Contains(source.Kind)) throw new DomainException("Bilder gibt es nur bei Quellen der Art „Mitgliederliste“ oder „Anträge“.");
        if (await db.RecognitionJobs.CountAsync(j => j.OwnerKind == RecognitionOwners.TakeoverSource && j.OwnerId == sourceId, ct) >= o.MaxImagesPerSource)
            throw new DomainException($"Zu einer Quelle gehören höchstens {o.MaxImagesPerSource} Bilder.");
        PreparedImage image;
        await PrepareSlot.WaitAsync(ct);
        try { image = await ImagePreparation.PrepareAsync(file, o, ct); }
        finally { PrepareSlot.Release(); }
        if (await db.RecognitionJobs.AnyAsync(j => j.OwnerKind == RecognitionOwners.TakeoverSource && j.OwnerId == sourceId && j.ImageSha256 == image.Sha256, ct))
            throw new DomainException("Dieses Bild ist schon bei der Quelle.");
        var job = new RecognitionJob
        {
            OwnerKind = RecognitionOwners.TakeoverSource, OwnerId = sourceId, Purpose = RecognitionPurpose.MemberList, Status = RecognitionStatus.Uploaded,
            ImageSha256 = image.Sha256, ContentType = "image/jpeg", Width = image.Width, Height = image.Height, SizeBytes = image.Bytes.Length,
            UploadedAt = clock.GetUtcNow(), UploadedBy = actor.Name,
        };
        db.RecognitionJobs.Add(job);
        db.RecognitionImages.Add(new RecognitionImage { Id = job.Id, Bytes = image.Bytes });
        await db.SaveChangesAsync(ct);
        return Dto(job);
    }

    public async Task<List<RecognitionJobDto>> ListAsync(Guid sourceId, CancellationToken ct = default) =>
        (await db.RecognitionJobs.AsNoTracking().Where(j => j.OwnerKind == RecognitionOwners.TakeoverSource && j.OwnerId == sourceId).OrderBy(j => j.UploadedAt).ToListAsync(ct)).Select(Dto).ToList();

    public async Task<(byte[] Bytes, string ContentType)?> ImageAsync(Guid id, CancellationToken ct = default)
    {
        var job = await db.RecognitionJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id && j.OwnerKind == RecognitionOwners.TakeoverSource, ct);
        var bytes = job is null ? null : (await db.RecognitionImages.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, ct))?.Bytes;
        return bytes is null ? null : (bytes, job!.ContentType);
    }

    /// <summary>
    /// Releases the pictures the person marked, for the destination they saw. The conditions are checked here for a clear
    /// message and again by the gate before each request.
    /// </summary>
    public async Task<List<ReleaseResultDto>> ReleaseAsync(List<Guid>? ids, string? destination, CancellationToken ct = default)
    {
        var chosen = (ids ?? []).Distinct().ToList();
        if (chosen.Count == 0) throw new DomainException("Bitte markiere mindestens ein Bild.");
        if (chosen.Count > MaxRelease) throw new DomainException($"Es können höchstens {MaxRelease} Bilder auf einmal freigegeben werden.");
        if (destination != gate.Destination.Fingerprint) throw new DomainException("Das Ziel hat sich geändert oder wurde nicht bestätigt. Bitte lade die Seite neu und prüfe, wohin die Bilder gehen.");
        var missing = await gate.MissingAsync(ct);
        if (missing.Count > 0) throw new DomainException("Die Bilder können nicht freigegeben werden. Es fehlt: " + string.Join(", ", missing) + ".");

        var jobs = await db.RecognitionJobs.Where(j => chosen.Contains(j.Id) && j.OwnerKind == RecognitionOwners.TakeoverSource).ToListAsync(ct);
        var batch = chosen.Count > 1 ? Guid.NewGuid() : (Guid?)null;
        var now = clock.GetUtcNow();
        var results = new List<ReleaseResultDto>();
        var picked = new HashSet<string>();
        foreach (var id in chosen)
        {
            var job = jobs.SingleOrDefault(j => j.Id == id);
            string? why = job is null ? "Bild nicht gefunden"
                : job.Status is not (RecognitionStatus.Uploaded or RecognitionStatus.Failed) ? "Das Bild ist nicht freigebbar (schon freigegeben, gelesen oder übernommen)"
                : null;
            // A new release of this very image is a new decision; the same picture in another entry is not.
            // Also not while the same picture waits or is on its way under another entry, or twice in this very release.
            if (why is null && (!picked.Add(job!.ImageSha256) || await db.RecognitionJobs.AnyAsync(x => x.Id != id && x.ImageSha256 == job.ImageSha256
                && (x.SentAt != null || x.Status == RecognitionStatus.Released || x.Status == RecognitionStatus.Sending), ct)))
                why = "Dasselbe Bild wurde schon gesendet oder ist schon freigegeben";
            if (why is not null) { results.Add(new(id, false, why)); continue; }
            job!.Status = RecognitionStatus.Released;
            (job.ReleasedAt, job.ReleasedBy, job.ReleasedFor, job.BatchId) = (now, actor.Name, destination, batch);
            (job.Failure, job.Result, job.ClaimedAt, job.Attempts) = (RecognitionFailure.None, null, null, 0);
            results.Add(new(id, true, null));
        }
        await db.SaveChangesAsync(ct);
        return results;
    }

    /// <summary>Takes a picture out of the queue as long as no worker has taken it.</summary>
    public async Task WithdrawAsync(Guid id, CancellationToken ct = default)
    {
        var job = await FindAsync(id, ct);
        if (job.Status == RecognitionStatus.Sending) throw new DomainException("Das Bild wird gerade gesendet.");
        if (job.Status != RecognitionStatus.Released) throw new DomainException("Das Bild ist nicht freigegeben.");
        RecognitionProcessor.Unrelease(job, RecognitionFailure.None);
        await db.SaveChangesAsync(ct);
    }

    public async Task DiscardAsync(Guid id, CancellationToken ct = default)
    {
        var job = await FindAsync(id, ct);
        if (job.Status is RecognitionStatus.Sending or RecognitionStatus.Released) throw new DomainException("Das Bild ist in der Warteschlange. Bitte ziehe zuerst die Freigabe zurück.");
        db.RecognitionJobs.Remove(job);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A person confirms what is to be used: the values they send, which may differ from the suggestion or be typed from the
    /// picture without any suggestion. Only these values reach the staging area.
    /// </summary>
    public Task<ImportCounts> ConfirmAsync(Guid id, List<Dictionary<TakeoverField, string>>? rows, CancellationToken ct = default) => TakeoverModel.LockedAsync(db, async () =>
    {
        var job = await FindAsync(id, ct);
        if (job.Status is RecognitionStatus.Released or RecognitionStatus.Sending) throw new DomainException("Das Bild ist in der Warteschlange. Bitte warte auf das Ergebnis oder ziehe die Freigabe zurück.");
        if (job.Status == RecognitionStatus.Confirmed) throw new DomainException("Dieses Bild ist schon übernommen.");
        if (rows is null || rows.Count == 0) throw new DomainException("Bitte gib mindestens eine Person ein.");
        if (rows.Count > ClaudeRecognizer.MaxRows) throw new DomainException($"Es sind höchstens {ClaudeRecognizer.MaxRows} Zeilen auf einmal möglich.");
        if (rows.Any(r => r is null || r.Keys.Any(k => !Allowed.Contains(k)))) throw new DomainException("Dieses Feld kann hier nicht übernommen werden.");
        if (rows.SelectMany(r => r.Values).Any(v => v is null || v.Length > 300)) throw new DomainException("Ein Wert ist zu lang.");
        var counts = await takeover.StageRowsAsync(job.OwnerId, rows, ct);
        job.Status = RecognitionStatus.Confirmed;
        (job.ConfirmedAt, job.ConfirmedBy) = (clock.GetUtcNow(), actor.Name);
        // What was read is not needed any more: what a person confirmed is in the staging area, and the rest must not stay behind.
        job.Result = null;
        return counts;
    }, ct);

    /// <summary>The fields the recognition fills; nothing else is taken over from a picture.</summary>
    public static readonly HashSet<TakeoverField> Allowed =
    [
        TakeoverField.FirstName, TakeoverField.LastName, TakeoverField.Email, TakeoverField.Phone, TakeoverField.CallSign,
        TakeoverField.BirthDate, TakeoverField.Street, TakeoverField.PostalCode, TakeoverField.City, TakeoverField.EntryDate,
    ];

    private async Task<RecognitionJob> FindAsync(Guid id, CancellationToken ct) =>
        await db.RecognitionJobs.SingleOrDefaultAsync(j => j.Id == id && j.OwnerKind == RecognitionOwners.TakeoverSource, ct) ?? throw new DomainException("Bild nicht gefunden.");

    internal static RecognitionJobDto Dto(RecognitionJob j) =>
        new(j.Id, j.Status, j.Width, j.Height, j.SizeBytes, j.ImageSha256, j.UploadedAt, j.UploadedBy, j.ReleasedAt, j.ReleasedBy, j.SentAt, j.Model, j.Failure,
            j.Failure == RecognitionFailure.None ? null : RecognitionTexts.Failure(j.Failure),
            j.Status == RecognitionStatus.Done && j.Result is not null ? JsonSerializer.Deserialize<RecognitionResult>(j.Result, Json) : null);
}
