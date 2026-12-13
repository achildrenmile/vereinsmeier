using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

public sealed record RequestInput(RequestKind Kind, DateOnly ReceivedOn, Guid? MemberId, string? Name, string? Email, string? Note);

public sealed record IdentityInput(string? Method);

public sealed record ExtensionInput(int Months, string? Reason, DateOnly? NoticeOn);

public sealed record AnswerInput(DateOnly AnsweredOn, RequestOutcome Outcome, string? Answer);

/// <param name="FirstDueOn">One month after receipt; the person has to know about an extension by then.</param>
/// <param name="DueOnNonWorkingDay">For information only, the deadline does not move.</param>
public sealed record RequestDto(Guid Id, RequestKind Kind, DateOnly ReceivedOn, Guid? MemberId, string Name, string? Email, string? Note,
    DateOnly FirstDueOn, DateOnly DueOn, string? DueOnNonWorkingDay, int DaysLeft, bool Overdue, bool CanExtend,
    DateOnly? IdentityCheckedOn, string? IdentityCheckedBy, string? IdentityMethod, int ExtensionMonths, DateOnly? ExtendedOn, string? ExtensionReason, DateOnly? ExtensionNoticeOn,
    DateTimeOffset? ErasedAt, string? ErasedBy, DateOnly? AnsweredOn, string? AnsweredBy, RequestOutcome? Outcome, string? Answer, DateOnly? DeletedFrom);

/// <summary>Data subject requests (UC-P-03): record, identity, deadline, answer.</summary>
public sealed class DataRequestService(VereinsDb db, MemberDeclarations declarations, ICurrentActor actor, TimeProvider clock)
{
    private DateOnly Today => ClubTime.Today(clock);

    public async Task<List<RequestDto>> ListAsync(CancellationToken ct = default)
    {
        var months = (await PrivacySettingsService.LoadAsync(db, ct)).RequestRetentionMonths;
        return (await db.DataSubjectRequests.AsNoTracking().ToListAsync(ct)).Select(r => Dto(r, months))
            .OrderBy(r => r.AnsweredOn is not null).ThenBy(r => r.AnsweredOn is null ? r.DueOn.DayNumber : -r.AnsweredOn!.Value.DayNumber).ToList();
    }

