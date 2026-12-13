using System.Globalization;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Receipts;

/// <param name="Failed">Moved to the folder for failed messages, or left in the inbox after an outage.</param>
public sealed record MailboxRunResult(int Messages, int Receipts, int Duplicates, int Ignored, int Failed = 0);

/// <summary>
/// Polls the receipt mailbox: every message from a whitelisted sender is turned into receipts,
/// answered with a short confirmation and moved to the processed folder. Unknown senders are
/// moved without reply (no backscatter). A message that cannot be processed goes to a folder of its own
/// and never stops the others; during an outage of database or storage messages stay in the inbox.
/// </summary>
public sealed class ReceiptMailbox(IServiceScopeFactory scopes, IOptions<MailOptions> options, TimeProvider clock, ILogger<ReceiptMailbox> log)
{
    private const int MaxRepliesPerDay = 30;
    private const long MinInlineBytes = 20 * 1024;
    private static readonly HeaderId[] Headers = [HeaderId.From, HeaderId.Subject, HeaderId.MessageId, HeaderId.AutoSubmitted, HeaderId.AuthenticationResults];

    /// <summary>Messages that failed and are still in the inbox. They come last, so that they cannot hold up new ones.</summary>
    private readonly HashSet<uint> postponed = [];

    private sealed record Folders(IMailFolder Inbox, IMailFolder? Processed, IMailFolder? Failed);

    private sealed record Outcome(int Receipts = 0, int Duplicates = 0, bool Ignored = false, bool Failed = false);

    public async Task<MailboxRunResult> RunOnceAsync(CancellationToken ct = default)
    {
        var o = options.Value;
        using var imap = new ImapClient();
        await imap.ConnectAsync(o.ReceiptImapHost, o.ReceiptImapPort, o.AllowInsecure ? SecureSocketOptions.None : SecureSocketOptions.SslOnConnect, ct);
        await imap.AuthenticateAsync(o.ReceiptImapUser, o.ReceiptImapPassword, ct);
        var inbox = imap.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadWrite, ct);
        var folders = new Folders(inbox, await FolderAsync(imap, o.ReceiptProcessedFolder, ct), await FolderAsync(imap, o.ReceiptFailedFolder, ct));

        int messages = 0, receipts = 0, duplicates = 0, ignored = 0, failed = 0;
        var uids = await inbox.SearchAsync(SearchQuery.All, ct);
        postponed.IntersectWith(uids.Select(u => u.Id));
        foreach (var uid in uids.OrderBy(u => postponed.Contains(u.Id)).ToList())
        {
            messages++;
            try
            {
                var r = await ProcessAsync(folders, uid, o, ct);
                receipts += r.Receipts;
                duplicates += r.Duplicates;
                if (r.Ignored) ignored++;
                if (r.Failed) failed++;
                else postponed.Remove(uid.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed++;
                postponed.Add(uid.Id);
                log.LogError("Receipt mail {Uid} stays in the inbox and is tried again: {Error}", uid.Id, LogText.Describe(ex));
                // Without mail server or database nothing can be done for the other messages either.
                if (!imap.IsConnected || !imap.IsAuthenticated) throw;
                await RequireDatabaseAsync(ct);
            }
        }
        await imap.DisconnectAsync(true, ct);
        return new(messages, receipts, duplicates, ignored, failed);
    }

    private async Task<Outcome> ProcessAsync(Folders folders, UniqueId uid, MailOptions o, CancellationToken ct)
    {
        // Size and sender first: a stranger's message is never loaded.
        var summary = (await folders.Inbox.FetchAsync([uid], new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Size, Headers), ct)).FirstOrDefault();
        if (summary is null) return new(); // removed by somebody else
        var headers = summary.Headers ?? [];
        var sender = ReceiptSender.From(headers);
        if (sender is null || !ReceiptRules.IsWhitelisted(sender, o.ReceiptSenderWhitelist))
        {
            log.LogWarning("Receipt mail {Uid} from non-whitelisted sender ignored", uid.Id);
            await MoveAsync(folders.Inbox, uid, folders.Processed, ct);
            return new(Ignored: true);
        }
        if (!string.IsNullOrWhiteSpace(o.ReceiptAuthServId) && !ReceiptSender.IsConfirmed(headers, sender, o.ReceiptAuthServId))
        {
            // No reply: the person whose address this is probably did not write it.
            log.LogWarning("Receipt mail {Uid} ignored: the mail server {Server} did not confirm the sender", uid.Id, o.ReceiptAuthServId);
            return await SetAsideAsync(folders, uid, ct);
        }

