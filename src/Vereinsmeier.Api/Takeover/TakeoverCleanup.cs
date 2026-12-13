using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Recognition;

namespace Vereinsmeier.Api.Takeover;

/// <summary>Deletes staging data. Uploaded files are not part of it: they are never stored.</summary>
public sealed class TakeoverCleanup(VereinsDb db, IOptions<ClubOptions> club)
{
    /// <summary>When everything is deleted: the retention period after the last import. Null without staging data.</summary>
    public static DateTimeOffset? DeletesAt(IEnumerable<TakeoverSource> sources, TakeoverOptions options)
    {
        var all = sources.ToList();
        // Entries by the persons themselves do not prolong the period; a source without import counts from its creation.
        var last = all.Where(s => s.Kind != TakeoverSourceKind.Completion).Select(s => (DateTimeOffset?)(s.LastImportAt ?? s.CreatedAt)).Max()
            ?? all.Select(s => (DateTimeOffset?)s.CreatedAt).Max();
        return last?.AddDays(Math.Max(1, options.RetentionDays));
    }

    /// <summary>Everything, at once and without a trace except the redacted audit entries.</summary>
    public Task<int> DeleteAllAsync(CancellationToken ct = default) => TakeoverModel.LockedAsync(db, () => DeleteAllAsync(db, ct), ct);

    /// <summary>Call under the lock; the caller saves.</summary>
    public static async Task<int> DeleteAllAsync(VereinsDb db, CancellationToken ct)
    {
        await DeleteMailsAsync(db, await db.TakeoverInvitations.Select(i => i.Id).ToListAsync(ct), ct);
        var persons = await db.TakeoverPersons.ToListAsync(ct);
        db.TakeoverRejections.RemoveRange(await db.TakeoverRejections.ToListAsync(ct));
        db.TakeoverInvitations.RemoveRange(await db.TakeoverInvitations.ToListAsync(ct));
        db.TakeoverRows.RemoveRange(await db.TakeoverRows.ToListAsync(ct));
        db.TakeoverPersons.RemoveRange(persons);
        // The pictures and what was read from them go with the batch (UC-T-05); their images follow by cascade.
        db.RecognitionJobs.RemoveRange(await db.RecognitionJobs.Where(j => j.OwnerKind == RecognitionOwners.TakeoverSource).ToListAsync(ct));
        db.TakeoverSources.RemoveRange(await db.TakeoverSources.ToListAsync(ct));
        return persons.Count;
    }

    /// <summary>Deletes one source with its rows, and the persons of whom nothing else is known.</summary>
    public Task DeleteSourceAsync(Guid id, CancellationToken ct = default) => TakeoverModel.LockedAsync(db, async () =>
    {
        var state = await TakeoverState.LoadAsync(db, club.Value, ct);
        var source = state.Sources.GetValueOrDefault(id) ?? throw new DomainException("Quelle nicht gefunden.");
        var rows = state.Rows.Where(r => r.SourceId == id).ToList();
        var rowIds = rows.Select(r => r.Id).ToHashSet();
        var kept = state.Rows.Where(r => r.SourceId != id).Select(r => r.PersonId).ToHashSet();
        bool Empty(TakeoverPerson p) => state.Group(p).All(x => !kept.Contains(x.Id));
        var gone = state.Persons.Values.Where(Empty).ToList();
        var goneIds = gone.Select(p => p.Id).ToHashSet();

        db.TakeoverRejections.RemoveRange(state.Rejections.Where(r => rowIds.Contains(r.RowId) || (r.Target == TakeoverTarget.Row && rowIds.Contains(r.TargetId))));
        var invitations = state.Invitations.Where(i => goneIds.Contains(i.PersonId)).ToList();
        await DeleteMailsAsync(db, invitations.Select(i => i.Id).ToList(), ct);
        db.TakeoverInvitations.RemoveRange(invitations);
        db.TakeoverRows.RemoveRange(rows);
        db.RecognitionJobs.RemoveRange(await db.RecognitionJobs.Where(j => j.OwnerKind == RecognitionOwners.TakeoverSource && j.OwnerId == id).ToListAsync(ct));
        foreach (var p in state.Persons.Values.Where(p => p.HouseholdPersonId is { } h && goneIds.Contains(h) && !goneIds.Contains(p.Id))) p.HouseholdPersonId = null;
        db.TakeoverPersons.RemoveRange(gone);
        db.TakeoverSources.Remove(source);
    }, ct);

