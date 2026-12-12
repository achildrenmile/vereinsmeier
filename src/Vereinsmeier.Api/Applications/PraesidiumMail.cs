using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

/// <summary>Recipients and logged sending for the mails around applications.</summary>
public sealed class PraesidiumMail(VereinsDb db, IMailSender mail, IOptions<ClubOptions> club, TimeProvider clock, IConfiguration config,
    ILogger<PraesidiumMail>? log = null)
{
    /// <summary>Link into the web app, e.g. Link("/antraege/…").</summary>
    public string Link(string path) => (config["PublicUrl"] ?? "http://localhost:5173").TrimEnd('/') + path;

    /// <summary>Everyone with a Präsidium function.</summary>
    public async Task<List<string>> AllAsync(CancellationToken ct = default) =>
        Valid((await FunctionsAsync(ct)).Select(x => x.Email));

    /// <summary>Präsident and Vizepräsidenten; Club:ApplicationNotificationEmails overrides them.</summary>
    public async Task<List<string>> DecidersAsync(CancellationToken ct = default)
    {
        if (club.Value.ApplicationNotificationEmails.Count > 0)
            return Valid(club.Value.ApplicationNotificationEmails);
        return Valid((await FunctionsAsync(ct)).Where(x => IsDecider(x.Function)).Select(x => x.Email));
    }

    /// <summary>
    /// Distinct plain addresses. Empty entries are dropped; invalid ones are skipped with a warning, because queueing
    /// a mail to them throws and one wrong entry must not stop the work that only wants to notify.
    /// </summary>
    public List<string> Valid(IEnumerable<string?> addresses)
    {
        var valid = new List<string>();
        var skipped = 0;
        foreach (var entry in addresses.Where(a => !string.IsNullOrWhiteSpace(a)))
        {
            if (MailboxAddress.TryParse(entry, out var parsed) && parsed.Address.IndexOf('@') > 0 && !parsed.Address.EndsWith('@')) valid.Add(parsed.Address);
            else skipped++;
        }
        if (skipped > 0) log?.LogWarning("{Count} invalid mail address(es) of the Präsidium skipped; check the members with a function and Club:ApplicationNotificationEmails", skipped);
        return valid.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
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
