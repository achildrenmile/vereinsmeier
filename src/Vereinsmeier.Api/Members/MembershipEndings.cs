using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Members;

/// <summary>How the member was informed in writing.</summary>
public enum EndingNotice { Email, Letter, HandedOver }

/// <summary>The club ended a membership because of arrears or by an expulsion (UC-M-05). The reason is in <see cref="EndingReason"/>.</summary>
public sealed class MembershipEnding : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MemberId { get; set; }
    public ExitReason Reason { get; set; }
    public Guid ResolutionId { get; set; }
    public DateOnly MeetingOn { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public string RecordedBy { get; set; } = "";
    /// <summary>Real day on which the member was informed; null: still open.</summary>
    public DateOnly? InformedOn { get; set; }
    public EndingNotice? InformedBy { get; set; }
    public DateTimeOffset? InformedRecordedAt { get; set; }
    public string? InformedRecordedBy { get; set; }
}

/// <summary>One version of the reason. A correction adds a row, so the earlier text stays visible for the Präsidium.</summary>
public sealed class EndingReason : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EndingId { get; set; }
    [AuditRedacted] public string Text { get; set; } = "";
    public DateTimeOffset WrittenAt { get; set; }
    public string WrittenBy { get; set; } = "";
}

public sealed record EndingReasonDto(string Text, DateTimeOffset WrittenAt, string WrittenBy);

/// <param name="NoticeFailed">The mail to the member could not be delivered, so the information is still open.</param>
/// <param name="NoticeOpen">An expulsion needs written information; for arrears the letter is an offer.</param>
public sealed record EndingDto(string Reason, Guid ResolutionId, string ResolutionLabel, DateOnly ResolutionDate, DateOnly MeetingOn, DateTimeOffset RecordedAt, string RecordedBy,
    List<EndingReasonDto> Reasons, DateOnly? InformedOn, string? InformedBy, string? InformedRecordedBy, bool NoticeFailed, bool NoticeOpen, bool CanMail);

public sealed record EndingReasonInput(string? Text);

public sealed record EndingInformedInput(DateOnly On, EndingNotice By);

public sealed record EndingMailDto(string To, string Subject, string Body, string FileName);

public sealed record OpenNoticeDto(Guid MemberId, string Name, int? Number, DateOnly ResolutionDate, bool Failed);

/// <param name="Facts">Text to prefill the reason with.</param>
public sealed record ArrearsFactsDto(string Facts, DateOnly? EndingFrom, bool Possible);

public sealed record EndingAttentionDto(List<ArrearsCaseDto> Arrears, List<OpenNoticeDto> Notices);

/// <summary>Rules and queries that other modules use.</summary>
public static class MembershipEndings
{
    public const string MailKind = "termination-letter";

    public static string RequireGround(string? text) => Input.Required(text, "Begründung", 4000);

    /// <summary>The statutes allow the ending only from a certain day, and only while a claim is open.</summary>
    public static async Task RequireArrearsAsync(VereinsDb db, Member member, DateOnly date, DateOnly today, ClubOptions club, CancellationToken ct)
    {
        var open = (await db.FeeClaims.AsNoTracking().Where(c => c.MemberId == member.Id && c.Status == ClaimStatus.Open).ToListAsync(ct)).Where(c => c.Outstanding > 0).ToList();
        if (open.Count == 0) throw new DomainException("Dieses Mitglied hat keinen offenen Beitrag. Eine Beendigung wegen Beitragsrückstand ist nicht möglich.");
        if (Earliest(open, member, club) is not { } from)
            throw new DomainException("Für die Vorschreibung an dieses Mitglied ohne E-Mail-Adresse ist keine Zustellung vermerkt. Der Beitragsrückstand zählt erst ab der Zustellung.");
        if (today < from || date < from)
            throw new DomainException($"Die Statuten erlauben die Beendigung erst nach {(club.TerminationSuggestionMonths == 1 ? "einem vollen Monat" : $"{club.TerminationSuggestionMonths} vollen Monaten")} Beitragsrückstand, hier ab {from:dd.MM.yyyy}.");
    }

    public static DateOnly? Earliest(IEnumerable<FeeClaim> open, Member member, ClubOptions club) =>
        open.Select(c => Dunning.EndingFrom(c, string.IsNullOrWhiteSpace(member.Email), club)).Where(d => d is not null).Min();

