using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.CircularMails;

/// <summary>Circular mails in the GDPR export and the anonymisation of a member.</summary>
public static class CircularMailPersonalData
{
    public const string RemovedText = "(Text entfernt, weil eine der angesprochenen Personen anonymisiert wurde)";

    /// <summary>For the export: which circular mails were sent to the member.</summary>
    public static async Task<object> ExportAsync(VereinsDb db, Member member, CancellationToken ct)
    {
        var (id, own) = (member.Id, CircularMailAudience.Own(member));
        var rows = await (from r in db.CircularRecipients.AsNoTracking()
                          where r.MemberIds.Contains(id)
                          join c in db.CircularMails.AsNoTracking() on r.CircularMailId equals c.Id
                          orderby c.SentAt
                          select new { c.Subject, c.Kind, c.SentAt, r.Address, r.StoppedReason }).ToListAsync(ct);
        return rows.Select(r => new { r.Subject, Kind = r.Kind.ToString(), r.SentAt, To = r.Address == own ? r.Address : "andere Adresse", notSent = r.StoppedReason }).ToList();
    }

    /// <summary>For the export: when the accounts of the member sent test mails within the last day.</summary>
    public static Task<List<DateTimeOffset>> TestMailsAsync(VereinsDb db, Guid memberId, CancellationToken ct) =>
        db.CircularTestMails.AsNoTracking().Where(t => db.AccountLinks.Any(l => l.MemberId == memberId && l.Subject == t.AccountId)).OrderBy(t => t.At).Select(t => t.At).ToListAsync(ct);

    /// <summary>
    /// Part of the anonymisation, in the transaction and the save of the caller. A list entry of this person alone, or with the
    /// address of this person, goes together with its mail. If the mail also reached others, only the reference and the text
    /// with the name go.
    /// </summary>
    /// <param name="sharedAddress">Others use the address as well.</param>
    public static async Task AnonymiseAsync(VereinsDb db, Guid memberId, string email, bool sharedAddress, CancellationToken ct)
    {
        await CircularMailMapping.LockAsync(db, ct);
        // The links are removed in the save of the caller, so they can still be read here.
        await db.CircularTestMails.Where(t => db.AccountLinks.Any(l => l.MemberId == memberId && l.Subject == t.AccountId)).ExecuteDeleteAsync(ct);
        var address = sharedAddress ? "" : email.Trim().ToLowerInvariant();
        foreach (var r in await db.CircularRecipients.Where(r => r.MemberIds.Contains(memberId) || (address != "" && r.Address == address)).ToListAsync(ct))
        {
            r.MemberIds = r.MemberIds.Where(m => m != memberId).ToList();
            if (r.MemberIds.Count == 0 || r.Address == address)
            {
                if (r.OutboxMailId is { } own)
                {
                    await db.OutboxMails.Where(m => m.Id == own).ExecuteDeleteAsync(ct);
                    await db.SentMails.Where(m => m.OutboxMailId == own).ExecuteDeleteAsync(ct);
                }
                db.CircularRecipients.Remove(r);
            }
            else if (r.OutboxMailId is { } shared)
            {
                // Not delivered yet: the text names the person, so it does not go out any more.
                if (await db.OutboxMails.Where(m => m.Id == shared && m.Status != OutboxStatus.Sent).ExecuteDeleteAsync(ct) > 0)
                    (r.OutboxMailId, r.StoppedReason) = (null, CircularMailDelivery.NoMember);
                else await db.OutboxMails.Where(m => m.Id == shared).ExecuteUpdateAsync(u => u.SetProperty(m => m.Body, RemovedText), ct);
            }
        }
        foreach (var c in await db.CircularMails.Where(c => c.AddedMemberIds.Contains(memberId) || c.RemovedMemberIds.Contains(memberId)).ToListAsync(ct))
        {
            c.AddedMemberIds = c.AddedMemberIds.Where(m => m != memberId).ToList();
            c.RemovedMemberIds = c.RemovedMemberIds.Where(m => m != memberId).ToList();
        }
    }
}

/// <summary>
/// Daily job: after the period the recipient list, the single mails and their log entries go; text, sender, time and numbers
/// stay in the archive. Drafts nobody touched for that long are deleted.
/// </summary>
public sealed class CircularMailDeletionJob(VereinsDb db, IOptionsSnapshot<ClubOptions> club, TimeProvider clock) : IDailyMemberJob
{
    public string Name => "circular-mail-deletion";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        var months = Math.Max(1, club.Value.CircularMail.RecipientRetentionMonths);
        bool Over(DateTimeOffset t) => ClubTime.Date(t).AddMonths(months) <= today;

        // Only the last hour counts for the limit.
        var yesterday = clock.GetUtcNow().AddDays(-1);
        await db.CircularTestMails.Where(t => t.At < yesterday).ExecuteDeleteAsync(ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await CircularMailMapping.LockAsync(db, ct);
        var open = await db.CircularMails.Where(c => c.RecipientsDeletedAt == null).ToListAsync(ct);
        var sent = open.Where(c => c.SentAt is { } at && Over(at)).ToList();
        var drafts = open.Where(c => c.Status == CircularMailStatus.Draft && Over(c.UpdatedAt)).ToList();
        if (sent.Count + drafts.Count == 0) return 0;

        var ids = sent.Select(c => c.Id).ToList();
        db.CircularRecipients.RemoveRange(await db.CircularRecipients.Where(r => ids.Contains(r.CircularMailId)).ToListAsync(ct));
        // Also the test mails.
        await db.OutboxMails.Where(m => m.RelatedId != null && ids.Contains(m.RelatedId.Value)).ExecuteDeleteAsync(ct);
        await db.SentMails.Where(m => m.RelatedId != null && ids.Contains(m.RelatedId.Value)).ExecuteDeleteAsync(ct);
        foreach (var c in sent)
        {
            (c.AddedMemberIds, c.RemovedMemberIds) = ([], []);
            c.RecipientsDeletedAt = clock.GetUtcNow();
        }
        await CircularMailService.RemoveDraftsAsync(db, drafts, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return sent.Count + drafts.Count;
    }
}
