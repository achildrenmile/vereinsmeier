using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.CircularMails;

/// <summary>
/// Checks a circular mail right before its delivery. Hours can pass between sending and delivery because of the sending
/// limit; somebody who left the club or switched the mails off meanwhile does not get it any more.
/// </summary>
public static class CircularMailDelivery
{
    public const string NoMember = "nicht mehr Mitglied";
    public const string NotWanted = "inzwischen abbestellt oder Einwilligung widerrufen";
    public const string Changed = "E-Mail-Adresse hat sich geändert";

    /// <summary>
    /// The shared attachments, or null if the mail must not go out; then it is removed from the outbox and the reason is kept
    /// with the recipient. A corrected address of the member is used. The caller saves.
    /// </summary>
    public static async Task<List<OutboxAttachment>?> PrepareAsync(VereinsDb db, OutboxMail mail, CancellationToken ct)
    {
        var recipient = await db.CircularRecipients.SingleOrDefaultAsync(r => r.OutboxMailId == mail.Id, ct);
        var circular = await db.CircularMails.AsNoTracking().SingleOrDefaultAsync(c => c.Id == mail.CircularMailId, ct);
        if (recipient is null || circular is null)
        {
            db.OutboxMails.Remove(mail);
            return null;
        }
        var active = await CircularMailAudience.ActiveAsync(db, ct);
        var consents = circular.Kind == CircularMailKind.Advertising ? await CircularMailAudience.ConsentsAsync(db, ct) : [];
        var now = CircularMailAudience.Resolve(circular.Kind, active, recipient.MemberIds.ToHashSet(), consents);
        if (now.Mails.All(m => m.Address != recipient.Address))
        {
            var moved = now.Mails.Count == 1 && now.LeftOut == 0 && now.Unreachable.Count == 0 ? now.Mails[0].Address : null;
            if (moved is null || await db.CircularRecipients.AnyAsync(r => r.CircularMailId == circular.Id && r.Address == moved, ct))
            {
                recipient.StoppedReason = now.Mails.Count + now.Unreachable.Count > 0 ? Changed : now.LeftOut > 0 ? NotWanted : NoMember;
                recipient.OutboxMailId = null;
                db.OutboxMails.Remove(mail);
                return null;
            }
            recipient.Address = mail.To = moved;
        }
        return (await db.CircularAttachments.AsNoTracking().Where(a => a.CircularMailId == circular.Id).OrderBy(a => a.Position).ToListAsync(ct))
            .Select(a => new OutboxAttachment { Name = a.Name, ContentType = a.ContentType, Content = a.Content }).ToList();
    }
}