    /// <summary>The current reason per resolution.</summary>
    public static async Task<ILookup<Guid, (Guid MemberId, string Text)>> CurrentReasonsAsync(VereinsDb db, List<Guid> resolutionIds, CancellationToken ct) =>
        (await (from e in db.MembershipEndings.AsNoTracking() join r in db.EndingReasons.AsNoTracking() on e.Id equals r.EndingId where resolutionIds.Contains(e.ResolutionId) select new { e, r }).ToListAsync(ct))
        .GroupBy(x => x.e.Id).Select(g => g.MaxBy(x => x.r.WrittenAt)!).ToLookup(x => x.e.ResolutionId, x => (x.e.MemberId, x.r.Text));

    public static async Task<List<Guid>> IdsAsync(VereinsDb db, Guid memberId, CancellationToken ct)
    {
        var endings = await db.MembershipEndings.Where(e => e.MemberId == memberId).Select(e => e.Id).ToListAsync(ct);
        return [.. endings, .. await db.EndingReasons.Where(r => endings.Contains(r.EndingId)).Select(r => r.Id).ToListAsync(ct)];
    }

    /// <summary>For the member's own export: every version of the reason, without the logins of others.</summary>
    public static async Task<object> ExportAsync(VereinsDb db, Guid memberId, CancellationToken ct)
    {
        var endings = await db.MembershipEndings.AsNoTracking().Where(e => e.MemberId == memberId).OrderBy(e => e.RecordedAt).ToListAsync(ct);
        var ids = endings.Select(e => e.Id).ToList();
        var reasons = (await db.EndingReasons.AsNoTracking().Where(r => ids.Contains(r.EndingId)).OrderBy(r => r.WrittenAt).ToListAsync(ct)).ToLookup(r => r.EndingId);
        return endings.Select(e => new
        {
            Kind = e.Reason.ToString(), e.ResolutionId, e.MeetingOn, e.RecordedAt, reasons = reasons[e.Id].Select(r => new { r.Text, r.WrittenAt }), e.InformedOn, InformedBy = e.InformedBy?.ToString(),
        }).ToList();
    }

    /// <summary>Part of the anonymisation: the reasons go, kind, dates and resolution stay. The caller saves.</summary>
    public static async Task AnonymiseAsync(VereinsDb db, Guid memberId, string fullName, CancellationToken ct)
    {
        foreach (var r in await db.EndingReasons.Where(r => db.MembershipEndings.Any(e => e.Id == r.EndingId && e.MemberId == memberId)).ToListAsync(ct))
        {
            AuditRedaction.Mark(r);
            db.EndingReasons.Remove(r);
        }
        // The agenda items name the member, and so do the invitations that quote them and the reports to the Präsidium.
        var items = await db.MeetingAgendaClaims.Where(a => db.FeeClaims.Any(c => c.Id == a.ClaimId && c.MemberId == memberId)).ToListAsync(ct);
        var meetings = items.Select(a => a.MeetingId).Distinct().ToList();
        foreach (var m in await db.Meetings.Where(m => meetings.Contains(m.Id)).ToListAsync(ct))
        {
            AuditRedaction.Mark(m);
            m.Agenda = m.Agenda.Select((line, i) => items.Any(a => a.MeetingId == m.Id && a.Item == i) ? MeetingAgenda.AnonymisedItem : line).ToList();
        }
        await db.OutboxMails.Where(o => o.Kind == GovernanceService.InvitationKind && o.RelatedId != null && meetings.Contains(o.RelatedId.Value)).ExecuteDeleteAsync(ct);
        if (fullName != "") await db.OutboxMails.Where(o => o.Kind == ArrearsReportJob.Kind && o.Body.Contains(fullName)).ExecuteDeleteAsync(ct);
    }
}

