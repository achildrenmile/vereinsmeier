using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Api.Governance;

public sealed record MeetingInput(ResolutionBody Body, DateTimeOffset StartsAt, string? Location, string? OnlineLink, List<string> Agenda, List<AgendaClaimInput>? AgendaClaims = null);

/// <param name="Item">Index of the agenda item.</param>
public sealed record AgendaClaimInput(int Item, Guid ClaimId);

public sealed record InvitedInput(List<Guid>? MemberIds);

public sealed record MeetingResolutionInput(string Title, string Text, int Yes, int No, int Abstain, bool? ChairVotedYes, bool RequiresAllPraesidium,
    List<Guid>? ConflictedMemberIds = null, List<Guid>? MemberIds = null, List<Guid>? CashEntryIds = null, ResolutionKind Kind = ResolutionKind.Ordinary);

/// <param name="Failed">The mail that failed finally; null: no mail was sent to this member.</param>
public sealed record NotInvited(Member Member, SentMail? Failed, AssemblyInvitation? Row);

public sealed partial class GovernanceService(VereinsDb db, TimeProvider clock, IOptions<ClubOptions> club, IMailSender mail, ILogger<GovernanceService> log)
{
    private ClubOptions Club => club.Value;

    public async Task<Meeting> CreateAsync(MeetingInput input, CancellationToken ct = default)
    {
        if (input.StartsAt <= clock.GetUtcNow()) throw new DomainException("Der Termin muss in der Zukunft liegen.");
        if (input.Agenda.Count == 0 || input.Agenda.Any(string.IsNullOrWhiteSpace)) throw new DomainException("Die Tagesordnung braucht mindestens einen Punkt.");
        if (string.IsNullOrWhiteSpace(input.Location) && string.IsNullOrWhiteSpace(input.OnlineLink))
            throw new DomainException("Ort oder Online-Link ist Pflicht.");
        var m = new Meeting { Body = input.Body, StartsAt = input.StartsAt, Location = input.Location, OnlineLink = input.OnlineLink, Agenda = input.Agenda };
        db.Meetings.Add(m);
        var linked = input.AgendaClaims ?? [];
        if (linked.Count > 0)
        {
            var ids = linked.Select(l => l.ClaimId).Distinct().ToList();
            if (m.Body != ResolutionBody.Praesidium || ids.Count != linked.Count || linked.Any(l => l.Item < 0 || l.Item >= m.Agenda.Count) || linked.DistinctBy(l => l.Item).Count() != linked.Count
                || await db.FeeClaims.CountAsync(c => ids.Contains(c.Id), ct) != ids.Count)
                throw new DomainException("Die Verknüpfung der Tagesordnung mit den Beiträgen ist ungültig. Bitte die Seite neu laden.");
            db.MeetingAgendaClaims.AddRange(linked.Select(l => new MeetingAgendaClaim { MeetingId = m.Id, Item = l.Item, ClaimId = l.ClaimId }));
        }
        await db.SaveChangesAsync(ct);
        return m;
    }

    /// <summary>Who is invited: GA = all members on that day (<see cref="Membership.On"/>) of every type, also those without a vote; Präsidium = members with a Präsidium function on the day of the meeting.</summary>
    public async Task<List<Member>> InviteesAsync(Meeting m, CancellationToken ct = default)
    {
        return m.Body == ResolutionBody.GeneralAssembly
            ? await db.Members.Where(Membership.On(ClubTime.Date(m.StartsAt))).OrderBy(x => x.Number).ToListAsync(ct)
            : await Offices.OfficeDirectory.PraesidiumAsync(db, Club.Offices, DayOf(m), ct);
    }

    /// <summary>Whose functions count: the Präsidium on the day of the meeting; a general assembly still has the one from before its own elections.</summary>
    private static DateOnly DayOf(Meeting m) => ClubTime.Date(m.StartsAt) is var day && m.Body == ResolutionBody.GeneralAssembly ? day.AddDays(-1) : day;

