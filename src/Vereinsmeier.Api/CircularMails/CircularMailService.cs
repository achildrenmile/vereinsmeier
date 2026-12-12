using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.CircularMails;

/// <param name="UpdatedAt">State of the draft that was edited; null for a new one.</param>
public sealed record CircularMailInput(CircularMailKind Kind, string? Subject, string? Body, CircularAudience Audience, List<MemberType>? MemberTypes, string? CourseName,
    List<string>? Functions, List<Guid>? AddedMemberIds, List<Guid>? RemovedMemberIds, DateTimeOffset? UpdatedAt);

/// <param name="Count">The number of mails the person has confirmed.</param>
/// <param name="PreviewHash">From the preview that was shown.</param>
/// <param name="NoAdvertising">The person confirmed that the mail holds no advertising; needed for club information.</param>
public sealed record SendInput(int Count, string? PreviewHash, bool NoAdvertising = false);

/// <param name="RecipientId">One mail; null: all failed ones.</param>
/// <param name="AlthoughUnclear">Also if the mail may have arrived already; only for a single mail.</param>
public sealed record ResendInput(Guid? RecipientId, bool AlthoughUnclear = false);

public sealed record AttachmentDto(Guid Id, string Name, string ContentType, int Size);

public sealed record DeliveryDto(int Waiting, int Sent, int Failed, int Unclear, int Stopped);

public sealed record CircularMailListItem(Guid Id, CircularMailStatus Status, CircularMailKind Kind, string Subject, DateTimeOffset UpdatedAt, string UpdatedBy,
    DateTimeOffset? SentAt, string? SentBy, int RecipientCount, DeliveryDto? Delivery);

public sealed record CircularMailDto(Guid Id, CircularMailStatus Status, CircularMailKind Kind, string Subject, string Body, CircularAudience Audience, List<MemberType> MemberTypes,
    string? CourseName, List<string> Functions, List<Guid> AddedMemberIds, List<Guid> RemovedMemberIds, DateTimeOffset UpdatedAt, string UpdatedBy, DateTimeOffset? SentAt, string? SentBy,
    string? ReplyTo, int RecipientCount, int PersonCount, int LeftOutCount, DateTimeOffset? ResentAt, string? ResentBy,
    bool ConfirmedNoAdvertising, DateTimeOffset? StoppedAt, string? StoppedBy, int StoppedCount, DateTimeOffset? RecipientsDeletedAt,
    List<AttachmentDto> Attachments, DeliveryDto? Delivery);

public sealed record PreviewMailDto(string Address, List<string> Names);

public sealed record PreviewUnreachableDto(string Name, string Reason);

/// <param name="Problems">What has to be fixed before sending; empty: ready.</param>
/// <param name="Html">The mail as the first recipient gets it, with an unusable link and "cid:logo" for the logo.</param>
/// <param name="Hours">Estimated duration because of the sending limit; 0: at once.</param>
public sealed record PreviewDto(int Count, int Persons, int LeftOut, List<PreviewMailDto> Recipients, List<PreviewUnreachableDto> Unreachable, string Subject, string Text, string Html,
    string From, string? ReplyTo, int PerHour, int Hours, List<string> Problems, string Hash);

public enum RecipientState { Waiting, Sent, Failed, Unclear, Stopped }

public sealed record RecipientDto(Guid Id, string Address, List<string> Names, RecipientState State, string? Detail, DateTimeOffset? SentAt);

public sealed record CircularMailOptionsDto(List<MemberTypeDto> MemberTypes, List<string> Courses, List<string> Functions, string[] BodyPlaceholders, string[] SubjectPlaceholders,
    int MaxAttachmentBytes, int PerHour, string? ReplyTo, string? OwnAddress);

