using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

/// <summary>
/// How one member was invited to a general assembly (UC-B-04): the mail that was sent, or a letter that a person recorded as
/// delivered. A member admitted after the invitation gets a row only with the letter.
/// </summary>
public sealed class AssemblyInvitation : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MeetingId { get; set; }
    public Guid MemberId { get; set; }
    /// <summary>Entry of the mail log. Its <see cref="SentMail.Error"/> says whether the mail failed finally.</summary>
    public long? SentMailId { get; set; }
    public DateOnly? DeliveredOn { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
    public string? RecordedBy { get; set; }
}

public enum LetterReason { NoAddress, MailFailed, NoMail }

/// <param name="Late">Delivered after the last day of the notice period.</param>
public sealed record AssemblyLetterDto(Guid MemberId, int? Number, string Name, string Reason, bool HasPostalAddress, DateOnly? DeliveredOn, string? RecordedBy, bool Late);

/// <param name="LastDay">Last day on which an invitation is in time.</param>
/// <param name="DaysLeft">Days until then; negative once the period is over.</param>
public sealed record AssemblyLettersDto(int Invited, int ByLetter, int Open, DateOnly LastDay, int DaysLeft, List<AssemblyLetterDto> Letters);

public sealed record AssemblyWarningDto(Guid MeetingId, DateTimeOffset StartsAt, int Open, DateOnly LastDay, int DaysLeft);

/// <param name="Reason">Why the mail does not count; null: it was sent and has not failed.</param>
public sealed record InvitedPerson(Member Member, AssemblyInvitation? Row, LetterReason? Reason)
{
    public bool Invited => Reason is null || Row?.DeliveredOn is not null;
}

public static class AssemblyInvitations
{
    /// <param name="members">Who is to be invited: the active members of today.</param>
    public static async Task<List<InvitedPerson>> PeopleAsync(VereinsDb db, Meeting m, List<Member> members, CancellationToken ct)
    {
        var rows = await db.AssemblyInvitations.Where(r => r.MeetingId == m.Id).ToDictionaryAsync(r => r.MemberId, ct);
        var mails = await db.SentMails.AsNoTracking().Where(s => s.RelatedId == m.Id && s.Kind == GovernanceService.InvitationKind).ToListAsync(ct);
        var byId = mails.ToDictionary(s => s.Id);
        // Invitations from before the rows were stored are only known by address. A household shares one: if one of its mails
        // failed, it is not known whose, so everybody at the address is shown.
        var linked = rows.Values.Select(r => r.SentMailId).ToHashSet();
        var byAddress = mails.Where(s => !linked.Contains(s.Id)).ToLookup(s => s.To.Trim().ToLowerInvariant());
        var household = members.Where(x => rows.GetValueOrDefault(x.Id)?.SentMailId is null).ToLookup(x => x.Email.Trim().ToLowerInvariant());

        return members.Select(x =>
        {
            var row = rows.GetValueOrDefault(x.Id);
            var address = x.Email.Trim().ToLowerInvariant();
            bool? mailed; // null: no mail is known
            if (row?.SentMailId is { } id) mailed = !byId.TryGetValue(id, out var mail) || mail.Error is null;
            else if (address == "" || !byAddress[address].Any()) mailed = null;
            else mailed = byAddress[address].Count(s => s.Error is null) >= household[address].Count();
            return new InvitedPerson(x, row, mailed == true ? null : address == "" ? LetterReason.NoAddress : mailed == false ? LetterReason.MailFailed : LetterReason.NoMail);
        }).ToList();
    }

    /// <summary>Puts the numbers as of now on an open general assembly; closed minutes keep theirs. The caller decides whether to save.</summary>
    public static async Task RefreshCountAsync(VereinsDb db, Meeting m, List<Member> members, CancellationToken ct)
    {
        if (m.Body != ResolutionBody.GeneralAssembly || m.InvitationSentAt is null || m.ClosedAt is not null) return;
        var people = await PeopleAsync(db, m, members, ct);
        (m.InvitedCount, m.NotInvitedCount) = (people.Count(p => p.Invited), people.Count(p => !p.Invited));
    }
}

