using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore.Storage;
using MimeKit;
using MimeKit.Utils;
using Vereinsmeier.Api.CircularMails;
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
    /// <summary>Address for answers; null: the sender address.</summary>
    public string? ReplyTo { get; set; }
    /// <summary>Set for the single mails of a circular mail (UC-N-01): delivered at most once, with the attachments stored there.</summary>
    public Guid? CircularMailId { get; set; }
    /// <summary>Only for circular mails: start of the latest attempt, for the hourly limit.</summary>
    public DateTimeOffset? LastAttemptAt { get; set; }
    /// <summary>
    /// Only for circular mails: handed to the mail server without a known result. While queued it is being delivered; if it
    /// stays so, the mail fails and only a person decides whether it is sent again.
    /// </summary>
    public bool DeliveryOpen { get; set; }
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
        var mail = Compose(to, subject, body, clock.GetUtcNow(), options.Value);
        mail.InReplyTo = inReplyTo;
        foreach (var (name, content, type) in attachments ?? [])
            mail.Attachments.Add(new OutboxAttachment { Name = name, Content = content, ContentType = type });
        db.OutboxMails.Add(mail);
        queued.Add(mail);
        return Task.CompletedTask;
    }

    /// <summary>A queued mail, not added to the database yet.</summary>
    public static OutboxMail Compose(string to, string subject, string body, DateTimeOffset now, MailOptions options)
    {
        var address = MailboxAddress.Parse(to); // invalid addresses fail now, at the caller, not in the worker
        return new OutboxMail
        {
            CreatedAt = now, To = address.Address, Subject = subject, Body = body,
            MessageId = MimeUtils.GenerateMessageId(options.EffectiveHeloDomain),
            Status = OutboxStatus.Queued, NextAttemptAt = now,
        };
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
        int sent = 0, retrying = 0, failed = await CloseUnclearAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            var (found, outcome) = await ProcessOneAsync(ct);
            if (!found) break;
            switch (outcome)
            {
                case OutboxStatus.Sent: sent++; break;
                case OutboxStatus.Queued: retrying++; break;
                case OutboxStatus.Failed: failed++; break;
            }
        }
        return new(sent, retrying, failed);
    }

    /// <summary>Circular mails handed to the mail server within the last hour; they count against the limit, whatever the result.</summary>
    public static Task<int> CircularAttemptsAsync(VereinsDb db, DateTimeOffset now, CancellationToken ct)
    {
        var since = now.AddHours(-1);
        return db.OutboxMails.CountAsync(m => m.CircularMailId != null && m.LastAttemptAt > since, ct);
    }

    /// <returns>Outcome null with a found mail: a circular mail that must not go out any more was removed.</returns>
    private async Task<(bool Found, OutboxStatus? Outcome)> ProcessOneAsync(CancellationToken ct)
    {
        var o = options.Value;
        var now = clock.GetUtcNow();
        var circular = await CircularAttemptsAsync(db, now, ct) < o.CircularPerHour;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Circular mails come last, so that they never hold back an invitation or a confirmation.
        var mail = (await db.OutboxMails
            .FromSql($"SELECT * FROM outbox_mails WHERE status = 'Queued' AND NOT delivery_open AND next_attempt_at <= {now} AND ({circular} OR circular_mail_id IS NULL) ORDER BY (circular_mail_id IS NOT NULL), next_attempt_at LIMIT 1 FOR UPDATE SKIP LOCKED")
            .ToListAsync(ct)).SingleOrDefault();
        if (mail is null) return (false, null);
        if (mail.CircularMailId is not null) return (true, await ProcessCircularAsync(mail, tx, o, ct));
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
            await FailedAttemptAsync(mail, ex, now, o, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (true, mail.Status);
    }

    private async Task FailedAttemptAsync(OutboxMail mail, Exception ex, DateTimeOffset now, MailOptions o, CancellationToken ct)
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

    /// <summary>
    /// Delivers a circular mail at most once: that it is handed over is stored before, the result afterwards. If the process
    /// stops in between, the mail is not sent again on its own. Returns null if it must not go out any more.
    /// </summary>
    private async Task<OutboxStatus?> ProcessCircularAsync(OutboxMail mail, IDbContextTransaction tx, MailOptions o, CancellationToken ct)
    {
        var attachments = await CircularMailDelivery.PrepareAsync(db, mail, ct);
        var now = clock.GetUtcNow();
        if (attachments is not null)
        {
            mail.Attempts++;
            mail.LastAttemptAt = now;
            mail.DeliveryOpen = true;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (attachments is null) return null;

        var dropped = false;
        // Not cancelled by a shutdown: the transport has its own deadline, and an interrupted transfer would stay unclear.
        try
        {
            await transport.SendAsync(Build(mail, o, club.Value, attachments), CancellationToken.None);
            mail.Status = OutboxStatus.Sent;
            mail.SentAt = clock.GetUtcNow();
            mail.LastError = null;
            mail.DeliveryOpen = false;
            await RecordAsync(mail, CancellationToken.None);
        }
        catch (DeliveryUnclearException ex)
        {
            await UnclearAsync(mail, ex.Message);
        }
        catch (Exception ex)
        {
            mail.DeliveryOpen = false;
            await FailedAttemptAsync(mail, ex, now, o, CancellationToken.None);
            dropped = mail.Status == OutboxStatus.Queued && await CircularMailDelivery.DropIfStoppedAsync(db, mail, CancellationToken.None);
        }
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The member was anonymised during the delivery; nothing about the mail may be kept.
            db.ChangeTracker.Clear();
            log.LogInformation("Mail {Id} was deleted during its delivery", mail.Id);
        }
        return dropped ? null : mail.Status;
    }

    private async Task UnclearAsync(OutboxMail mail, string reason)
    {
        mail.Status = OutboxStatus.Failed;
        mail.LastError = Truncate($"Unklar, ob die E-Mail angekommen ist: {reason}", 1000);
        log.LogError("Mail {Id}: the result of the delivery is unclear, not repeated: {Error}", mail.Id, LogText.WithoutAddresses(reason));
        await RecordAsync(mail, CancellationToken.None);
    }

    /// <summary>Mails whose delivery was interrupted, e.g. by a crash: longer open than an attempt can take.</summary>
    private async Task<int> CloseUnclearAsync(CancellationToken ct)
    {
        var before = clock.GetUtcNow() - TimeSpan.FromSeconds(Math.Max(5, options.Value.TimeoutSeconds)) * 4 - TimeSpan.FromMinutes(5);
        var open = await db.OutboxMails.Where(m => m.Status == OutboxStatus.Queued && m.DeliveryOpen && m.LastAttemptAt < before).ToListAsync(ct);
        foreach (var mail in open) await UnclearAsync(mail, "Der Versand wurde unterbrochen.");
        await db.SaveChangesAsync(ct);
        return open.Count;
    }

    /// <summary>Puts a failed (or still queued) mail back into the queue for an immediate attempt.</summary>
    public async Task<OutboxMail> RetryAsync(Guid id, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Waits for a running delivery, so that a mail just sent is not queued again.
        var mail = (await db.OutboxMails.FromSql($"SELECT * FROM outbox_mails WHERE id = {id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault()
            ?? throw new DomainException("Mail nicht gefunden.");
        if (mail.Status == OutboxStatus.Sent) throw new DomainException("Die Mail wurde bereits verschickt.");
        if (mail.DeliveryOpen)
            throw new DomainException(mail.Status == OutboxStatus.Queued ? "Die Mail wird gerade verschickt."
                : "Es ist unklar, ob diese Mail angekommen ist. Bitte entscheide beim Rundschreiben, ob sie noch einmal gesendet wird.");
        if (mail.CircularMailId is { } circular && await db.CircularMails.AnyAsync(c => c.Id == circular && c.StoppedAt != null, ct))
            throw new DomainException(CircularMailService.Stopped);
        await RequeueAsync(db, mail, clock.GetUtcNow(), ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return mail;
    }

    /// <summary>For a caller that holds the row lock and saves.</summary>
    public static async Task RequeueAsync(VereinsDb db, OutboxMail mail, DateTimeOffset now, CancellationToken ct)
    {
        mail.Status = OutboxStatus.Queued;
        mail.Attempts = 0;
        mail.NextAttemptAt = now;
        foreach (var s in await db.SentMails.Where(s => s.OutboxMailId == mail.Id).ToListAsync(ct)) s.Error = null;
    }

    /// <summary>Queues a test mail to the confirmed address of the signed-in account, never to another one; one a minute at most.</summary>
    public async Task<string> QueueTestAsync(AccountIdentity? who, CancellationToken ct = default)
    {
        if (who?.Email is not { Length: > 0 } to || !who.EmailVerified) throw new DomainException("Dein Zugang hat keine bestätigte E-Mail-Adresse. Ein Testversand ist deshalb nicht möglich.");
        var now = clock.GetUtcNow();
        if (await db.OutboxMails.AnyAsync(m => m.Kind == Applications.OpeningChecks.TestMailKind && m.CreatedAt > now.AddMinutes(-1), ct))
            throw new DomainException("Gerade wurde schon eine Test-E-Mail verschickt. Bitte warte eine Minute.");
        var mail = OutboxMailSender.Compose(to, $"[Test] E-Mail-Versand von {club.Value.Name}",
            "Hallo,\n\ndas ist eine Test-E-Mail aus vereinsmeier. Wenn du sie lesen kannst, funktioniert der Versand.\n\n"
            + "Bitte schau auch nach, ob sie im Spam-Ordner gelandet ist.\n\nvereinsmeier", now, options.Value);
        mail.Kind = Applications.OpeningChecks.TestMailKind;
        db.OutboxMails.Add(mail);
        await db.SaveChangesAsync(ct);
        return mail.To;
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

    /// <summary>The club name unless another sender name is configured.</summary>
    public static MailboxAddress Sender(MailOptions o, ClubOptions club) => new(string.IsNullOrWhiteSpace(o.FromName) ? club.Name : o.FromName, o.FromAddress);

    /// <summary>The stored text unchanged, plus a branded HTML alternative generated from it.</summary>
    /// <param name="attachments">Instead of those stored with the mail.</param>
    public static MimeMessage Build(OutboxMail mail, MailOptions o, ClubOptions club, IEnumerable<OutboxAttachment>? attachments = null)
    {
        var msg = new MimeMessage { MessageId = mail.MessageId, Subject = mail.Subject, Date = mail.CreatedAt };
        msg.From.Add(Sender(o, club));
        if (mail.ReplyTo is not null) msg.ReplyTo.Add(MailboxAddress.Parse(mail.ReplyTo));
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
        foreach (var a in attachments ?? mail.Attachments.OrderBy(a => a.Id))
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
