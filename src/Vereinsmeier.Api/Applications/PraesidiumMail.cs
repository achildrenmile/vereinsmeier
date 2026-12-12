using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

/// <summary>Recipients and logged sending for the mails around applications.</summary>
public sealed class PraesidiumMail(VereinsDb db, IMailSender mail, IOptions<ClubOptions> club, TimeProvider clock, IConfiguration config)
{
    /// <summary>Link into the web app, e.g. Link("/antraege/…").</summary>
    public string Link(string path) => (config["PublicUrl"] ?? "http://localhost:5173").TrimEnd('/') + path;

    /// <summary>Everyone with a Präsidium function.</summary>
    public async Task<List<string>> AllAsync(CancellationToken ct = default) =>
        (await FunctionsAsync(ct)).Select(x => x.Email).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Präsident and Vizepräsidenten; Club:ApplicationNotificationEmails overrides them.</summary>
    public async Task<List<string>> DecidersAsync(CancellationToken ct = default)
    {
        if (club.Value.ApplicationNotificationEmails.Count > 0)
            return club.Value.ApplicationNotificationEmails.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (await FunctionsAsync(ct)).Where(x => IsDecider(x.Function)).Select(x => x.Email).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>"Präsident", "Präsidentin", "Vizepräsident", "1. Vizepräsidentin", …</summary>
    public static bool IsDecider(string function) => function.Contains("präsident", StringComparison.OrdinalIgnoreCase);

    private async Task<List<(string Email, string Function)>> FunctionsAsync(CancellationToken ct) =>
        (await db.Members.Where(m => m.Status == MemberStatus.Active && m.PraesidiumFunction != null && m.Email != "")
            .OrderBy(m => m.Number).Select(m => new { m.Email, m.PraesidiumFunction }).ToListAsync(ct))
        .Select(m => (m.Email, m.PraesidiumFunction!)).ToList();

    /// <summary>Queues the mail and its <see cref="SentMail"/> entry; both are stored by the caller's SaveChanges.</summary>
    public async Task QueueAsync(string to, string subject, string body, string kind, Guid relatedId,
        IEnumerable<(string Name, byte[] Content, string ContentType)>? attachments = null, CancellationToken ct = default)
    {
        await mail.SendAsync(to, subject, body, attachments, ct: ct);
        db.SentMails.Add(new SentMail { At = clock.GetUtcNow(), To = to, Subject = subject, Kind = kind, RelatedId = relatedId });
    }
}