        var reply = new Reply(sender, headers);
        var lines = new List<string>();
        if (summary.Size > o.ReceiptMaxMessageMegabytes * 1024L * 1024)
        {
            log.LogWarning("Receipt mail {Uid} not read: {Size} bytes", uid.Id, summary.Size);
            await ReplyAsync(reply, [$"✗ Die Nachricht ist größer als {o.ReceiptMaxMessageMegabytes} MB und wurde nicht gelesen. Bitte die Belege einzeln schicken."], ct);
            return await SetAsideAsync(folders, uid, ct);
        }

        int receipts = 0, duplicates = 0;
        var failed = false;
        var heicHint = false;
        try
        {
            var msg = await folders.Inbox.GetMessageAsync(uid, ct);
            var files = Files(msg);
            foreach (var part in files.Take(o.ReceiptMaxAttachments))
            {
                var name = ReceiptFiles.Line(part.FileName, 120) ?? "Anhang ohne Namen";
                try
                {
                    var result = await IngestAsync(part, sender, msg.Subject, ct);
                    if (result.Rejected is not null) lines.Add("✗ " + result.Rejected);
                    else if (result.Duplicate) { duplicates++; lines.Add($"= {name}: bereits vorhanden"); }
                    else
                    {
                        receipts++;
                        lines.Add(Line(name, result.Receipt!));
                        if (!heicHint && NeedsHeicHint(result.Receipt!)) { heicHint = true; lines.Add(HeicHint); }
                    }
                }
                catch (Exception ex) when (ReceiptFailure.IsCausedByMessage(ex))
                {
                    failed = true;
                    log.LogError("Attachment of receipt mail {Uid} could not be processed: {Error}", uid.Id, LogText.Describe(ex));
                    lines.Add($"✗ {name}: konnte nicht verarbeitet werden. Bitte in der App hochladen.");
                }
            }
            if (files.Count == 0) lines.Add("Kein Anhang gefunden. Bitte das Foto oder PDF als Anhang schicken.");
            if (files.Count > o.ReceiptMaxAttachments)
            {
                failed = true;
                lines.Add($"✗ Nur die ersten {o.ReceiptMaxAttachments} Anhänge wurden übernommen. Bitte die übrigen noch einmal schicken.");
            }
        }
        catch (Exception ex) when (ReceiptFailure.IsCausedByMessage(ex))
        {
            failed = true;
            log.LogError("Receipt mail {Uid} could not be read: {Error}", uid.Id, LogText.Describe(ex));
            lines.Add("✗ Die Nachricht konnte nicht gelesen werden. Bitte die Belege in der App hochladen.");
        }

