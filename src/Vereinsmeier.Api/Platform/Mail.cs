using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Vereinsmeier.Api.Platform;

/// <summary>Section "Mail". Secrets (passwords) come from environment variables, never from the repo.</summary>
public sealed class MailOptions
{
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public string SmtpUser { get; set; } = "";
    public string SmtpPassword { get; set; } = "";
    public string FromAddress { get; set; } = "";
    public string FromName { get; set; } = "";

    public string ReceiptImapHost { get; set; } = "";
    public int ReceiptImapPort { get; set; } = 993;
    public string ReceiptImapUser { get; set; } = "";
    public string ReceiptImapPassword { get; set; } = "";
    public string ReceiptProcessedFolder { get; set; } = "Verarbeitet";
    public int ReceiptPollSeconds { get; set; } = 120;
    public List<string> ReceiptSenderWhitelist { get; set; } = [];
    /// <summary>Plain-text connections for local test servers only.</summary>
    public bool AllowInsecure { get; set; }
}

public interface IMailSender
{
    Task SendAsync(string to, string subject, string body, IEnumerable<(string Name, byte[] Content, string ContentType)>? attachments = null,
        string? inReplyTo = null, CancellationToken ct = default);
}

public sealed class SmtpMailSender(IOptions<MailOptions> options, ILogger<SmtpMailSender> log) : IMailSender
{
    public async Task SendAsync(string to, string subject, string body, IEnumerable<(string Name, byte[] Content, string ContentType)>? attachments = null,
        string? inReplyTo = null, CancellationToken ct = default)
    {
        var o = options.Value;
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(o.FromName, o.FromAddress));
        msg.To.Add(MailboxAddress.Parse(to));
        msg.Subject = subject;
        if (inReplyTo is not null) msg.InReplyTo = inReplyTo;
        var bb = new BodyBuilder { TextBody = body };
        foreach (var (name, content, type) in attachments ?? [])
            bb.Attachments.Add(name, content, ContentType.Parse(type));
        msg.Body = bb.ToMessageBody();

        using var smtp = new SmtpClient();
        await smtp.ConnectAsync(o.SmtpHost, o.SmtpPort, o.AllowInsecure ? SecureSocketOptions.None : SecureSocketOptions.StartTls, ct);
        if (!string.IsNullOrEmpty(o.SmtpUser)) await smtp.AuthenticateAsync(o.SmtpUser, o.SmtpPassword, ct);
        await smtp.SendAsync(msg, ct);
        await smtp.DisconnectAsync(true, ct);
        log.LogInformation("Mail sent: {Subject}", subject);
    }
}