public sealed record LettersDeliveredInput(List<Guid>? MemberIds, DateOnly? DeliveredOn);

/// <summary>
/// Who was really invited to a general assembly, and who needs a letter. It only shows this: a missing invitation never
/// blocks the assembly, its resolutions or its closing.
/// </summary>
public sealed class AssemblyInvitationService(VereinsDb db, GovernanceService governance, TimeProvider clock, IOptions<ClubOptions> club, ICurrentActor actor)
{
    private DateOnly LastDay(Meeting m) => ClubTime.Date(m.StartsAt).AddDays(-club.Value.GeneralAssemblyNoticeDays);

    public async Task<AssemblyLettersDto> GetAsync(Guid meetingId, CancellationToken ct = default) 
    {
        var m = await MeetingAsync(meetingId, ct);
        return Describe(m, await PeopleAsync(m, ct));
    }

    /// <summary>Open assemblies with members who still need a letter.</summary>
    public async Task<List<AssemblyWarningDto>> WarningsAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var result = new List<AssemblyWarningDto>();
        foreach (var m in await db.Meetings.AsNoTracking().Where(m => m.Body == ResolutionBody.GeneralAssembly && m.InvitationSentAt != null && m.ClosedAt == null && m.StartsAt > now)
            .OrderBy(m => m.StartsAt).ToListAsync(ct))
            if (Describe(m, await PeopleAsync(m, ct)) is { Open: > 0 } d) result.Add(new(m.Id, m.StartsAt, d.Open, d.LastDay, d.DaysLeft));
        return result;
    }

    /// <summary>The letters that are still needed, or the one of a member.</summary>
    public async Task<byte[]> PdfAsync(Guid meetingId, Guid? memberId, CancellationToken ct = default)
    {
        var m = await MeetingAsync(meetingId, ct);
        var people = (await PeopleAsync(m, ct)).Where(p => p.Reason is not null && (memberId is null ? !p.Invited : p.Member.Id == memberId)).Select(p => p.Member).ToList();
        if (people.Count == 0) throw new DomainException("Es ist kein Brief nötig.");
        return InvitationLetterPdf.Render(club.Value, people, governance.InvitationSubject(m), governance.InvitationText(m), ClubTime.Today(clock));
    }

    /// <summary>Records letters as delivered on the real day. A day after the notice period is accepted and shown as late.</summary>
    public async Task<AssemblyLettersDto> DeliveredAsync(Guid meetingId, LettersDeliveredInput input, CancellationToken ct = default)
    {
        var ids = (input.MemberIds ?? []).Distinct().ToList();
        if (ids.Count == 0) throw new DomainException("Bitte mindestens ein Mitglied auswählen.");
        if (input.DeliveredOn is not { } day) throw new DomainException("Bitte den Tag der Zustellung angeben.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var m = await LockAsync(meetingId, ct);
        if (day > ClubTime.Today(clock)) throw new DomainException("Der Tag der Zustellung darf nicht in der Zukunft liegen.");
        if (day < ClubTime.Date(m.InvitationSentAt!.Value)) throw new DomainException("Der Tag der Zustellung kann nicht vor der Einladung liegen.");
        if (day > ClubTime.Date(m.StartsAt)) throw new DomainException("Der Tag der Zustellung kann nicht nach der Versammlung liegen.");
        var people = (await PeopleAsync(m, ct)).ToDictionary(p => p.Member.Id);
        foreach (var id in ids)
        {
            if (!people.TryGetValue(id, out var p)) throw new DomainException("Nur aktive Mitglieder sind zur Generalversammlung eingeladen.");
            if (p.Invited) throw new DomainException($"{p.Member.FullName} ist bereits eingeladen.");
            var row = p.Row;
            if (row is null) db.AssemblyInvitations.Add(row = new AssemblyInvitation { MeetingId = m.Id, MemberId = id });
            (row.DeliveredOn, row.RecordedAt, row.RecordedBy) = (day, clock.GetUtcNow(), actor.Name);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(meetingId, ct);
    }

    /// <summary>Takes back a delivery recorded by mistake; the audit log keeps both.</summary>
    public async Task<AssemblyLettersDto> UndoAsync(Guid meetingId, Guid memberId, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(meetingId, ct);
        var row = await db.AssemblyInvitations.SingleOrDefaultAsync(r => r.MeetingId == meetingId && r.MemberId == memberId && r.DeliveredOn != null, ct)
            ?? throw new DomainException("Für dieses Mitglied ist keine Zustellung vermerkt.");
        (row.DeliveredOn, row.RecordedAt, row.RecordedBy) = (null, null, null);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(meetingId, ct);
    }

    private async Task<Meeting> MeetingAsync(Guid id, CancellationToken ct)
    {
        var m = await db.Meetings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new DomainException("Sitzung nicht gefunden.");
        if (m.Body != ResolutionBody.GeneralAssembly) throw new DomainException("Einladungen per Brief gibt es nur zur Generalversammlung.");
        if (m.InvitationSentAt is null) throw new DomainException("Die Einladung wurde noch nicht verschickt.");
        return m;
    }

    /// <summary>One change at a time, and none after closing: the minutes state who was invited.</summary>
    private async Task<Meeting> LockAsync(Guid id, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM meetings WHERE id = {id} FOR UPDATE", ct);
        var m = await MeetingAsync(id, ct);
        if (m.ClosedAt is not null) throw new DomainException("Die Sitzung ist abgeschlossen.");
        return m;
    }

    private async Task<List<InvitedPerson>> PeopleAsync(Meeting m, CancellationToken ct) =>
        await AssemblyInvitations.PeopleAsync(db, m, await governance.InviteesAsync(m, ct), ct);

    private AssemblyLettersDto Describe(Meeting m, List<InvitedPerson> people)
    {
        var last = LastDay(m);
        return new(people.Count(p => p.Invited), people.Count(p => p.Reason is not null && p.Row?.DeliveredOn is not null), people.Count(p => !p.Invited), last,
            last.DayNumber - ClubTime.Today(clock).DayNumber,
            people.Where(p => p.Reason is not null).OrderBy(p => p.Invited).ThenBy(p => p.Member.Number).Select(p => new AssemblyLetterDto(p.Member.Id, p.Member.Number, p.Member.FullName,
                p.Reason.ToString()!, !string.IsNullOrWhiteSpace(p.Member.Street) && !string.IsNullOrWhiteSpace(p.Member.City), p.Row?.DeliveredOn, p.Row?.RecordedBy,
                p.Row?.DeliveredOn > last)).ToList());
    }
}

public static class AssemblyInvitationEndpoints
{
    public static RouteGroupBuilder MapAssemblyInvitations(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/meetings").RequireAuthorization(Policies.Praesidium);
        g.MapGet("/assembly-letters", (AssemblyInvitationService s, CancellationToken ct) => s.WarningsAsync(ct));
        g.MapGet("/{id:guid}/letters", (Guid id, AssemblyInvitationService s, CancellationToken ct) => s.GetAsync(id, ct));
        g.MapGet("/{id:guid}/letters.pdf", async (Guid id, Guid? memberId, AssemblyInvitationService s, CancellationToken ct) =>
            Results.File(await s.PdfAsync(id, memberId, ct), "application/pdf", "Einladungen.pdf"));
        g.MapPost("/{id:guid}/letters/delivered", (Guid id, LettersDeliveredInput input, AssemblyInvitationService s, CancellationToken ct) => s.DeliveredAsync(id, input, ct));
        g.MapDelete("/{id:guid}/letters/{memberId:guid}", (Guid id, Guid memberId, AssemblyInvitationService s, CancellationToken ct) => s.UndoAsync(id, memberId, ct));
        return api;
    }
}