    /// <summary>
    /// Empties a finished person. The hashed row keys stay until the end of the period, so that the same file does not
    /// bring the person back.
    /// </summary>
    public static async Task FinishAsync(VereinsDb db, TakeoverState state, TakeoverPerson root, Guid? memberId, CancellationToken ct)
    {
        var rows = state.RowsOf(root);
        var rowIds = rows.Select(r => r.Id).ToHashSet();
        foreach (var r in state.Rejections.Where(r => db.Entry(r).State != EntityState.Deleted).ToList())
        {
            var own = rowIds.Contains(r.RowId);
            if (!own && !(r.Target == TakeoverTarget.Row && rowIds.Contains(r.TargetId))) continue;
            // "Not the same person as this one" now means "not the same person as the new member".
            var other = own ? r.TargetId : r.RowId;
            if (r.Target == TakeoverTarget.Row && memberId is { } m && !rowIds.Contains(other) && state.Rows.Any(x => x.Id == other && x.Data != "{}"))
                if (!state.Rejections.Any(x => x.RowId == other && x.Target == TakeoverTarget.Member && x.TargetId == m))
                {
                    var moved = new TakeoverRejection { RowId = other, Target = TakeoverTarget.Member, TargetId = m, At = r.At, By = r.By };
                    db.TakeoverRejections.Add(moved);
                    state.Rejections.Add(moved);
                }
            db.TakeoverRejections.Remove(r);
        }
        var invitations = state.InvitationsOf(root);
        await DeleteMailsAsync(db, invitations.Select(i => i.Id).ToList(), ct);
        db.TakeoverInvitations.RemoveRange(invitations);

        foreach (var row in rows) (row.Data, row.ContentHash) = ("{}", "");
        foreach (var p in state.Group(root))
        {
            p.Status = TakeoverStatus.Done;
            p.Note = null;
            p.Choices = "{}";
            p.MemberId = memberId;
            p.ApplicationId = null;
            p.ExemptionProofUntil = null;
            p.HouseholdPersonId = null;
            p.HouseholdMemberId = null;
        }
    }

    /// <summary>Makes links unusable: a mail still waiting is not sent, and the token disappears from the sent one.</summary>
    public static async Task RevokeAsync(VereinsDb db, IEnumerable<TakeoverInvitation> invitations, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var i in invitations.Where(i => i.RevokedAt is null && i.CompletedAt is null).ToList())
        {
            i.RevokedAt = now;
            i.Answers = null;
            await db.OutboxMails.Where(m => m.RelatedId == i.Id && m.Status != OutboxStatus.Sent).ExecuteDeleteAsync(ct);
            await ClearTokenAsync(db, i.Id, null, ct);
        }
    }

    public static Task ClearTokenAsync(VereinsDb db, Guid invitationId, string? kind, CancellationToken ct) =>
        db.OutboxMails.Where(m => m.RelatedId == invitationId && (kind == null || m.Kind == kind))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Body, TakeoverCompletion.UsedLinkBody), ct);

    /// <summary>The outbox first: a mail being sent right now holds its row and writes its log entry before it lets go.</summary>
    private static async Task DeleteMailsAsync(VereinsDb db, List<Guid> invitationIds, CancellationToken ct)
    {
        await db.OutboxMails.Where(m => m.RelatedId != null && invitationIds.Contains(m.RelatedId.Value)).ExecuteDeleteAsync(ct);
        await db.SentMails.Where(m => m.RelatedId != null && invitationIds.Contains(m.RelatedId.Value)).ExecuteDeleteAsync(ct);
    }
}

/// <summary>Deletes the staging area at the end of its period, and unconfirmed entries whose link has expired.</summary>
public sealed class TakeoverDeletionJob(VereinsDb db, IOptions<ClubOptions> club, TimeProvider clock) : IDailyMemberJob
{
    public string Name => "takeover-deletion";

    public Task<int> RunAsync(CancellationToken ct = default) => TakeoverModel.LockedAsync(db, async () =>
    {
        var now = clock.GetUtcNow();
        var sources = await db.TakeoverSources.AsNoTracking().ToListAsync(ct);
        if (TakeoverCleanup.DeletesAt(sources, club.Value.Takeover) is { } end && end <= now) return await TakeoverCleanup.DeleteAllAsync(db, ct);
        await TakeoverCleanup.RevokeAsync(db, await db.TakeoverInvitations.Where(i => i.RevokedAt == null && i.CompletedAt == null && i.ExpiresAt <= now).ToListAsync(ct), now, ct);
        return 0;
    }, ct);
}