    public async Task<RequestDto?> GetAsync(Guid id, CancellationToken ct = default) =>
        await db.DataSubjectRequests.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct) is { } r
            ? Dto(r, (await PrivacySettingsService.LoadAsync(db, ct)).RequestRetentionMonths) : null;

    public async Task<RequestDto> AddAsync(RequestInput input, CancellationToken ct = default)
    {
        var r = new DataSubjectRequest { CreatedAt = clock.GetUtcNow(), CreatedBy = actor.Name };
        await ApplyAsync(r, input, ct);
        db.DataSubjectRequests.Add(r);
        return await SaveAsync(r, ct);
    }

    public Task<RequestDto> UpdateAsync(Guid id, RequestInput input, CancellationToken ct = default) => ChangeAsync(id, async r =>
    {
        if (r.ErasedAt is not null) throw new DomainException("Die Daten sind schon gelöscht, die Anfrage kann nicht mehr geändert werden.");
        // The identity was checked for one person; for another one it has to be checked again.
        var before = (r.MemberId, r.Name, r.Email);
        await ApplyAsync(r, input, ct);
        if (before != (r.MemberId, r.Name, r.Email)) (r.IdentityCheckedOn, r.IdentityCheckedBy, r.IdentityMethod) = (null, null, null);
    }, ct);

    public Task<RequestDto> CheckIdentityAsync(Guid id, IdentityInput input, CancellationToken ct = default) => ChangeAsync(id, r =>
    {
        r.IdentityMethod = Input.Required(input.Method, "Die Art der Identitätsprüfung", 500);
        r.IdentityCheckedOn = Today;
        r.IdentityCheckedBy = actor.Name;
        return Task.CompletedTask;
    }, ct);

    /// <summary>
    /// What counts is that the person was told within the first month (Art. 12(3) GDPR). The entry may follow later;
    /// <see cref="DataSubjectRequest.ExtendedOn"/> stays the day it was made.
    /// </summary>
    public Task<RequestDto> ExtendAsync(Guid id, ExtensionInput input, CancellationToken ct = default) => ChangeAsync(id, r =>
    {
        var first = PrivacyDeadlines.RequestDue(r.ReceivedOn);
        if (r.ExtensionMonths > 0) throw new DomainException("Die Frist wurde schon verlängert.");
        if (input.Months is < 1 or > PrivacyDeadlines.MaxExtensionMonths) throw new DomainException("Die Frist kann um höchstens zwei Monate verlängert werden.");
        var reason = Input.Required(input.Reason, "Die Begründung der Verlängerung", 2000);
        if (input.NoticeOn is not { } notice) throw new DomainException("Bitte gib an, wann du die Person über die Verlängerung informiert hast.");
        if (notice > Today || notice < r.ReceivedOn) throw new DomainException("Das Datum der Information muss zwischen dem Eingang und heute liegen.");
        if (notice > first) throw new DomainException($"Eine Verlängerung gilt nur, wenn du die Person innerhalb des ersten Monats informiert hast (bis {ClubTime.Text(first)}).");
        (r.ExtensionMonths, r.ExtensionReason, r.ExtensionNoticeOn, r.ExtendedOn) = (input.Months, reason, notice, Today);
        return Task.CompletedTask;
    }, ct);

    public Task<RequestDto> AnswerAsync(Guid id, AnswerInput input, CancellationToken ct = default) => ChangeAsync(id, r =>
    {
        if (input.AnsweredOn > Today || input.AnsweredOn < r.ReceivedOn) throw new DomainException("Das Datum der Antwort muss zwischen dem Eingang und heute liegen.");
        if (r.IdentityCheckedOn is null && input.Outcome != RequestOutcome.Refused) throw new DomainException("Bitte prüfe zuerst die Identität der Person.");
        r.Answer = Input.Required(input.Answer, input.Outcome == RequestOutcome.Fulfilled ? "Die Antwort" : "Die Antwort mit Begründung", 10_000);
        if (r.Answer.Contains(ProcessingTemplates.Todo, StringComparison.OrdinalIgnoreCase)) throw new DomainException("Bitte ergänze zuerst die markierten Stellen in der Antwort.");
        r.Outcome = input.Outcome;
        r.AnsweredOn = input.AnsweredOn;
        r.AnsweredBy = actor.Name;
        return Task.CompletedTask;
    }, ct);

    /// <summary>For members who withdraw the photo consent by letter or mail instead of in the app.</summary>
    public async Task<int> WithdrawPhotoConsentAsync(Guid id, CancellationToken ct = default)
    {
        var r = await FindAsync(id, ct);
        if (r.Kind != RequestKind.ConsentWithdrawal) throw new DomainException("Diese Anfrage ist kein Widerruf einer Einwilligung.");
        var member = await CheckedMemberAsync(r, ct);
        var open = await db.Declarations.Where(d => d.MemberId == member.Id && d.Kind == DeclarationKind.Photo && d.RevokedAt == null).Select(d => d.Id).ToListAsync(ct);
        if (open.Count == 0) throw new DomainException("Es gibt keine aufrechte Foto-Einwilligung.");
        foreach (var d in open) await declarations.RevokeAsync(member, d, ct);
        return open.Count;
    }

    /// <summary>
    /// For members who withdraw the consent to advertising or object to mails outside the app (UC-N-01). An objection ends the
    /// voluntary club information as well; notices the club has to send go on.
    /// </summary>
    public async Task StopMailsAsync(Guid id, CancellationToken ct = default)
    {
        var r = await FindAsync(id, ct);
        if (r.Kind is not (RequestKind.ConsentWithdrawal or RequestKind.Objection)) throw new DomainException("Diese Anfrage ist weder ein Widerruf noch ein Widerspruch.");
        var member = await CheckedMemberAsync(r, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var changed = await declarations.RevokeAdvertisingAsync(member, ct) > 0;
        if (r.Kind == RequestKind.Objection && member.InformationMailsOffAt is null)
        {
            member.InformationMailsOffAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
            changed = true;
        }
        if (!changed) throw new DomainException("Dieses Mitglied bekommt solche E-Mails schon jetzt nicht.");
        await tx.CommitAsync(ct);
    }

    private async Task<Member> CheckedMemberAsync(DataSubjectRequest r, CancellationToken ct)
    {
        if (r.IdentityCheckedOn is null) throw new DomainException("Bitte prüfe zuerst die Identität der Person.");
        return (r.MemberId is { } m ? await db.Members.FindAsync([m], ct) : null) ?? throw new DomainException("Bitte ordne die Anfrage zuerst einem Mitglied zu.");
    }

    private async Task ApplyAsync(DataSubjectRequest r, RequestInput i, CancellationToken ct)
    {
        if (!Enum.IsDefined(i.Kind)) throw new DomainException("Bitte wähle die Art der Anfrage.");
        if (i.ReceivedOn > Today) throw new DomainException("Das Datum des Eingangs liegt in der Zukunft.");
        if (i.ReceivedOn < Today.AddYears(-5)) throw new DomainException("Bitte gib das Datum des Eingangs an.");
        var member = i.MemberId is { } id ? await db.Members.FindAsync([id], ct) ?? throw new DomainException("Mitglied nicht gefunden.") : null;
        if (member?.AnonymisedAt is not null) throw new DomainException("Dieses Mitglied ist schon anonymisiert.");
        if (r.ExtensionMonths > 0 && r.ReceivedOn != i.ReceivedOn) throw new DomainException("Nach einer Verlängerung kann das Datum des Eingangs nicht mehr geändert werden.");
        r.Kind = i.Kind;
        r.ReceivedOn = i.ReceivedOn;
        r.MemberId = member?.Id;
        r.Name = Input.Optional(i.Name, "Name", 200) ?? member?.FullName ?? throw new DomainException("Der Name der anfragenden Person fehlt.");
        r.Email = Input.Email(i.Email) ?? (string.IsNullOrWhiteSpace(member?.Email) ? null : member.Email);
        r.Note = Input.Optional(i.Note, "Inhalt der Anfrage", 2000);
    }

    private RequestDto Dto(DataSubjectRequest r, int retentionMonths)
    {
        var (first, due, today) = (PrivacyDeadlines.RequestDue(r.ReceivedOn), PrivacyDeadlines.RequestDue(r.ReceivedOn, r.ExtensionMonths), Today);
        return new(r.Id, r.Kind, r.ReceivedOn, r.MemberId, r.Name, r.Email, r.Note, first, due, PrivacyDeadlines.NonWorkingDay(due),
            due.DayNumber - today.DayNumber, (r.AnsweredOn ?? today) > due, r.AnsweredOn is null && r.ExtensionMonths == 0,
            r.IdentityCheckedOn, r.IdentityCheckedBy, r.IdentityMethod, r.ExtensionMonths, r.ExtendedOn, r.ExtensionReason, r.ExtensionNoticeOn,
            r.ErasedAt, r.ErasedBy, r.AnsweredOn, r.AnsweredBy, r.Outcome, r.Answer, r.AnsweredOn?.AddMonths(retentionMonths));
    }

    private async Task<DataSubjectRequest> FindAsync(Guid id, CancellationToken ct)
    {
        var r = await db.DataSubjectRequests.FindAsync([id], ct) ?? throw new DomainException("Anfrage nicht gefunden.");
        return r.AnsweredOn is null ? r : throw new DomainException("Die Anfrage ist schon beantwortet.");
    }

    private async Task<RequestDto> ChangeAsync(Guid id, Func<DataSubjectRequest, Task> change, CancellationToken ct)
    {
        var r = await FindAsync(id, ct);
        await change(r);
        return await SaveAsync(r, ct);
    }

    private async Task<RequestDto> SaveAsync(DataSubjectRequest r, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        return Dto(r, (await PrivacySettingsService.LoadAsync(db, ct)).RequestRetentionMonths);
    }
}

