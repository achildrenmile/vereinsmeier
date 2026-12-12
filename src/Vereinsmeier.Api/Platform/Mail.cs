using MailKit;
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
    /// <summary>
    /// Name sent with EHLO/HELO. Empty: the domain of <see cref="FromAddress"/>, never the
    /// machine (pod) name, which strict servers reject or delay.
    /// </summary>
    public string HeloDomain { get; set; } = "";
    /// <summary>Timeout per SMTP connect/command in seconds; a whole delivery may take at most four times as long.</summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Delivery attempts per mail before it is marked as failed.</summary>
    public int OutboxMaxAttempts { get; set; } = 8;
    /// <summary>Delay before the first retry; doubles with every further attempt (capped at six hours).</summary>
    public int OutboxRetryBaseSeconds { get; set; } = 60;
    /// <summary>How often the worker looks for due mails.</summary>
    public int OutboxPollSeconds { get; set; } = 15;

    public string ReceiptImapHost { get; set; } = "";
    public int ReceiptImapPort { get; set; } = 993;
    public string ReceiptImapUser { get; set; } = "";
    public string ReceiptImapPassword { get; set; } = "";
    public string ReceiptProcessedFolder { get; set; } = "Verarbeitet";
    /// <summary>Folder for receipt mails that could not be processed; somebody has to look at them.</summary>
    public string ReceiptFailedFolder { get; set; } = "Fehlerhaft";
    /// <summary>Larger receipt mails are not loaded.</summary>
    public int ReceiptMaxMessageMegabytes { get; set; } = 50;
    public int ReceiptMaxAttachments { get; set; } = 20;
    /// <summary>
    /// Name with which the own mail server signs its "Authentication-Results" header, e.g. "mx.example.org". If set, only
    /// mails whose sender domain this server confirmed are processed (ADR 0004). Empty: the From address alone decides.
    /// </summary>
    public string ReceiptAuthServId { get; set; } = "";
    public int ReceiptPollSeconds { get; set; } = 120;
    public List<string> ReceiptSenderWhitelist { get; set; } = [];
    /// <summary>Plain-text connections for local test servers only.</summary>
    public bool AllowInsecure { get; set; }

    public string EffectiveHeloDomain =>
        !string.IsNullOrWhiteSpace(HeloDomain) ? HeloDomain.Trim()
        : FromAddress.LastIndexOf('@') is var at and >= 0 && at < FromAddress.Length - 1 ? FromAddress[(at + 1)..].Trim()
        : "localhost";
}

/// <summary>
/// Sends a mail. The default implementation (<see cref="OutboxMailSender"/>) only queues it in the
/// outbox; the worker delivers it with retries (ADR 0007).
/// </summary>
public interface IMailSender
{
    Task SendAsync(string to, string subject, string body, IEnumerable<(string Name, byte[] Content, string ContentType)>? attachments = null,
        string? inReplyTo = null, CancellationToken ct = default);
}

/// <summary>Delivers a finished message. Used only by the outbox worker.</summary>
public interface IMailTransport
{
    Task SendAsync(MimeMessage message, CancellationToken ct = default);
}

/// <summary>SMTP delivery with MailKit: explicit EHLO name, timeouts and logging without secrets.</summary>
public sealed class SmtpMailTransport(IOptions<MailOptions> options, ILogger<SmtpMailTransport> log) : IMailTransport
{
    public async Task SendAsync(MimeMessage message, CancellationToken ct = default)
    {
        var o = options.Value;
        if (string.IsNullOrWhiteSpace(o.SmtpHost)) throw new InvalidOperationException("Mail:SmtpHost is not configured.");
        var timeout = TimeSpan.FromSeconds(Math.Max(5, o.TimeoutSeconds));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout * 4);

        using var smtp = new SmtpClient { Timeout = (int)timeout.TotalMilliseconds, LocalDomain = o.EffectiveHeloDomain };
        var stage = "connect";
        var accepted = false;
        try
        {
            await smtp.ConnectAsync(o.SmtpHost, o.SmtpPort, o.AllowInsecure ? SecureSocketOptions.None : SecureSocketOptions.StartTls, deadline.Token);
            if (!string.IsNullOrEmpty(o.SmtpUser))
            {
                stage = "authenticate";
                await smtp.AuthenticateAsync(o.SmtpUser, o.SmtpPassword, deadline.Token);
            }
            stage = "send";
            await smtp.SendAsync(new SendRequest(message), deadline.Token);
            accepted = true;
            stage = "disconnect";
            await smtp.DisconnectAsync(true, deadline.Token);
        }
        catch (Exception ex) when (accepted && !ct.IsCancellationRequested)
        {
            // The server accepted the message; a failing QUIT must not cause a second delivery.
            log.LogWarning("SMTP disconnect from {Host}:{Port} failed after the message was accepted: {Error}", o.SmtpHost, o.SmtpPort, ex.GetType().Name);
        }
        catch (Exception ex)
        {
            var reason = ex is OperationCanceledException && !ct.IsCancellationRequested ? "timeout" : Describe(ex);
            log.LogWarning("SMTP {Stage} failed: host {Host}:{Port}, EHLO {Helo}, timeout {Timeout}s, message {MessageId}: {Reason}",
                stage, o.SmtpHost, o.SmtpPort, o.EffectiveHeloDomain, timeout.TotalSeconds, message.MessageId, LogText.WithoutAddresses(reason));
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                throw new TimeoutException($"SMTP {stage}: no answer within the timeout.", ex);
            throw;
        }
        log.LogInformation("Mail {MessageId} delivered via {Host}:{Port}", message.MessageId, o.SmtpHost, o.SmtpPort);
    }

    /// <summary>Error description without credentials: type, SMTP status and server text only.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        SmtpCommandException c => $"{c.ErrorCode} {(int)c.StatusCode}: {c.Message}",
        SmtpProtocolException p => $"protocol error: {p.Message}",
        AuthenticationException => "authentication rejected",
        _ => $"{ex.GetType().Name}: {ex.Message}",
    };
}
