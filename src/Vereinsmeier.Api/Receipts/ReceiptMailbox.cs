using System.Globalization;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Receipts;

public sealed record MailboxRunResult(int Messages, int Receipts, int Duplicates, int Ignored);

/// <summary>
/// Polls the receipt mailbox: every message from a whitelisted sender is turned into receipts,
/// answered with a short confirmation and moved to the processed folder. Unknown senders are
/// moved without reply (no backscatter).
/// </summary>
public sealed class ReceiptMailbox(IServiceScopeFactory scopes, IOptions<MailOptions> options, ILogger<ReceiptMailbox> log)
{
    public async Task<MailboxRunResult> RunOnceAsync(CancellationToken ct = default)
    {
        var o = options.Value;
        using var imap = new ImapClient();
        await imap.ConnectAsync(o.ReceiptImapHost, o.ReceiptImapPort, o.AllowInsecure ? SecureSocketOptions.None : SecureSocketOptions.SslOnConnect, ct);
        await imap.AuthenticateAsync(o.ReceiptImapUser, o.ReceiptImapPassword, ct);
        var inbox = imap.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadWrite, ct);
        var processed = await ProcessedFolderAsync(imap, o.ReceiptProcessedFolder, ct);

        int messages = 0, receipts = 0, duplicates = 0, ignored = 0;
        foreach (var uid in await inbox.SearchAsync(SearchQuery.All, ct))
        {
            var msg = await inbox.GetMessageAsync(uid, ct);
            messages++;
            var sender = msg.From.Mailboxes.FirstOrDefault()?.Address;
            if (!ReceiptRules.IsWhitelisted(sender, o.ReceiptSenderWhitelist))
            {
                log.LogWarning("Receipt mail from non-whitelisted sender ignored");
                ignored++;
                await MoveAsync(inbox, uid, processed, ct);
                continue;
            }

            var lines = new List<string>();
            await using (var scope = scopes.CreateAsyncScope())
            {
                var service = scope.ServiceProvider.GetRequiredService<ReceiptService>();
                var files = msg.Attachments.OfType<MimePart>().ToList();
                // Some mail apps send photos inline without the attachment disposition.
                // Small inline images are usually signature logos and are skipped.
                files.AddRange(msg.BodyParts.OfType<MimePart>()
                    .Where(p => !files.Contains(p)
                        && (p.ContentType.MediaType == "image" || p.ContentType.MimeType == "application/pdf")
                        && EstimatedSize(p) >= MinInlineBytes));

                foreach (var part in files)
                {
                    using var ms = new MemoryStream();
                    if (part.Content is null) continue;
                    await part.Content.DecodeToAsync(ms, ct);
                    var name = part.FileName ?? $"beleg{(part.ContentType.MimeType == "application/pdf" ? ".pdf" : ".jpg")}";
                    var result = await service.IngestAsync(new IncomingFile(name, part.ContentType.MimeType, ms.ToArray()),
                        ReceiptSource.Mail, sender, msg.Subject, ct);
                    if (result.Rejected is not null) lines.Add("✗ " + result.Rejected);
                    else if (result.Duplicate) { duplicates++; lines.Add($"= {name}: bereits vorhanden"); }
                    else
                    {
                        receipts++;
                        var r = result.Receipt!;
                        lines.Add($"✓ {name}: erfasst" + (r.SuggestedAmount is { } a ? $", Vorschlag {a.ToString("0.00", CultureInfo.GetCultureInfo("de-AT"))} €" : "")
                            + (r.SuggestedSupplier is { } s ? $", {s}" : ""));
                    }
                }
                if (files.Count == 0) lines.Add("Kein Anhang gefunden. Bitte das Foto oder PDF als Anhang schicken.");

                var mail = scope.ServiceProvider.GetRequiredService<IMailSender>();
                await mail.SendAsync(sender!, "Re: " + (msg.Subject ?? "Beleg"),
                    "Danke, dein Beleg ist eingegangen:\n\n" + string.Join('\n', lines) +
                    "\n\nDer Kassier prüft und bestätigt die Zuordnung in vereinsmeier." +
                    "\nTipp: Lieferant und Betrag in den Betreff schreiben, z. B. \"Baumarkt 12,90\".",
                    inReplyTo: msg.MessageId, ct: ct);
            }
            await MoveAsync(inbox, uid, processed, ct);
        }
        await imap.DisconnectAsync(true, ct);
        return new(messages, receipts, duplicates, ignored);
    }

    private const long MinInlineBytes = 20 * 1024;

    private static long EstimatedSize(MimePart p)
    {
        using var ms = new MemoryStream();
        p.Content?.DecodeTo(ms);
        return ms.Length;
    }

    private static async Task<IMailFolder?> ProcessedFolderAsync(ImapClient imap, string name, CancellationToken ct)
    {
        var root = imap.GetFolder(imap.PersonalNamespaces[0]);
        var existing = (await root.GetSubfoldersAsync(false, ct)).FirstOrDefault(f => f.Name == name);
        if (existing is not null) return existing;
        try { return await root.CreateAsync(name, true, ct); }
        catch (Exception) { return null; }
    }

    private static async Task MoveAsync(IMailFolder inbox, UniqueId uid, IMailFolder? target, CancellationToken ct)
    {
        if (target is not null) await inbox.MoveToAsync(uid, target, ct);
        else await inbox.AddFlagsAsync(uid, MessageFlags.Deleted, true, ct);
        if (target is null) await inbox.ExpungeAsync(ct);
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
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var r = await mailbox.RunOnceAsync(stoppingToken);
                if (r.Messages > 0) log.LogInformation("Receipt mailbox: {Messages} mails, {Receipts} new, {Duplicates} duplicates, {Ignored} ignored", r.Messages, r.Receipts, r.Duplicates, r.Ignored);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Receipt mailbox poll failed");
            }
            await Task.Delay(TimeSpan.FromSeconds(options.Value.ReceiptPollSeconds), stoppingToken);
        }
    }
}