        await ReplyAsync(reply, lines, ct);
        if (failed) return await SetAsideAsync(folders, uid, ct) with { Receipts = receipts, Duplicates = duplicates };
        await MoveAsync(folders.Inbox, uid, folders.Processed, ct);
        return new(receipts, duplicates);
    }

    private static List<MimePart> Files(MimeMessage msg)
    {
        var files = msg.Attachments.OfType<MimePart>().Where(p => p.Content is not null).ToList();
        // Some mail apps send photos inline without the attachment disposition.
        // Small inline images are usually signature logos and are skipped.
        files.AddRange(msg.BodyParts.OfType<MimePart>()
            .Where(p => p.Content is not null && !files.Contains(p)
                && (p.ContentType.IsMimeType("image", "*") || p.ContentType.IsMimeType("application", "pdf"))
                && Decode(p).Length >= MinInlineBytes));
        return files;
    }

    private static byte[] Decode(MimePart part)
    {
        using var ms = new MemoryStream();
        part.Content!.DecodeTo(ms);
        return ms.ToArray();
    }

    /// <summary>An own scope per file: a save that failed must not be repeated with the next file.</summary>
    private async Task<IngestResult> IngestAsync(MimePart part, string sender, string? subject, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReceiptService>()
            .IngestAsync(new IncomingFile(part.FileName ?? "beleg", part.ContentType.MimeType, Decode(part)), ReceiptSource.Mail, sender, subject, ct);
    }

    /// <summary>Photos in HEIC (iPhone default) are filed but not read by text recognition (ADR 0004); the sender is told once per message.</summary>
    public const string HeicHint = "Hinweis: Fotos im Format HEIC (Standard am iPhone) kann die App nicht automatisch auslesen. Schreibe Lieferant und Betrag in den Betreff oder schicke das Foto als JPEG (iPhone: Einstellungen > Kamera > Formate > Maximale Kompatibilität).";

    public static bool NeedsHeicHint(Receipt r) => r.ContentType == "image/heic" && (r.SuggestedAmount is null || r.SuggestedSupplier is null);

    private static string Line(string name, Receipt r) =>
        $"✓ {name}: erfasst" + (r.SuggestedAmount is { } a ? $", Vorschlag {a.ToString("0.00", CultureInfo.GetCultureInfo("de-AT"))} €" : "")
            + (r.SuggestedSupplier is { } s ? $", {s}" : "");

    private sealed record Reply(string To, HeaderList Headers)
    {
        public string Subject => "Re: " + (ReceiptFiles.Line(Headers[HeaderId.Subject], 200) ?? "Beleg");

        /// <summary>Null if the id could not be written into the reply.</summary>
        public string? MessageId =>
            Headers[HeaderId.MessageId] is { Length: <= 500 } raw && MimeKit.Utils.MimeUtils.EnumerateReferences(raw).FirstOrDefault() is { Length: > 0 } id ? id : null;
    }

    /// <summary>Queues the answer once per message, also if the message is processed again after an outage.</summary>
    private async Task ReplyAsync(Reply reply, List<string> lines, CancellationToken ct)
    {
        if (ReceiptSender.IsAutomatic(reply.Headers)) return;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
        var id = reply.MessageId;
        if (id is not null && await db.OutboxMails.AnyAsync(m => m.InReplyTo == id && m.To == reply.To, ct)) return;
        var since = clock.GetUtcNow().AddDays(-1);
        if (await db.OutboxMails.CountAsync(m => m.To == reply.To && m.Subject.StartsWith("Re: ") && m.CreatedAt > since, ct) >= MaxRepliesPerDay)
        {
            log.LogWarning("Receipt mail not answered: this sender already got {Count} replies within a day", MaxRepliesPerDay);
            return;
        }
        await scope.ServiceProvider.GetRequiredService<IMailSender>().SendAsync(reply.To, reply.Subject,
            "Danke, deine Nachricht ist eingegangen:\n\n" + string.Join('\n', lines) +
            "\n\nDer Kassier prüft und bestätigt die Zuordnung in vereinsmeier." +
            "\nTipp: Lieferant und Betrag in den Betreff schreiben, z. B. \"Baumarkt 12,90\".",
            inReplyTo: id, ct: ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task RequireDatabaseAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (!await scope.ServiceProvider.GetRequiredService<VereinsDb>().Database.CanConnectAsync(ct))
            throw new IOException("The database cannot be reached; the messages stay in the inbox.");
    }

    private static async Task<IMailFolder?> FolderAsync(ImapClient imap, string name, CancellationToken ct)
    {
        var root = imap.GetFolder(imap.PersonalNamespaces[0]);
        var existing = (await root.GetSubfoldersAsync(false, ct)).FirstOrDefault(f => f.Name == name);
        if (existing is not null) return existing;
        try { return await root.CreateAsync(name, true, ct); }
        catch (ImapCommandException) { return null; } // the server does not allow it
    }

    private static async Task MoveAsync(IMailFolder inbox, UniqueId uid, IMailFolder? target, CancellationToken ct)
    {
        if (target is not null) await inbox.MoveToAsync(uid, target, ct);
        else await inbox.AddFlagsAsync(uid, MessageFlags.Deleted, true, ct);
        if (target is null) await inbox.ExpungeAsync(ct);
    }

    /// <summary>Moves the message to the folder for failed ones. Without that folder it stays; it is never deleted.</summary>
    private async Task<Outcome> SetAsideAsync(Folders folders, UniqueId uid, CancellationToken ct)
    {
        if (folders.Failed is not null) await folders.Inbox.MoveToAsync(uid, folders.Failed, ct);
        else postponed.Add(uid.Id);
        return new(Failed: true);
    }
}

public sealed class ReceiptMailboxWorker(ReceiptMailbox mailbox, IOptions<MailOptions> options, ILogger<ReceiptMailboxWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrEmpty(options.Value.ReceiptImapHost))
        {
            log.LogInformation("Receipt mailbox not configured; worker idle.");
            return;
        }
        if (string.IsNullOrWhiteSpace(options.Value.ReceiptAuthServId))
            log.LogWarning("Mail:ReceiptAuthServId is not set. Set the name of the own mail server, so that only confirmed senders count (ADR 0004).");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var r = await mailbox.RunOnceAsync(stoppingToken);
                if (r.Messages > 0) log.LogInformation("Receipt mailbox: {Messages} mails, {Receipts} new, {Duplicates} duplicates, {Ignored} ignored, {Failed} failed",
                    r.Messages, r.Receipts, r.Duplicates, r.Ignored, r.Failed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError("Receipt mailbox poll failed: {Error}", LogText.Describe(ex));
            }
            await Task.Delay(TimeSpan.FromSeconds(options.Value.ReceiptPollSeconds), stoppingToken);
        }
    }
}