/// <summary>Reminds the contact person seven days before a deadline, once per deadline. The mail names no person.</summary>
public sealed class DataRequestReminderJob(VereinsDb db, PrivacySettingsService settings, PraesidiumMail mail, TimeProvider clock, ILogger<DataRequestReminderJob> log) : IDailyMemberJob
{
    public const string ReminderKind = "data-request-reminder";
    public string Name => "data-request-reminders";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        var open = await db.DataSubjectRequests.Where(r => r.AnsweredOn == null).ToListAsync(ct);
        var due = open.Select(r => (Request: r, DueOn: PrivacyDeadlines.RequestDue(r.ReceivedOn, r.ExtensionMonths)))
            .Where(x => today >= x.DueOn.AddDays(-PrivacyDeadlines.ReminderDays) && x.Request.RemindedFor != x.DueOn).ToList();
        if (due.Count == 0) return 0;
        var recipients = await settings.RecipientsAsync(ct);
        if (recipients.Count == 0)
        {
            log.LogWarning("{Count} data subject request(s) are due soon, but there is nobody to remind", due.Count);
            return 0;
        }
        foreach (var (r, dueOn) in due)
        {
            var body = $"Hallo,\n\neine Anfrage zum Datenschutz ({Text(r.Kind)}), eingegangen am {ClubTime.Text(r.ReceivedOn)}, ist noch nicht beantwortet.\n\n"
                + (today > dueOn ? $"Die Frist ist am {ClubTime.Text(dueOn)} abgelaufen." : $"Die Frist endet am {ClubTime.Text(dueOn)}.")
                + $"\n\nZur Anfrage:\n{mail.Link($"/datenschutz/anfragen/{r.Id}")}\n\nvereinsmeier";
            foreach (var to in recipients) await mail.QueueAsync(to, $"Anfrage zum Datenschutz: Frist {ClubTime.Text(dueOn)}", body, ReminderKind, r.Id, ct: ct);
            r.RemindedFor = dueOn;
        }
        await db.SaveChangesAsync(ct);
        return due.Count;
    }

    private static string Text(RequestKind k) => k switch
    {
        RequestKind.Access => "Auskunft",
        RequestKind.Rectification => "Berichtigung",
        RequestKind.Erasure => "Löschung",
        RequestKind.Restriction => "Einschränkung",
        RequestKind.Portability => "Datenübertragung",
        RequestKind.Objection => "Widerspruch",
        _ => "Widerruf einer Einwilligung",
    };
}