/// <summary>Reason and written information after the club ended a membership. Only for the Präsidium.</summary>
public sealed class MembershipEndingService(VereinsDb db, ICurrentActor actor, TimeProvider clock, IOptions<ClubOptions> club, MemberLifecycleService lifecycle, PraesidiumMail mail, ArrearsService arrears)
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");
    private DateOnly Today => ClubTime.Today(clock);

    private async Task<(Member Member, MembershipEnding Ending)> FindAsync(Guid memberId, CancellationToken ct)
    {
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        var ending = await db.MembershipEndings.Where(e => e.MemberId == memberId).OrderByDescending(e => e.RecordedAt).FirstOrDefaultAsync(ct)
            ?? throw new DomainException("Für dieses Mitglied ist keine Beendigung durch den Verein mit Begründung erfasst.");
        return member.AnonymisedAt is null ? (member, ending) : throw new DomainException("Das Mitglied ist schon anonymisiert.");
    }

    public async Task<EndingDto?> GetAsync(Guid memberId, CancellationToken ct = default)
    {
        var e = await db.MembershipEndings.AsNoTracking().Where(x => x.MemberId == memberId).OrderByDescending(x => x.RecordedAt).FirstOrDefaultAsync(ct);
        if (e is null || await db.Members.FindAsync([memberId], ct) is not { } m || await ResolutionLookup.FindAsync(db, e.ResolutionId, ResolutionUse.HistoricalSource, ct) is not { } r) return null;
        var reasons = await db.EndingReasons.AsNoTracking().Where(x => x.EndingId == e.Id).OrderByDescending(x => x.WrittenAt).Select(x => new EndingReasonDto(x.Text, x.WrittenAt, x.WrittenBy)).ToListAsync(ct);
        var failed = e.InformedBy == EndingNotice.Email && (await FailedMailsAsync([memberId], ct)).Contains(memberId);
        return new(e.Reason.ToString(), r.Id, r.Label, r.Date, e.MeetingOn, e.RecordedAt, e.RecordedBy, reasons, e.InformedOn, e.InformedBy?.ToString(), e.InformedRecordedBy,
            failed, e.Reason == ExitReason.Expelled && (e.InformedOn is null || failed), m.AnonymisedAt is null && HasAddress(m));
    }

    /// <summary>Members whose latest mail with the letter failed finally.</summary>
    private async Task<HashSet<Guid>> FailedMailsAsync(List<Guid> memberIds, CancellationToken ct) =>
        (await db.SentMails.AsNoTracking().Where(s => s.Kind == MembershipEndings.MailKind && s.RelatedId != null && memberIds.Contains(s.RelatedId.Value)).ToListAsync(ct))
        .GroupBy(s => s.RelatedId!.Value).Where(g => g.MaxBy(s => s.Id)!.Error is not null).Select(g => g.Key).ToHashSet();

    private static bool HasAddress(Member m) => MailboxAddress.TryParse(m.Email, out var a) && a.Address.IndexOf('@') > 0;

    /// <summary>Corrects the reason; the earlier text stays.</summary>
    public async Task CorrectAsync(Guid memberId, EndingReasonInput input, CancellationToken ct = default)
    {
        var text = MembershipEndings.RequireGround(input.Text);
        var (_, ending) = await FindAsync(memberId, ct);
        var last = await db.EndingReasons.Where(r => r.EndingId == ending.Id).OrderByDescending(r => r.WrittenAt).Select(r => r.Text).FirstOrDefaultAsync(ct);
        if (text == last) throw new DomainException("Der Text ist unverändert.");
        db.EndingReasons.Add(new EndingReason { EndingId = ending.Id, Text = text, WrittenAt = clock.GetUtcNow(), WrittenBy = actor.Name });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Records the real day and the way in which the member got the letter.</summary>
    public async Task InformedAsync(Guid memberId, EndingInformedInput input, CancellationToken ct = default)
    {
        var (_, ending) = await FindAsync(memberId, ct);
        if (!Enum.IsDefined(input.By)) throw new DomainException("Bitte angeben, wie das Mitglied informiert wurde.");
        var decided = (await ResolutionLookup.FindAsync(db, ending.ResolutionId, ResolutionUse.HistoricalSource, ct))!.Date;
        if (input.On > Today) throw new DomainException("Das Datum der Information darf nicht in der Zukunft liegen.");
        if (input.On < decided) throw new DomainException($"Das Datum der Information liegt vor dem Beschluss vom {decided:dd.MM.yyyy}.");
        Inform(ending, input.On, input.By);
        await db.SaveChangesAsync(ct);
    }

    private void Inform(MembershipEnding e, DateOnly on, EndingNotice by) =>
        (e.InformedOn, e.InformedBy, e.InformedRecordedAt, e.InformedRecordedBy) = (on, by, clock.GetUtcNow(), actor.Name);

    /// <summary>What the mail would contain. The reason is only in the attached letter.</summary>
    public async Task<EndingMailDto> MailAsync(Guid memberId, CancellationToken ct = default) => (await BuildMailAsync(memberId, ct)).Mail;

    private async Task<(EndingMailDto Mail, byte[] Pdf, MembershipEnding Ending)> BuildMailAsync(Guid memberId, CancellationToken ct)
    {
        var (member, ending) = await FindAsync(memberId, ct);
        if (!HasAddress(member)) throw new DomainException("Für dieses Mitglied ist keine gültige E-Mail-Adresse gespeichert. Bitte den Brief ausdrucken.");
        var (pdf, file) = await lifecycle.TerminationLetterAsync(memberId, ct) ?? throw new DomainException("Es gibt kein Schreiben zu dieser Beendigung.");
        var body = $"Liebe/r {member.FirstName},\n\nim Anhang findest du das Schreiben des Präsidiums zum Ende deiner Mitgliedschaft am {member.ExitDate?.ToString("dd.MM.yyyy", De)}.\n\n"
            + $"Mit freundlichen Grüßen\nDas Präsidium von {club.Value.Name}";
        return (new(member.Email.Trim(), $"Ende deiner Mitgliedschaft bei {club.Value.Name}", body, file), pdf, ending);
    }

    /// <summary>A person sends the letter after the preview. That day counts as the information, unless the mail fails finally.</summary>
    public async Task SendAsync(Guid memberId, CancellationToken ct = default)
    {
        var (message, pdf, ending) = await BuildMailAsync(memberId, ct);
        await mail.QueueAsync(message.To, message.Subject, message.Body, MembershipEndings.MailKind, memberId, [(message.FileName, pdf, "application/pdf")], ct);
        Inform(ending, Today, EndingNotice.Email);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The facts to prefill the reason with, and from when the statutes allow the ending.</summary>
    public async Task<ArrearsFactsDto> FactsAsync(Guid memberId, CancellationToken ct = default)
    {
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        var open = (await db.FeeClaims.AsNoTracking().Where(c => c.MemberId == memberId && c.Status == ClaimStatus.Open).ToListAsync(ct)).Where(c => c.Outstanding > 0).ToList();
        var from = MembershipEndings.Earliest(open, member, club.Value);
        return new(await arrears.FactsAsync(memberId, ct), from, from <= Today);
    }

    /// <summary>Dashboard: open claims after the last reminder, and expulsions without recorded information of the member.</summary>
    public async Task<EndingAttentionDto> AttentionAsync(CancellationToken ct = default)
    {
        var list = await (from e in db.MembershipEndings.AsNoTracking() join m in db.Members.AsNoTracking() on e.MemberId equals m.Id join r in db.Resolutions.AsNoTracking() on e.ResolutionId equals r.Id
            where e.Reason == ExitReason.Expelled && m.AnonymisedAt == null && (e.InformedOn == null || e.InformedBy == EndingNotice.Email) orderby e.RecordedAt select new { e, m, r.Date }).ToListAsync(ct);
        var failed = await FailedMailsAsync(list.Select(x => x.m.Id).ToList(), ct);
        return new(await arrears.CasesAsync(ct), list.Where(x => x.e.InformedOn is null || failed.Contains(x.m.Id))
            .Select(x => new OpenNoticeDto(x.m.Id, x.m.FullName, x.m.Number, x.Date, x.e.InformedOn is not null)).ToList());
    }
}

public static class MembershipEndingEndpoints
{
    public static RouteGroupBuilder MapMembershipEndings(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/members").RequireAuthorization(Policies.Praesidium);
        g.MapGet("/endings/attention", (MembershipEndingService s, CancellationToken ct) => s.AttentionAsync(ct));
        g.MapGet("/{id:guid}/arrears-facts", (Guid id, MembershipEndingService s, CancellationToken ct) => s.FactsAsync(id, ct));
        g.MapGet("/{id:guid}/ending", async (Guid id, MembershipEndingService s, CancellationToken ct) => await s.GetAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());
        g.MapPost("/{id:guid}/ending/reason", async (Guid id, EndingReasonInput input, MembershipEndingService s, CancellationToken ct) => { await s.CorrectAsync(id, input, ct); return Results.NoContent(); });
        g.MapPost("/{id:guid}/ending/informed", async (Guid id, EndingInformedInput input, MembershipEndingService s, CancellationToken ct) => { await s.InformedAsync(id, input, ct); return Results.NoContent(); });
        g.MapGet("/{id:guid}/ending/mail", (Guid id, MembershipEndingService s, CancellationToken ct) => s.MailAsync(id, ct));
        g.MapPost("/{id:guid}/ending/mail", async (Guid id, MembershipEndingService s, CancellationToken ct) => { await s.SendAsync(id, ct); return Results.NoContent(); });
        return api;
    }
}
