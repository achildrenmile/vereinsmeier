using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Recognition;

/// <summary>
/// Works through the released pictures. One worker takes a picture by changing its row (a version check lets exactly one
/// win), and from then on the picture is not sent a second time without a new release, whatever happens.
/// </summary>
public sealed class RecognitionProcessor(VereinsDb db, RecognitionGate gate, ClaudeRecognizer recognizer, IOptions<RecognitionOptions> options, TimeProvider clock, ILogger<RecognitionProcessor> log)
{
    /// <summary>Housekeeping, then the ids of the pictures that wait. Withdrawing the approval empties the queue at once.</summary>
    public async Task<List<Guid>> NextAsync(int max, CancellationToken ct = default)
    {
        var o = options.Value;
        var now = clock.GetUtcNow();
        // A worker that died after taking a picture: whether it was sent is unknown, so it is not sent again.
        var staleBefore = now - TimeSpan.FromSeconds((o.TimeoutSeconds + 10 + o.RetryDelaySeconds) * Math.Max(1, o.MaxAttempts) + 60);
        foreach (var job in await db.RecognitionJobs.Where(j => j.Status == RecognitionStatus.Sending && j.ClaimedAt < staleBefore).ToListAsync(ct))
        {
            job.Status = RecognitionStatus.Failed;
            job.Failure = RecognitionFailure.Interrupted;
        }
        if ((await gate.MissingAsync(ct)).Count > 0)
        {
            // The queue stops at once; nothing that waits keeps its release.
            foreach (var job in await db.RecognitionJobs.Where(j => j.Status == RecognitionStatus.Released).ToListAsync(ct)) Unrelease(job, RecognitionFailure.Blocked);
            await SaveAsync(ct);
            return [];
        }
        await SaveAsync(ct);
        return await db.RecognitionJobs.AsNoTracking().Where(j => j.Status == RecognitionStatus.Released).OrderBy(j => j.ReleasedAt).Take(max).Select(j => j.Id).ToListAsync(ct);
    }

    /// <summary>Takes the waiting pictures one after the other. For tests and for a worker that needs no parallelism.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        var done = 0;
        foreach (var id in await NextAsync(options.Value.MaxParallel, ct))
            if (await ProcessAsync(id, ct)) done++;
        return done;
    }

    /// <summary>Returns false if another worker took the picture or it is not waiting any more.</summary>
    public async Task<bool> ProcessAsync(Guid id, CancellationToken ct = default)
    {
        var o = options.Value;
        var job = await db.RecognitionJobs.SingleOrDefaultAsync(j => j.Id == id && j.Status == RecognitionStatus.Released, ct);
        if (job is null) return false;
        job.Status = RecognitionStatus.Sending;
        job.ClaimedAt = clock.GetUtcNow();
        job.Attempts = 0;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(job).State = EntityState.Detached;
            return false;
        }

        for (var attempt = 1; attempt <= Math.Max(1, o.MaxAttempts); attempt++)
        {
            ClearedImage cleared;
            try
            {
                // Directly before the request, every time: the approval, the switch and the limits can change between two attempts.
                // This also notes the attempt on the job; a conflict there means somebody changed the job, and nothing is sent.
                cleared = await gate.ClearAsync(job, attempt, ct);
            }
            catch (RecognitionBlockedException blocked)
            {
                log.LogInformation("Image {Job} not sent: {Reason}", id, blocked.Failure);
                // Whoever stopped the sending may have changed the job meanwhile: continue from its current state, not from ours.
                db.ChangeTracker.Clear();
                if (await db.RecognitionJobs.SingleOrDefaultAsync(j => j.Id == id, ct) is not { } now || now.Status != RecognitionStatus.Sending) return true;
                if (blocked.Failure == RecognitionFailure.Blocked) Unrelease(now, RecognitionFailure.Blocked);
                else (now.Status, now.Failure) = (RecognitionStatus.Failed, blocked.Failure);
                await SaveAsync(ct);
                return true;
            }

            RecognizerReply reply;
            try
            {
                reply = await recognizer.RecognizeAsync(cleared, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Whatever went wrong, the job does not stay in "sending"; the cost stays reserved because it is not known.
                log.LogError("Image recognition of {Job} failed ({Type})", id, ex.GetType().Name);
                reply = new(RecognizerOutcome.Invalid, null, null, null, false);
            }
            await RecognitionLedger.SettleAsync(db, o, cleared, reply.InputTokens, reply.OutputTokens, arrivedWithoutCost: reply.ReachedProvider && reply.Outcome is not RecognizerOutcome.Ok, ct);
            (job.InputTokens, job.OutputTokens) = (reply.InputTokens, reply.OutputTokens);
            log.LogInformation("Image {Job} sent to model {Model} (attempt {Attempt}): {Outcome}, {In}/{Out} tokens", id, cleared.Model, attempt, reply.Outcome, reply.InputTokens, reply.OutputTokens);

            if (reply.Outcome == RecognizerOutcome.Ok)
            {
                (job.Status, job.Failure, job.Result) = (RecognitionStatus.Done, RecognitionFailure.None, JsonSerializer.Serialize(reply.Result, RecognitionService.Json));
                await SaveAsync(ct);
                return true;
            }
            if (reply.CanRetry && attempt < Math.Max(1, o.MaxAttempts))
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, o.RetryDelaySeconds)), clock, ct);
                continue;
            }
            (job.Status, job.Failure) = (reply.Outcome == RecognizerOutcome.Refused ? RecognitionStatus.Refused : RecognitionStatus.Failed, reply.Failure);
            await SaveAsync(ct);
            return true;
        }
        return true;
    }

    /// <summary>Back to "not released": the release does not count any more, and a new one is needed.</summary>
    internal static void Unrelease(RecognitionJob job, RecognitionFailure reason)
    {
        job.Status = RecognitionStatus.Uploaded;
        (job.ReleasedAt, job.ReleasedBy, job.ReleasedFor, job.BatchId, job.ClaimedAt) = (null, null, null, null, null);
        job.Failure = reason;
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { log.LogWarning("A recognition job was changed by somebody else; this change was dropped"); db.ChangeTracker.Clear(); }
    }
}

/// <summary>Runs <see cref="RecognitionProcessor"/> in the background (role "worker" or "all").</summary>
public sealed class RecognitionWorker(IServiceScopeFactory scopes, IOptions<RecognitionOptions> options, ILogger<RecognitionWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                List<Guid> ids;
                using (var scope = scopes.CreateScope()) ids = await scope.ServiceProvider.GetRequiredService<RecognitionProcessor>().NextAsync(Math.Max(1, options.Value.MaxParallel), stop);
                await Task.WhenAll(ids.Select(async id =>
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<RecognitionProcessor>().ProcessAsync(id, stop);
                }));
                if (ids.Count > 0) continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Only the type: the text of an exception could quote the request or the key.
                log.LogError("Image recognition failed ({Type})", ex.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.Value.PollSeconds)), stop); }
            catch (OperationCanceledException) { }
        }
    }
}