    /// <summary>Sends the invitation by email. A GA invitation must go out at least the configured notice period before.</summary>
    public async Task<Meeting> InviteAsync(Guid meetingId, CancellationToken ct = default)
    {
        var m = await db.Meetings.FindAsync([meetingId], ct) ?? throw new DomainException("Sitzung nicht gefunden.");
        if (m.InvitationSentAt is not null) throw new DomainException("Die Einladung wurde bereits verschickt.");
        var now = clock.GetUtcNow();
        if (m.Body == ResolutionBody.GeneralAssembly && m.StartsAt - now < TimeSpan.FromDays(Club.GeneralAssemblyNoticeDays))
            throw new DomainException($"Die Einladung zur Generalversammlung muss mindestens {Club.GeneralAssemblyNoticeDays} Tage vorher verschickt werden.");

        var invitees = await InviteesAsync(m, ct);
        if (invitees.Count == 0) throw new DomainException("Es gibt niemanden einzuladen.");
        var subject = InvitationSubject(m);
        var body = InvitationText(m, await MeetingAgenda.LinesAsync(db, m, ct));

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var sent = new List<(Member Member, SentMail Mail)>();
        foreach (var member in invitees)
            sent.Add((member, await SendLoggedAsync(member.Email, subject, $"Liebe/r {member.FirstName},\n\n{body}", InvitationKind, m.Id, ct)));

        m.InvitationSentAt = now;
        m.InvitedCount = sent.Count(x => x.Mail.Error is null);
        if (m.Body == ResolutionBody.Praesidium) m.InvitedMemberIds = sent.Where(x => x.Mail.Error is null).Select(x => x.Member.Id).ToList();
        await db.SaveChangesAsync(ct);
        // Which mail belongs to whom: by address alone this is lost as soon as an address is corrected.
        db.AssemblyInvitations.AddRange(sent.Select(x => new AssemblyInvitation { MeetingId = m.Id, MemberId = x.Member.Id, SentMailId = x.Mail.Id }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return m;
    }

    public const string InvitationKind = "invitation";

    public string InvitationSubject(Meeting m) => m.Body == ResolutionBody.GeneralAssembly
        ? $"Einladung zur Generalversammlung {Club.Name} am {D(m.StartsAt, "dd.MM.yyyy")}"
        : $"Einladung zur Präsidiumssitzung am {D(m.StartsAt, "dd.MM.yyyy")}";

    /// <summary>See <see cref="AssemblyInvitations.RefreshCountAsync"/>. For reading; nothing is saved here.</summary>
    public async Task<Meeting> WithInvitedCountAsync(Meeting m, CancellationToken ct = default)
    {
        if (m is { Body: ResolutionBody.GeneralAssembly, InvitationSentAt: not null, ClosedAt: null }) await AssemblyInvitations.RefreshCountAsync(db, m, await InviteesAsync(m, ct), ct);
        return m;
    }

    /// <summary>Members of the Präsidium on the day of the meeting for whom no invitation is recorded, or whose mail failed finally.</summary>
    public async Task<List<NotInvited>> NotInvitedAsync(Meeting m, CancellationToken ct = default)
    {
        if (m is not { Body: ResolutionBody.Praesidium, InvitationSentAt: not null, InvitedMemberIds: { } mailed }) return [];
        var mails = await db.SentMails.Where(s => s.Kind == InvitationKind && s.RelatedId == m.Id).ToListAsync(ct);
        var rows = await db.AssemblyInvitations.Where(r => r.MeetingId == m.Id).ToDictionaryAsync(r => r.MemberId, ct);
        var linked = rows.Values.Select(r => r.SentMailId).ToHashSet();
        var result = new List<NotInvited>();
        foreach (var x in (await InviteesAsync(m, ct)).Where(x => m.InvitedOtherwiseIds?.Contains(x.Id) != true))
        {
            var row = rows.GetValueOrDefault(x.Id);
            // Invitations from before the rows were stored for the Präsidium are only known by address.
            var failed = mails.FirstOrDefault(s => s.Error is not null && (row?.SentMailId is { } id ? s.Id == id
                : !linked.Contains(s.Id) && string.Equals(s.To, x.Email, StringComparison.OrdinalIgnoreCase)));
            if (!mailed.Contains(x.Id) || failed is not null) result.Add(new(x, failed, row));
        }
        return result;
    }

    /// <summary>
    /// Sends the invitation again to members whose mail failed finally (UC-B-01), and to nobody else. The failed mail itself goes out
    /// again, to the address of today, so that nobody can get it twice.
    /// </summary>
    public async Task<Meeting> ResendInvitationAsync(Guid meetingId, List<Guid>? memberIds, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Two people who click at the same time: the second one waits and then finds nothing that failed.
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM meetings WHERE id = {meetingId} FOR UPDATE", ct);
        var m = await db.Meetings.FindAsync([meetingId], ct) ?? throw new DomainException("Sitzung nicht gefunden.");
        if (m.Body != ResolutionBody.Praesidium) throw new DomainException("Zur Generalversammlung gibt es für nicht zugestellte Einladungen einen Brief.");
        if (m.ClosedAt is not null) throw new DomainException("Die Sitzung ist abgeschlossen.");
        if (m.StartsAt <= clock.GetUtcNow()) throw new DomainException("Die Sitzung hat schon begonnen. Eine Einladung per E-Mail hilft jetzt nicht mehr.");
        var open = (await NotInvitedAsync(m, ct)).ToDictionary(x => x.Member.Id);
        var ids = (memberIds ?? []).Distinct().ToList();
        if (ids.Count == 0) throw new DomainException("Bitte mindestens ein Mitglied auswählen.");
        foreach (var id in ids)
        {
            if (!open.TryGetValue(id, out var x) || x.Failed is not { } failed)
                throw new DomainException("Noch einmal gesendet wird nur eine Einladung, deren E-Mail fehlgeschlagen ist. Bitte die Seite neu laden.");
            var member = x.Member;
            var mail = failed.OutboxMailId is { } outbox ? (await db.OutboxMails.FromSql($"SELECT * FROM outbox_mails WHERE id = {outbox} FOR UPDATE").ToListAsync(ct)).SingleOrDefault() : null;
            if (!MimeKit.MailboxAddress.TryParse(member.Email, out var address) || address.Address.IndexOf('@') <= 0)
                throw new DomainException($"{member.FullName} hat keine gültige E-Mail-Adresse. Bitte auf anderem Weg einladen und das vermerken.");
            if (mail is not null)
            {
                if (mail.Status != OutboxStatus.Failed) throw new DomainException($"Die Einladung an {member.FullName} wird gerade verschickt.");
                (mail.To, failed.To) = (address.Address, address.Address);
                await MailOutbox.RequeueAsync(db, mail, clock.GetUtcNow(), ct);
            }
            else
            {
                // It never got as far as the outbox, e.g. because of an invalid address.
                failed = await SendLoggedAsync(address.Address, InvitationSubject(m), $"Liebe/r {member.FirstName},\n\n{InvitationText(m, await MeetingAgenda.LinesAsync(db, m, ct))}", InvitationKind, m.Id, ct);
                if (failed.Error is not null) throw new DomainException($"Die Einladung an {member.FullName} konnte nicht verschickt werden.");
            }
            await db.SaveChangesAsync(ct);
            if (x.Row is { } row) row.SentMailId = failed.Id;
            else db.AssemblyInvitations.Add(new AssemblyInvitation { MeetingId = m.Id, MemberId = id, SentMailId = failed.Id });
            if (!m.InvitedMemberIds!.Contains(id)) m.InvitedMemberIds = [.. m.InvitedMemberIds, id];
        }
        m.InvitedCount = m.InvitedMemberIds!.Union(m.InvitedOtherwiseIds ?? []).Count();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return m;
    }

    /// <summary>A person confirms that members were invited in another way, e.g. by phone or letter.</summary>
    public async Task<Meeting> RecordInvitedAsync(Guid meetingId, List<Guid>? memberIds, CancellationToken ct = default)
    {
        var m = await db.Meetings.FindAsync([meetingId], ct) ?? throw new DomainException("Sitzung nicht gefunden.");
        if (m.ClosedAt is not null) throw new DomainException("Die Sitzung ist abgeschlossen.");
        var open = (await NotInvitedAsync(m, ct)).Select(x => x.Member.Id).ToHashSet();
        var ids = (memberIds ?? []).Distinct().ToList();
        if (ids.Count == 0 || ids.Any(id => !open.Contains(id))) throw new DomainException("Für diese Person ist die Einladung schon vermerkt, oder sie gehört am Tag der Sitzung nicht zum Präsidium.");
        m.InvitedOtherwiseIds = [.. m.InvitedOtherwiseIds ?? [], .. ids];
        m.InvitedCount = m.InvitedMemberIds!.Union(m.InvitedOtherwiseIds).Count();
        await db.SaveChangesAsync(ct);
        return m;
    }

    /// <param name="agenda">The agenda with what happened to its claims; null: as entered.</param>
    public string InvitationText(Meeting m, IReadOnlyList<string>? agenda = null)
    {
        var lines = new List<string>
        {
            $"hiermit laden wir zur {(m.Body == ResolutionBody.GeneralAssembly ? "Generalversammlung" : "Präsidiumssitzung")} ein.",
            "",
            $"Termin: {D(m.StartsAt, "dddd, dd.MM.yyyy, HH:mm")} Uhr",
        };
        if (!string.IsNullOrWhiteSpace(m.Location)) lines.Add($"Ort: {m.Location}");
        if (!string.IsNullOrWhiteSpace(m.OnlineLink)) lines.Add($"Online: {m.OnlineLink}");
        lines.Add("");
        lines.Add("Tagesordnung:");
        lines.AddRange((agenda ?? m.Agenda).Select((a, i) => $"{i + 1}. {a}"));
        if (m.Body == ResolutionBody.GeneralAssembly)
        {
            lines.Add("");
            lines.Add($"Anträge an die Generalversammlung bitte bis spätestens {D(MotionDeadline(m), "dd.MM.yyyy")} schriftlich (auch per E-Mail) an das Präsidium.");
        }
        lines.Add("");
        lines.Add($"Mit freundlichen Grüßen\nDas Präsidium von {Club.Name}");
        return string.Join('\n', lines);
    }

    /// <summary>End of the day (club time) that lies the configured number of days before the meeting.</summary>
    public DateTimeOffset MotionDeadline(Meeting m) => ClubTime.StartOfDay(ClubTime.Date(m.StartsAt).AddDays(1 - Club.MotionDeadlineDays)).AddTicks(-1);

    /// <summary>Motions to the GA are accepted until the end of the deadline day.</summary>
    public async Task<Motion> SubmitMotionAsync(Guid meetingId, Guid? memberId, string title, string text, CancellationToken ct = default)
    {
        var m = await db.Meetings.FindAsync([meetingId], ct) ?? throw new DomainException("Sitzung nicht gefunden.");
        if (m.Body != ResolutionBody.GeneralAssembly) throw new DomainException("Anträge gibt es nur zur Generalversammlung.");
        if (string.IsNullOrWhiteSpace(title)) throw new DomainException("Titel ist Pflicht.");
        var now = clock.GetUtcNow();
        if (now > MotionDeadline(m)) throw new DomainException("Die Antragsfrist ist abgelaufen.");
        if (memberId is { } id && !await db.Members.AnyAsync(x => x.Id == id && x.Status == MemberStatus.Active, ct))
            throw new DomainException("Dieses Mitglied gibt es nicht, oder es ist nicht mehr aktiv. Bitte die Seite neu laden.");
        var motion = new Motion { MeetingId = m.Id, MemberId = memberId, Title = title.Trim(), Text = text, SubmittedAt = now };
        db.Motions.Add(motion);
        await db.SaveChangesAsync(ct);
        return motion;
    }

    public async Task<Meeting> SetAttendanceAsync(Guid meetingId, List<Guid> presentMemberIds, CancellationToken ct = default)
    {
        var m = await db.Meetings.FindAsync([meetingId], ct) ?? throw new DomainException("Sitzung nicht gefunden.");
        if (m.ClosedAt is not null) throw new DomainException("Die Sitzung ist abgeschlossen.");
        RequireStarted(m);
        var invitees = (await InviteesAsync(m, ct)).Select(x => x.Id).ToHashSet();
        if (presentMemberIds.Any(id => !invitees.Contains(id))) throw new DomainException("Anwesend können nur eingeladene Mitglieder sein.");
        m.PresentMemberIds = presentMemberIds.Distinct().ToList();
        await db.SaveChangesAsync(ct);
        return m;
    }

    /// <summary>
    /// Records a resolution in a meeting. Präsidium: invitation sent and quorum present; business with Präsidium members
    /// needs all of them in favour. GA: only members present whose type at the start of the meeting has a vote (UC-M-11).
    /// Members with a conflict of interest do not vote; if present, they count for the quorum.
    /// </summary>
    public async Task<Resolution> ResolveAsync(Guid meetingId, MeetingResolutionInput input, ResolutionService resolutions, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Closing the meeting waits here, so the closed minutes know every resolution.
        var m = await LockedAsync(meetingId, ct);
        if (m.ClosedAt is not null) throw new DomainException("Die Sitzung ist abgeschlossen.");
        RequireStarted(m);
        var conflicted = (input.ConflictedMemberIds ?? []).Distinct().ToList();
        if (Majorities.IsEnding(input.Kind) && m.Body == ResolutionBody.Praesidium)
        {
            if ((input.MemberIds ?? []).Distinct().ToList() is not [var concerned] || !await db.Members.AnyAsync(x => x.Id == concerned && x.Status == MemberStatus.Active, ct))
                throw new DomainException("Dieser Beschluss muss genau ein aktives Mitglied nennen.");
            // Nobody votes on the end of the own membership.
            if (!conflicted.Contains(concerned) && (await InviteesAsync(m, ct)).Any(p => p.Id == concerned)) conflicted.Add(concerned);
        }
        var present = await db.Members.Where(x => m.PresentMemberIds.Contains(x.Id)).ToListAsync(ct);
        var presentEligible = present.Where(x => !conflicted.Contains(x.Id)).ToList();
        var votes = input.Yes + input.No + input.Abstain;
        string? quorumNote = null;
        var voters = presentEligible.Select(x => x.Id).ToList();

        if (m.Body == ResolutionBody.Praesidium)
        {
            var praesidium = await InviteesAsync(m, ct);
            if (conflicted.Any(id => praesidium.All(p => p.Id != id))) throw new DomainException("Befangen können nur Präsidiumsmitglieder sein.");
            var eligible = praesidium.Count - conflicted.Count;
            if (eligible == 0) throw new DomainException("Alle Präsidiumsmitglieder sind befangen – das Präsidium kann nicht beschließen.");
            if (await NotInvitedAsync(m, ct) is { Count: > 0 } missing)
                throw new DomainException($"Nicht beschlussfähig: Alle müssen eingeladen sein. Für {string.Join(", ", missing.Select(x => x.Member.FullName))} ist keine Einladung vermerkt. Wer auf anderem Weg eingeladen wurde, kann bei der Sitzung vermerkt werden.");
            (var met, quorumNote) = Voting.MeetingQuorum(Club.Quorum, praesidium.Count, present.Count(x => praesidium.Any(p => p.Id == x.Id)), eligible, presentEligible.Count);
            if (m.InvitationSentAt is null || !met)
                throw new DomainException($"Nicht beschlussfähig: alle müssen eingeladen und mindestens {Voting.Share(Club.Quorum, praesidium.Count)} von {praesidium.Count} anwesend sein."
                    + (conflicted.Count == 0 ? "" : " Anwesende Befangene zählen mit."));
            if (votes > presentEligible.Count) throw new DomainException(conflicted.Count == 0
                ? "Mehr Stimmen als Anwesende."
                : "Mehr Stimmen als nicht befangene Anwesende.");
            if (input.RequiresAllPraesidium && input.Yes != eligible)
                throw new DomainException(conflicted.Count == 0
                    ? "Dieser Beschluss braucht die Zustimmung aller Präsidiumsmitglieder."
                    : "Dieser Beschluss braucht die Zustimmung aller nicht befangenen Präsidiumsmitglieder.");
        }
        else
        {
            var voting = Club.VotingTypes(m);
            var types = await TypesAtAsync(db, m, presentEligible, ct);
            voters = types.Where(t => voting.Contains(t.Value)).Select(t => t.Key).ToList();
            if (votes > voters.Count) throw new DomainException($"Mehr Stimmen als stimmberechtigte Mitglieder anwesend ({voters.Count}; stimmberechtigt: {MemberTypes.PluralLabels(voting)}).");
            m.VotingTypes = voting;
        }

        var r = await resolutions.RecordAsync(new ResolutionInput(m.Body, input.Title, input.Text, input.Yes, input.No, input.Abstain, input.ChairVotedYes,
            input.RequiresAllPraesidium, conflicted, input.MemberIds, input.CashEntryIds, input.Kind), ct,
            new MeetingDecision(m, DayOf(m), present.Select(x => x.Id).ToList(), voters, quorumNote));
        await tx.CommitAsync(ct);
        return r;
    }

    private async Task<Meeting> LockedAsync(Guid meetingId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM meetings WHERE id = {meetingId} FOR UPDATE", ct);
        var m = await db.Meetings.FindAsync([meetingId], ct) ?? throw new DomainException("Sitzung nicht gefunden.");
        await db.Entry(m).ReloadAsync(ct);
        return m;
    }

    /// <summary>Who has the function whose vote decides a tie in this meeting; more than one or nobody: there is no casting vote.</summary>
    public async Task<List<Member>> ChairsAsync(Meeting m, ResolutionService resolutions, CancellationToken ct = default) =>
        resolutions.Chairs(await resolutions.PraesidiumAsync(ct, DayOf(m)));

    /// <summary>Member types at the start of the meeting, so a later change alters neither the votes nor old minutes.</summary>
    public static async Task<Dictionary<Guid, MemberType>> TypesAtAsync(VereinsDb db, Meeting m, IReadOnlyCollection<Member> present, CancellationToken ct)
    {
        var day = ClubTime.Date(m.StartsAt);
        var ids = present.Select(p => p.Id).ToList();
        var changes = await db.MemberTypeChanges.AsNoTracking().Where(c => c.Date >= day && ids.Contains(c.MemberId)).ToListAsync(ct);
        return present.ToDictionary(p => p.Id, p => MemberTypes.At(p, changes, m.StartsAt, day));
    }

    /// <summary>Saves the minutes text as a draft while the meeting is open.</summary>
    public async Task<Meeting> SaveMinutesAsync(Guid meetingId, string minutes, CancellationToken ct = default)
    {
        var m = await db.Meetings.FindAsync([meetingId], ct) ?? throw new DomainException("Sitzung nicht gefunden.");
        if (m.ClosedAt is not null) throw new DomainException("Die Sitzung ist abgeschlossen; das Protokoll kann nicht mehr geändert werden.");
        m.Minutes = minutes;
        await db.SaveChangesAsync(ct);
        return m;
    }

    /// <summary>Attendance, resolutions and closing record what happened, so they need the meeting to have begun.</summary>
    private void RequireStarted(Meeting m)
    {
        if (clock.GetUtcNow() < m.StartsAt)
            throw new DomainException($"Anwesenheit, Beschlüsse und Abschluss sind erst ab dem Beginn der Sitzung möglich ({ClubTime.Text(m.StartsAt)}).");
    }

    /// <summary>Closes the meeting. From now on the minutes keep the names and functions of this moment.</summary>
    public async Task<Meeting> CloseAsync(Guid meetingId, string minutes, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await TakeoverModel.LockAsync(db, ct);
        var m = await LockedAsync(meetingId, ct);
        if (m.ClosedAt is not null) throw new DomainException("Die Sitzung ist bereits abgeschlossen.");
        RequireStarted(m);
        if (string.IsNullOrWhiteSpace(minutes)) throw new DomainException("Das Protokoll fehlt.");
        m.Minutes = minutes;
        await WithInvitedCountAsync(m, ct);
        m.ClosedAt = clock.GetUtcNow();
        if (m.Body == ResolutionBody.GeneralAssembly) m.VotingTypes ??= Club.VotingTypes();
        await MinutesPeople.KeepAsync(db, m, ct, Club.Offices);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return m;
    }

    private async Task<SentMail> SendLoggedAsync(string to, string subject, string body, string kind, Guid related, CancellationToken ct)
    {
        var entry = new SentMail { At = clock.GetUtcNow(), To = to, Subject = subject, Kind = kind, RelatedId = related };
        try { await mail.SendAsync(to, subject, body, ct: ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Mail to a member failed: {Error}", LogText.Describe(ex));
            entry.Error = ex.Message;
        }
        db.SentMails.Add(entry);
        return entry;
    }

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    private static string D(DateTimeOffset t, string format) => ClubTime.Local(t).ToString(format, De);
}