/// <summary>Deletes answered requests after the configured period, with the mails about them, and the notes about deleted logins.</summary>
public sealed class DataRequestDeletionJob(VereinsDb db, TimeProvider clock) : IDailyMemberJob
{
    public string Name => "data-request-deletion";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        var months = (await PrivacySettingsService.LoadAsync(db, ct)).RequestRetentionMonths;
        var old = (await db.DataSubjectRequests.Where(r => r.AnsweredOn != null).ToListAsync(ct)).Where(r => r.AnsweredOn!.Value.AddMonths(months) <= today).ToList();
        var logins = (await db.LoginRemovals.Where(r => r.ConfirmedOn != null).ToListAsync(ct)).Where(r => r.ConfirmedOn!.Value.AddMonths(months) <= today).ToList();
        if (old.Count + logins.Count == 0) return 0;
        db.LoginRemovals.RemoveRange(logins);
        var ids = old.Select(r => r.Id).ToList();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.SentMails.Where(m => m.RelatedId != null && ids.Contains(m.RelatedId.Value)).ExecuteDeleteAsync(ct);
        await db.OutboxMails.Where(m => m.RelatedId != null && ids.Contains(m.RelatedId.Value)).ExecuteDeleteAsync(ct);
        db.DataSubjectRequests.RemoveRange(old);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return old.Count + logins.Count;
    }
}
