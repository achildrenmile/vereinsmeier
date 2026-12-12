using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Utils;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Platform;

public enum OutboxStatus { Queued, Sent, Failed }

/// <summary>
/// A mail waiting for delivery or already delivered. Rows are kept after sending: together with
/// <see cref="SentMail"/> they are the record of every mail the tool sent (ADR 0007).
/// </summary>
public sealed class OutboxMail
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; set; }
    public string To { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public string? InReplyTo { get; set; }
    /// <summary>Fixed when queued, so a repeated delivery after an unclear failure keeps the same Message-ID.</summary>
    public string MessageId { get; set; } = "";
    /// <summary>Taken from the <see cref="SentMail"/> the caller records in the same save, if any.</summary>
    public string? Kind { get; set; }
    public Guid? RelatedId { get; set; }
    public OutboxStatus Status { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public List<OutboxAttachment> Attachments { get; set; } = [];
}

public sealed class OutboxAttachment
{
    public long Id { get; set; }
    public Guid OutboxMailId { get; set; }
    public string Name { get; set; } = "";
    public string ContentType { get; set; } = "";
    public byte[] Content { get; set; } = [];
}

/// <summary>
/// Default <see cref="IMailSender"/>: adds the mail to the outbox of the caller's <see cref="VereinsDb"/>,
/// so it is stored by the caller's next SaveChanges, in the same transaction as the business change.
/// Mails still unsaved when the scope ends are saved then, unless other unsaved changes show that the
/// caller's work did not complete (then the mail is dropped like the rest of the work).
/// </summary>
public sealed class OutboxMailSender(VereinsDb db, TimeProvider clock, IOptions<MailOptions> options, ILogger<OutboxMailSender> log)
    : IMailSender, IAsyncDisposable, IDisposable
{
    private readonly List<OutboxMail> queued = [];

    public Task SendAsync(string to, string subject, string body, IEnumerable<(string Name, byte[] Content, string ContentType)>? attachments = null,
        string? inReplyTo = null, CancellationToken ct = default)
    {
        var address = MailboxAddress.Parse(to); // invalid addresses fail now, at the caller, not in the worker
        var now = clock.GetUtcNow();
        var mail = new OutboxMail
        {
            CreatedAt = now, To = address.Address, Subject = subject, Body = body, InReplyTo = inReplyTo,
            MessageId = MimeUtils.GenerateMessageId(options.Value.EffectiveHeloDomain),
            Status = OutboxStatus.Queued, NextAttemptAt = now,
        };
        foreach (var (name, content, type) in attachments ?? [])
            mail.Attachments.Add(new OutboxAttachment { Name = name, Content = content, ContentType = type });
        db.OutboxMails.Add(mail);
        queued.Add(mail);
        return Task.CompletedTask;
    }

    /// <summary>Synchronous scopes cannot save (the audit chain needs async saves): unsaved mails are reported.</summary>
    public void Dispose()
    {
        try
        {
            var unsaved = queued.Count(m => db.Entry(m).State == EntityState.Added);
            if (unsaved > 0) log.LogWarning("{Count} queued mail(s) dropped: scope ended synchronously without saving", unsaved);
        }
        catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!queued.Any(m => db.Entry(m).State == EntityState.Added)) return;
            var other = db.ChangeTracker.Entries().Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                && e.Entity is not (OutboxMail or OutboxAttachment or SentMail));
            if (other)
            {
                log.LogWarning("{Count} queued mail(s) dropped: the work that queued them was not saved", queued.Count(m => db.Entry(m).State == EntityState.Added));
                return;
            }
            await db.SaveChangesAsync();
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            log.LogError("Saving queued mails failed: {Error}", LogText.Describe(ex));
        }
    }
}

public sealed record OutboxRunResult(int Sent, int Retrying, int Failed);

/// <summary>Delivers due outbox mails with exponential backoff and records the outcome.</summary>
public sealed class MailOutbox(VereinsDb db, IMailTransport transport, IOptions<MailOptions> options, IOptions<ClubOptions> club, TimeProvider clock, ILogger<MailOutbox> log)
{
    private static readonly TimeSpan MaxDelay = TimeSpan.FromHours(6);