/// <summary>Circular mails (UC-N-01): drafts, preview, test mail, sending and delivery status.</summary>
public sealed class CircularMailService(VereinsDb db, MailPreferenceLinks links, PraesidiumMail web, IOptionsSnapshot<ClubOptions> club, IOptions<MailOptions> mail,
    ICurrentActor actor, TimeProvider clock)
{
    /// <summary>Kind of the single mails in the outbox and the mail log.</summary>
    public const string MailKind = "circular";
    public const string TestKind = "circular-test";
    public const int MaxAttachments = 10;
    private const string NotFound = "Rundschreiben nicht gefunden.";
    public const string Stopped = "Dieses Rundschreiben wurde gestoppt. Es kann nicht noch einmal verschickt werden.";

    private ClubOptions Club => club.Value;

    public async Task<CircularMailOptionsDto> OptionsAsync(string? ownAddress, CancellationToken ct = default)
    {
        var active = await CircularMailAudience.ActiveAsync(db, ct);
        var ids = active.Select(m => m.Id).ToHashSet();
        return new(MemberTypeDto.AllFrom(Club),
            (await CircularMailAudience.CoursesAsync(db, ct)).Where(c => ids.Contains(c.MemberId)).Select(c => c.Course).Distinct().Order().ToList(),
            (await CircularMailAudience.CurrentFunctionsAsync(db, Club.Offices, ClubTime.Today(clock), ct)).Values.SelectMany(f => f).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList(),
            CircularMailText.BodyPlaceholders, CircularMailText.SubjectPlaceholders, mail.Value.CircularAttachmentBytes, mail.Value.CircularPerHour, ReplyTo(), ownAddress);
    }

    public async Task<List<CircularMailListItem>> ListAsync(CancellationToken ct = default)
    {
        var all = await db.CircularMails.AsNoTracking().OrderBy(c => c.Status).ThenByDescending(c => c.SentAt ?? c.UpdatedAt).ToListAsync(ct);
        var states = (await StatesAsync(null, ct)).ToLookup(s => s.CircularMailId);
        return all.Select(c => new CircularMailListItem(c.Id, c.Status, c.Kind, c.Subject, c.UpdatedAt, c.UpdatedBy, c.SentAt, c.SentBy, c.RecipientCount, Delivery(c, states[c.Id]))).ToList();
    }

    public async Task<CircularMailDto?> GetAsync(Guid id, CancellationToken ct = default)
    {
        var c = await db.CircularMails.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (c is null) return null;
        var attachments = await db.CircularAttachments.AsNoTracking().Where(a => a.CircularMailId == id).OrderBy(a => a.Position)
            .Select(a => new AttachmentDto(a.Id, a.Name, a.ContentType, a.Size)).ToListAsync(ct);
        return new(c.Id, c.Status, c.Kind, c.Subject, c.Body, c.Audience, c.MemberTypes, c.CourseName, c.Functions, c.AddedMemberIds, c.RemovedMemberIds, c.UpdatedAt, c.UpdatedBy,
            c.SentAt, c.SentBy, c.ReplyTo, c.RecipientCount, c.PersonCount, c.LeftOutCount, c.ResentAt, c.ResentBy, c.ConfirmedNoAdvertising, c.StoppedAt, c.StoppedBy, c.StoppedCount, c.RecipientsDeletedAt, attachments,
            Delivery(c, c.Status == CircularMailStatus.Sent ? await StatesAsync(id, ct) : []));
    }

    public Task<CircularMailDto> CreateAsync(CircularMailInput input, CancellationToken ct = default) => ChangeAsync(null, null, c =>
    {
        Apply(c, input);
        db.CircularMails.Add(c);
        return Task.CompletedTask;
    }, ct);

    public Task<CircularMailDto> UpdateAsync(Guid id, CircularMailInput input, CancellationToken ct = default) =>
        ChangeAsync(id, input.UpdatedAt ?? DateTimeOffset.MinValue, c =>
        {
            Apply(c, input);
            return Task.CompletedTask;
        }, ct);

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await CircularMailMapping.LockAsync(db, ct);
        var c = await DraftAsync(id, ct);
        await RemoveDraftsAsync(db, [c], ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>With the test mails, which hold the same text. The caller saves.</summary>
    internal static async Task RemoveDraftsAsync(VereinsDb db, List<CircularMail> drafts, CancellationToken ct)
    {
        var ids = drafts.Select(c => c.Id).ToList();
        await db.OutboxMails.Where(m => m.RelatedId != null && ids.Contains(m.RelatedId.Value)).ExecuteDeleteAsync(ct);
        await db.SentMails.Where(m => m.RelatedId != null && ids.Contains(m.RelatedId.Value)).ExecuteDeleteAsync(ct);
        db.CircularAttachments.RemoveRange(await db.CircularAttachments.Where(a => ids.Contains(a.CircularMailId)).ToListAsync(ct));
        db.CircularMails.RemoveRange(drafts);
    }

    public Task<CircularMailDto> AddAttachmentAsync(Guid id, string? fileName, byte[] content, CancellationToken ct = default) => ChangeAsync(id, null, async c =>
    {
        if (content.Length == 0) throw new DomainException("Die Datei ist leer.");
        // The type comes from the content, never from the name or the browser.
        var type = ApplicationRules.Sniff(content) ?? throw new DomainException("Anhänge müssen PDF-, JPEG- oder PNG-Dateien sein.");
        var existing = await db.CircularAttachments.Where(a => a.CircularMailId == id).Select(a => new { a.Size, a.Position }).ToListAsync(ct);
        if (existing.Count >= MaxAttachments) throw new DomainException($"Mehr als {MaxAttachments} Anhänge sind nicht möglich.");
        if (existing.Sum(a => (long)a.Size) + content.Length > mail.Value.CircularAttachmentBytes)
            throw new DomainException($"Die Anhänge sind zusammen zu groß. Erlaubt sind {mail.Value.CircularAttachmentsMaxMb} MB. Stell große Dateien besser online und schick den Link.");
        db.CircularAttachments.Add(new CircularAttachment
        {
            CircularMailId = id, Position = existing.Count == 0 ? 1 : existing.Max(a => a.Position) + 1, Name = CircularMailText.FileName(fileName, type),
            ContentType = type, Size = content.Length, Sha256 = Convert.ToHexString(SHA256.HashData(content)), Content = content,
        });
    }, ct);

    public Task<CircularMailDto> RemoveAttachmentAsync(Guid id, Guid attachmentId, CancellationToken ct = default) => ChangeAsync(id, null, async c =>
        db.CircularAttachments.Remove(await db.CircularAttachments.SingleOrDefaultAsync(a => a.Id == attachmentId && a.CircularMailId == id, ct)
            ?? throw new DomainException("Anhang nicht gefunden.")), ct);

    public async Task<CircularAttachment?> AttachmentAsync(Guid id, Guid attachmentId, CancellationToken ct = default) =>
        await db.CircularAttachments.AsNoTracking().SingleOrDefaultAsync(a => a.Id == attachmentId && a.CircularMailId == id, ct);

    public async Task<PreviewDto> PreviewAsync(Guid id, CancellationToken ct = default)
    {
        var c = await db.CircularMails.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new DomainException(NotFound);
        if (c.Status != CircularMailStatus.Draft) throw new DomainException("Das Rundschreiben wurde schon verschickt.");
        return (await PreviewAsync(c, ct)).Preview;
    }

    /// <summary>Queues one mail with the text of the draft to the address of the signed-in account, never to another one.</summary>
    public async Task<string> SendTestAsync(Guid id, AccountIdentity? who, string? firstName, CancellationToken ct = default)
    {
        if (who?.Email is not { Length: > 0 } to || !who.EmailVerified) throw new DomainException("Dein Zugang hat keine bestätigte E-Mail-Adresse. Ein Testversand ist deshalb nicht möglich.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await CircularMailMapping.LockAsync(db, ct);
        var c = await DraftAsync(id, ct);
        var problems = ContentProblems(c);
        if (problems.Count > 0) throw new DomainException(string.Join(" ", problems));
        var now = clock.GetUtcNow();
        var limit = Math.Max(1, mail.Value.CircularTestMailsPerHour);
        if (await db.CircularTestMails.CountAsync(t => t.AccountId == who.Subject && t.At > now.AddHours(-1), ct) >= limit)
            throw new DomainException($"Du hast in der letzten Stunde schon {limit} Test-E-Mails verschickt. Bitte versuche es später noch einmal.");
        db.CircularTestMails.Add(new CircularTestMail { AccountId = who.Subject, At = now });
        var m = OutboxMailSender.Compose(to, "[Test] " + CircularMailText.Subject(c.Subject, Club),
            CircularMailText.Body(c, [firstName ?? ""], Club, ReplyTo()!, web.Link(CircularMailText.SettingsPath), CircularMailText.TestLink), now, mail.Value);
        (m.Kind, m.RelatedId, m.ReplyTo) = (TestKind, c.Id, ReplyTo());
        foreach (var a in await db.CircularAttachments.AsNoTracking().Where(a => a.CircularMailId == id).OrderBy(a => a.Position).ToListAsync(ct))
            m.Attachments.Add(new OutboxAttachment { Name = a.Name, ContentType = a.ContentType, Content = a.Content });
        db.OutboxMails.Add(m);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return m.To;
    }

    /// <summary>
    /// Queues one mail per address, all or nothing. Only what the person has seen is sent: the number and the hash of the
    /// preview have to match. A repeated call finds the mail sent and changes nothing.
    /// </summary>
    public async Task<CircularMailDto> SendAsync(Guid id, SendInput input, CancellationToken ct = default)
    {
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await CircularMailMapping.LockAsync(db, ct);
            var c = await db.CircularMails.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new DomainException(NotFound);
            if (c.Status == CircularMailStatus.Draft)
            {
                if (c.Kind == CircularMailKind.Information && !input.NoAdvertising)
                    throw new DomainException("Bitte bestätige, dass diese E-Mail keine Werbung enthält. Enthält sie Werbung, wähle die Art „Werbung“.");
                var (preview, audience) = await PreviewAsync(c, ct);
                if (preview.Problems.Count > 0) throw new DomainException(string.Join(" ", preview.Problems));
                if (preview.Count != input.Count || preview.Hash != input.PreviewHash)
                    throw new DomainException($"Text oder Empfänger haben sich seit der Vorschau geändert, jetzt sind es {preview.Count} E-Mails. Bitte prüfe die Vorschau noch einmal.");
                var now = clock.GetUtcNow();
                foreach (var a in audience.Mails)
                {
                    var ids = a.Members.Select(m => m.Id).ToList();
                    var m = OutboxMailSender.Compose(a.Address, preview.Subject, CircularMailText.Body(c, a.Members.Select(x => x.FirstName).ToList(), Club, preview.ReplyTo!,
                        web.Link(CircularMailText.SettingsPath), web.Link(CircularMailText.StopPath + "#") + links.Create(c.Kind, ids)), now, mail.Value);
                    // The attachments are added at delivery from the circular mail.
                    (m.Kind, m.RelatedId, m.CircularMailId, m.ReplyTo) = (MailKind, c.Id, c.Id, preview.ReplyTo);
                    db.OutboxMails.Add(m);
                    db.CircularRecipients.Add(new CircularRecipient { CircularMailId = c.Id, Address = a.Address, MemberIds = ids, OutboxMailId = m.Id });
                }
                (c.Status, c.SentAt, c.SentBy, c.ReplyTo, c.ContentSha256) = (CircularMailStatus.Sent, now, actor.Name, preview.ReplyTo, preview.Hash);
                c.ConfirmedNoAdvertising = c.Kind == CircularMailKind.Information;
                (c.RecipientCount, c.PersonCount, c.LeftOutCount) = (preview.Count, preview.Persons, preview.LeftOut);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
        }
        return (await GetAsync(id, ct))!;
    }

    public async Task<List<RecipientDto>> RecipientsAsync(Guid id, CancellationToken ct = default)
    {
        var states = await StatesAsync(id, ct);
        var ids = states.SelectMany(s => s.MemberIds).Distinct().ToList();
        var names = await db.Members.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.FullName, ct);
        return states.Select(s => new RecipientDto(s.Id, s.Address, s.MemberIds.Select(m => names.GetValueOrDefault(m)).OfType<string>().ToList(), s.State, s.Detail, s.SentAt))
            .OrderByDescending(r => r.State is RecipientState.Failed or RecipientState.Unclear).ThenBy(r => r.Address).ToList();
    }

    /// <summary>
    /// Puts failed mails back into the queue. A mail that may have arrived is only sent again if a person asks for this single
    /// one. The state is checked and changed in one statement, so a second click finds nothing to do.
    /// </summary>
    public async Task<CircularMailDto> ResendAsync(Guid id, ResendInput input, CancellationToken ct = default)
    {
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await CircularMailMapping.LockAsync(db, ct);
            var c = await db.CircularMails.SingleOrDefaultAsync(x => x.Id == id && x.Status == CircularMailStatus.Sent, ct) ?? throw new DomainException(NotFound);
            if (c.StoppedAt is not null) throw new DomainException(Stopped);
            var one = input.RecipientId;
            var unclear = input.AlthoughUnclear && one is not null;
            var mails = await db.CircularRecipients.Where(r => r.CircularMailId == id && (one == null || r.Id == one) && r.OutboxMailId != null).Select(r => r.OutboxMailId!.Value).ToListAsync(ct);
            var now = clock.GetUtcNow();
            var changed = await db.OutboxMails.Where(m => mails.Contains(m.Id) && m.Status == OutboxStatus.Failed && (unclear || !m.DeliveryOpen))
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.Status, OutboxStatus.Queued).SetProperty(m => m.Attempts, 0).SetProperty(m => m.NextAttemptAt, now)
                    .SetProperty(m => m.DeliveryOpen, false), ct);
            if (changed == 0) throw new DomainException("Es gibt keine fehlgeschlagene E-Mail, die noch einmal gesendet werden kann.");
            (c.ResentAt, c.ResentBy) = (now, actor.Name);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        return (await GetAsync(id, ct))!;
    }

    /// <summary>
    /// Stops every mail that was not handed to the mail server, also those waiting for another attempt. Mails in delivery,
    /// unclear and failed ones stay as they are; nothing is sent again afterwards. A repeated call changes nothing.
    /// </summary>
    public async Task<CircularMailDto> StopAsync(Guid id, CancellationToken ct = default)
    {
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await CircularMailMapping.LockAsync(db, ct);
            var c = await db.CircularMails.SingleOrDefaultAsync(x => x.Id == id && x.Status == CircularMailStatus.Sent, ct) ?? throw new DomainException(NotFound);
            if (c.StoppedAt is null)
            {
                // Outbox rows before recipients, as the worker does. A row the worker holds is waited for; if it was handed over
                // meanwhile, Postgres checks the condition again and leaves it out.
                var waiting = await db.Database.SqlQuery<Guid>(
                    $"SELECT id AS \"Value\" FROM outbox_mails WHERE circular_mail_id = {id} AND status = 'Queued' AND NOT delivery_open ORDER BY id FOR UPDATE").ToListAsync(ct);
                if (waiting.Count == 0 && !await db.OutboxMails.AnyAsync(m => m.CircularMailId == id && m.Status == OutboxStatus.Queued, ct))
                    throw new DomainException("Es wartet keine E-Mail mehr. Es gibt nichts zu stoppen.");
                foreach (var r in await db.CircularRecipients.Where(r => r.OutboxMailId != null && waiting.Contains(r.OutboxMailId.Value)).ToListAsync(ct))
                    (r.StoppedReason, r.OutboxMailId) = (CircularMailDelivery.Stopped, null);
                await db.OutboxMails.Where(m => waiting.Contains(m.Id)).ExecuteDeleteAsync(ct);
                (c.StoppedAt, c.StoppedBy, c.StoppedCount) = (clock.GetUtcNow(), actor.Name, waiting.Count);
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        return (await GetAsync(id, ct))!;
    }

    private string? ReplyTo() => new[] { Club.CircularMail.ReplyTo, mail.Value.FromAddress }.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a))?.Trim();

    private async Task<CircularMailDto> ChangeAsync(Guid? id, DateTimeOffset? seen, Func<CircularMail, Task> change, CancellationToken ct)
    {
        CircularMail c;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await CircularMailMapping.LockAsync(db, ct);
            // Postgres stores microseconds; the value is compared after a round trip.
            var now = clock.GetUtcNow();
            now = now.AddTicks(-(now.Ticks % 10));
            c = id is { } known ? await DraftAsync(known, ct) : new CircularMail { CreatedAt = now, CreatedBy = actor.Name };
            if (seen is not null && seen != c.UpdatedAt) throw new DomainException("Der Entwurf wurde inzwischen geändert. Bitte lade die Seite neu.");
            await change(c);
            c.UpdatedAt = now > c.UpdatedAt ? now : c.UpdatedAt.AddMicroseconds(1);
            c.UpdatedBy = actor.Name;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        return (await GetAsync(c.Id, ct))!;
    }

    private async Task<CircularMail> DraftAsync(Guid id, CancellationToken ct)
    {
        var c = await db.CircularMails.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new DomainException(NotFound);
        return c.Status == CircularMailStatus.Draft ? c : throw new DomainException("Das Rundschreiben wurde schon verschickt und kann nicht mehr geändert werden.");
    }

    private static void Apply(CircularMail c, CircularMailInput i)
    {
        if (!Enum.IsDefined(i.Kind) || !Enum.IsDefined(i.Audience) || (i.MemberTypes ?? []).Any(t => !Enum.IsDefined(t))) throw new DomainException("Ungültige Auswahl.");
        c.Kind = i.Kind;
        c.Subject = CircularMailText.OneLine(Input.Optional(i.Subject, "Betreff", 200) ?? "");
        // Tabs and line breaks are the only control characters of a text.
        c.Body = new string((Input.Optional(i.Body, "Text", 20_000) ?? "").Where(ch => !char.IsControl(ch) || ch is '\n' or '\t').ToArray());
        c.Audience = i.Audience;
        c.MemberTypes = i.Audience == CircularAudience.MemberTypes ? (i.MemberTypes ?? []).Distinct().Order().ToList() : [];
        c.CourseName = i.Audience == CircularAudience.Course ? Input.Optional(i.CourseName, "Kurs", 200) : null;
        c.Functions = i.Audience == CircularAudience.Functions ? (i.Functions ?? []).Select(f => Input.Required(f, "Funktion", 200)).Distinct().Take(100).ToList() : [];
        c.AddedMemberIds = (i.AddedMemberIds ?? []).Distinct().ToList();
        c.RemovedMemberIds = (i.RemovedMemberIds ?? []).Except(c.AddedMemberIds).Distinct().ToList();
        if (c.AddedMemberIds.Count + c.RemovedMemberIds.Count > 5000) throw new DomainException("Es sind zu viele einzelne Personen ausgewählt.");
    }

    private List<string> ContentProblems(CircularMail c)
    {
        var problems = new List<string>();
        if (c.Subject == "") problems.Add("Der Betreff fehlt.");
        if (c.Body == "") problems.Add("Der Text fehlt.");
        foreach (var (label, text, allowed) in new[] { ("Betreff", c.Subject, CircularMailText.SubjectPlaceholders), ("Text", c.Body, CircularMailText.BodyPlaceholders) })
            if (CircularMailText.Unknown(text, allowed) is { Count: > 0 } unknown)
                problems.Add($"{label}: unbekannte Platzhalter {string.Join(", ", unknown)}. Möglich sind {string.Join(", ", allowed.Select(p => "{" + p + "}"))}.");
        if (ReplyTo() is null) problems.Add("Es ist keine Antwortadresse eingestellt (Einstellungen, Abschnitt „Rundschreiben“).");
        return problems;
    }

    private async Task<(PreviewDto Preview, AudienceResult Audience)> PreviewAsync(CircularMail c, CancellationToken ct)
    {
        var audience = await CircularMailAudience.ResolveAsync(db, c, Club.Offices, ClubTime.Today(clock), ct);
        var problems = ContentProblems(c);
        if (audience.Mails.Count == 0) problems.Add("Es gibt keine Empfänger mit E-Mail-Adresse, die diese Mail bekommen dürfen.");
        var attachments = await db.CircularAttachments.AsNoTracking().Where(a => a.CircularMailId == c.Id).OrderBy(a => a.Position).Select(a => new { a.Id, a.Name, a.Sha256 }).ToListAsync(ct);
        var reply = ReplyTo();
        var subject = CircularMailText.Subject(c.Subject, Club);
        var text = CircularMailText.Body(c, audience.Mails.FirstOrDefault()?.Members.Select(m => m.FirstName).ToList() ?? [], Club, reply ?? "–",
            web.Link(CircularMailText.SettingsPath), "[persönlicher Link in der echten E-Mail]");
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            c.Kind, c.Subject, c.Body, reply, Club.Name, attachments, recipients = audience.Mails.Select(m => new { m.Address, people = m.Members.Select(p => new { p.Id, p.FirstName }) }),
        })));
        var perHour = mail.Value.CircularPerHour;
        var queued = await db.OutboxMails.CountAsync(m => m.CircularMailId != null && m.Status == OutboxStatus.Queued, ct) + await MailOutbox.CircularAttemptsAsync(db, clock.GetUtcNow(), ct);
        var count = audience.Mails.Count;
        return (new(count, audience.Persons, audience.LeftOut, audience.Mails.Select(m => new PreviewMailDto(m.Address, m.Members.Select(p => p.FullName).ToList())).ToList(),
            audience.Unreachable.Select(u => new PreviewUnreachableDto(u.Member.FullName, u.Reason)).ToList(), subject, text, MailHtml.Render(subject, text, Club, "logo", string.IsNullOrWhiteSpace(Club.EmblemPath) ? null : "emblem"),
            MailOutbox.Sender(mail.Value, Club).ToString(), reply, perHour, count == 0 ? 0 : (queued + count - 1) / perHour, problems, hash), audience);
    }

    private sealed record Single(Guid Id, Guid CircularMailId, string Address, List<Guid> MemberIds, RecipientState State, string? Detail, DateTimeOffset? SentAt);

    private async Task<List<Single>> StatesAsync(Guid? id, CancellationToken ct)
    {
        var rows = await (from r in db.CircularRecipients.AsNoTracking()
                          where id == null || r.CircularMailId == id
                          join m in db.OutboxMails.AsNoTracking() on r.OutboxMailId equals m.Id into mails
                          from m in mails.DefaultIfEmpty()
                          select new { r, Status = (OutboxStatus?)m.Status, Open = (bool?)m.DeliveryOpen, m.LastError, m.SentAt }).ToListAsync(ct);
        return rows.Select(x => new Single(x.r.Id, x.r.CircularMailId, x.r.Address, x.r.MemberIds,
            x.r.StoppedReason is not null || x.Status is null ? RecipientState.Stopped
                : x.Status == OutboxStatus.Sent ? RecipientState.Sent
                : x.Status == OutboxStatus.Queued ? RecipientState.Waiting
                : x.Open == true ? RecipientState.Unclear : RecipientState.Failed,
            x.r.StoppedReason ?? (x.Status == OutboxStatus.Sent ? null : x.LastError), x.SentAt)).ToList();
    }

    private static DeliveryDto? Delivery(CircularMail c, IEnumerable<Single> states)
    {
        if (c.Status != CircularMailStatus.Sent || c.RecipientsDeletedAt is not null) return null;
        var n = states.CountBy(s => s.State).ToDictionary();
        int Of(RecipientState s) => n.GetValueOrDefault(s);
        return new(Of(RecipientState.Waiting), Of(RecipientState.Sent), Of(RecipientState.Failed), Of(RecipientState.Unclear), Of(RecipientState.Stopped));
    }
}