    /// <summary>Delay after the given number of failed attempts: base, 2×base, 4×base, … (at most six hours).</summary>
    public static TimeSpan Backoff(int failedAttempts, TimeSpan baseDelay)
    {
        var factor = Math.Pow(2, Math.Clamp(failedAttempts - 1, 0, 30));
        var delay = TimeSpan.FromTicks((long)Math.Min(baseDelay.Ticks * factor, MaxDelay.Ticks));
        return delay < baseDelay ? baseDelay : delay;
    }

    /// <summary>Sends every due mail once. Rows are locked (SKIP LOCKED) so several workers never send the same mail.</summary>
    public async Task<OutboxRunResult> ProcessDueAsync(CancellationToken ct = default)
    {
        int sent = 0, retrying = 0, failed = 0;
        while (!ct.IsCancellationRequested)
        {
            var outcome = await ProcessOneAsync(ct);
            if (outcome is null) break;
            switch (outcome.Value)
            {
                case OutboxStatus.Sent: sent++; break;
                case OutboxStatus.Queued: retrying++; break;
                default: failed++; break;
            }
        }
        return new(sent, retrying, failed);
    }

    private async Task<OutboxStatus?> ProcessOneAsync(CancellationToken ct)
    {
        var o = options.Value;
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var mail = (await db.OutboxMails
            .FromSql($"SELECT * FROM outbox_mails WHERE status = 'Queued' AND next_attempt_at <= {now} ORDER BY next_attempt_at LIMIT 1 FOR UPDATE SKIP LOCKED")
            .ToListAsync(ct)).SingleOrDefault();
        if (mail is null) return null;
        await db.Entry(mail).Collection(m => m.Attachments).LoadAsync(ct);

        mail.Attempts++;
        try
        {
            await transport.SendAsync(Build(mail, o, club.Value), ct);
            mail.Status = OutboxStatus.Sent;
            mail.SentAt = clock.GetUtcNow();
            mail.LastError = null;
            await RecordAsync(mail, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            mail.LastError = Truncate(SmtpMailTransport.Describe(ex), 1000);
            if (mail.Attempts >= Math.Max(1, o.OutboxMaxAttempts))
            {
                mail.Status = OutboxStatus.Failed;
                log.LogError("Mail {Id} failed finally after {Attempts} attempts: {Error}", mail.Id, mail.Attempts, LogText.WithoutAddresses(mail.LastError));
                await RecordAsync(mail, ct);
            }
            else
            {
                mail.NextAttemptAt = now + Backoff(mail.Attempts, TimeSpan.FromSeconds(Math.Max(1, o.OutboxRetryBaseSeconds)));
                log.LogWarning("Mail {Id} attempt {Attempts} failed, next attempt at {Next:O}: {Error}", mail.Id, mail.Attempts, mail.NextAttemptAt, LogText.WithoutAddresses(mail.LastError));
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return mail.Status;
    }

    /// <summary>Puts a failed (or still queued) mail back into the queue for an immediate attempt.</summary>
    public async Task<OutboxMail> RetryAsync(Guid id, CancellationToken ct = default)
    {
        var mail = await db.OutboxMails.FindAsync([id], ct) ?? throw new DomainException("Mail nicht gefunden.");
        if (mail.Status == OutboxStatus.Sent) throw new DomainException("Die Mail wurde bereits verschickt.");
        mail.Status = OutboxStatus.Queued;
        mail.Attempts = 0;
        mail.NextAttemptAt = clock.GetUtcNow();
        foreach (var s in await db.SentMails.Where(s => s.OutboxMailId == id).ToListAsync(ct)) s.Error = null;
        await db.SaveChangesAsync(ct);
        return mail;
    }

    /// <summary>Keeps <see cref="SentMail"/> in step: the linked entry gets the outcome; unlinked mails get an entry.</summary>
    private async Task RecordAsync(OutboxMail mail, CancellationToken ct)
    {
        var entries = await db.SentMails.Where(s => s.OutboxMailId == mail.Id).ToListAsync(ct);
        if (entries.Count == 0)
        {
            var entry = new SentMail { To = mail.To, Subject = mail.Subject, Kind = mail.Kind ?? "mail", RelatedId = mail.RelatedId, OutboxMailId = mail.Id };
            db.SentMails.Add(entry);
            entries.Add(entry);
        }
        foreach (var e in entries)
        {
            e.At = mail.SentAt ?? clock.GetUtcNow();
            e.Error = mail.Status == OutboxStatus.Failed ? mail.LastError : null;
        }
    }

    /// <summary>The stored text unchanged, plus a branded HTML alternative generated from it.</summary>
    public static MimeMessage Build(OutboxMail mail, MailOptions o, ClubOptions club)
    {
        var msg = new MimeMessage { MessageId = mail.MessageId, Subject = mail.Subject, Date = mail.CreatedAt };
        msg.From.Add(new MailboxAddress(string.IsNullOrWhiteSpace(o.FromName) ? club.Name : o.FromName, o.FromAddress));
        msg.To.Add(MailboxAddress.Parse(mail.To));
        if (mail.InReplyTo is not null) msg.InReplyTo = mail.InReplyTo;
        var bb = new BodyBuilder { TextBody = mail.Body };
        string? Inline(string? path, string name)
        {
            // Large images are left out: the mail stays small and readable (the club name is text).
            if (DocumentBranding.LoadLogoBytes(path) is not { Length: <= ClubBranding.MaxMailImageBytes } image) return null;
            var png = DocumentBranding.IsPng(image);
            var part = bb.LinkedResources.Add($"{name}.{(png ? "png" : "jpg")}", image, new ContentType("image", png ? "png" : "jpeg"));
            return part.ContentId = $"{name}@{o.EffectiveHeloDomain}";
        }
        var logoCid = Inline(club.LogoPath, "logo");
        var emblemCid = Inline(club.EmblemPath, "emblem");
        bb.HtmlBody = MailHtml.Render(mail.Subject, mail.Body, club, logoCid, emblemCid);
        foreach (var a in mail.Attachments.OrderBy(a => a.Id))
            bb.Attachments.Add(a.Name, a.Content, ContentType.Parse(a.ContentType));
        msg.Body = bb.ToMessageBody();
        return msg;
    }

    /// <summary>
    /// Called before every save: a <see cref="SentMail"/> recorded in the same save as a queued mail
    /// (same recipient and subject) is linked to it, and the outbox row takes its kind and related id.
    /// </summary>
    public static void LinkSentMails(VereinsDb db)
    {
        var added = db.ChangeTracker.Entries<SentMail>().Where(e => e.State == EntityState.Added && e.Entity.OutboxMailId == null).ToList();
        if (added.Count == 0) return;
        var open = db.ChangeTracker.Entries<OutboxMail>()
            .Where(e => e.State == EntityState.Added && e.Entity.Kind == null)
            .Select(e => e.Entity).OrderBy(m => m.CreatedAt).ToList();
        foreach (var s in added.Select(e => e.Entity))
        {
            var match = open.FirstOrDefault(m => string.Equals(m.To, s.To.Trim(), StringComparison.OrdinalIgnoreCase) && m.Subject == s.Subject);
            if (match is null) continue;
            open.Remove(match);
            s.OutboxMailId = match.Id;
            match.Kind = s.Kind;
            match.RelatedId = s.RelatedId;
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>Worker role: delivers queued mails every few seconds.</summary>
public sealed class MailOutboxWorker(IServiceScopeFactory scopes, IOptions<MailOptions> options, ILogger<MailOutboxWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrEmpty(options.Value.SmtpHost))
        {
            log.LogWarning("Mail:SmtpHost not configured; mails stay in the outbox.");
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var r = await scope.ServiceProvider.GetRequiredService<MailOutbox>().ProcessDueAsync(stoppingToken);
                if (r.Sent + r.Retrying + r.Failed > 0)
                    log.LogInformation("Outbox: {Sent} sent, {Retrying} to retry, {Failed} failed", r.Sent, r.Retrying, r.Failed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError("Outbox run failed: {Error}", LogText.Describe(ex));
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.Value.OutboxPollSeconds)), stoppingToken);
        }
    }
}
