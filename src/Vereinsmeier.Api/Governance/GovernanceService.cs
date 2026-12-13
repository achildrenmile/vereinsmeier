using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Api.Governance;

public sealed record MeetingInput(ResolutionBody Body, DateTimeOffset StartsAt, string? Location, string? OnlineLink, List<string> Agenda);

public sealed record MeetingResolutionInput(string Title, string Text, int Yes, int No, int Abstain, bool? ChairVotedYes, bool RequiresAllPraesidium,
    List<Guid>? ConflictedMemberIds = null, List<Guid>? MemberIds = null, List<Guid>? CashEntryIds = null, bool ChangesStatutes = false);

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
        await db.SaveChangesAsync(ct);
        return m;
    }

    /// <summary>Who is invited: GA = all active members of every type, also those without a vote; Präsidium = members with a Präsidium function on the day of the meeting.</summary>
    public async Task<List<Member>> InviteesAsync(Meeting m, CancellationToken ct = default)
    {
        var active = db.Members.Where(x => x.Status == MemberStatus.Active);
        return m.Body == ResolutionBody.GeneralAssembly
            ? await active.OrderBy(x => x.Number).ToListAsync(ct)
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
        var body = InvitationText(m);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var sent = new List<(Member Member, SentMail Mail)>();
        foreach (var member in invitees)
            sent.Add((member, await SendLoggedAsync(member.Email, subject, $"Liebe/r {member.FirstName},\n\n{body}", InvitationKind, m.Id, ct)));

        m.InvitationSentAt = now;
        m.InvitedCount = sent.Count(x => x.Mail.Error is null);
        await db.SaveChangesAsync(ct);
        if (m.Body == ResolutionBody.GeneralAssembly)
        {
            db.AssemblyInvitations.AddRange(sent.Select(x => new AssemblyInvitation { MeetingId = m.Id, MemberId = x.Member.Id, SentMailId = x.Mail.Id }));
            await db.SaveChangesAsync(ct);
        }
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

    public string InvitationText(Meeting m)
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
        lines.AddRange(m.Agenda.Select((a, i) => $"{i + 1}. {a}"));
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
    /// Members with a conflict of interest do not vote and do not count for quorum and majority.
    /// </summary>
    public async Task<Resolution> ResolveAsync(Guid meetingId, MeetingResolutionInput input, ResolutionService resolutions, CancellationToken ct = default)
    {
        var m = await db.Meetings.FindAsync([meetingId], ct) ?? throw new DomainException("Sitzung nicht gefunden.");
        if (m.ClosedAt is not null) throw new DomainException("Die Sitzung ist abgeschlossen.");
        RequireStarted(m);
        var conflicted = (input.ConflictedMemberIds ?? []).Distinct().ToList();
        var present = await db.Members.Where(x => m.PresentMemberIds.Contains(x.Id)).ToListAsync(ct);
        var presentEligible = present.Where(x => !conflicted.Contains(x.Id)).ToList();
        var votes = input.Yes + input.No + input.Abstain;

        if (m.Body == ResolutionBody.Praesidium)
        {
            var praesidium = await InviteesAsync(m, ct);
            if (conflicted.Any(id => praesidium.All(p => p.Id != id))) throw new DomainException("Befangen können nur Präsidiumsmitglieder sein.");
            var eligible = praesidium.Count - conflicted.Count;
            if (eligible == 0) throw new DomainException("Alle Präsidiumsmitglieder sind befangen – das Präsidium kann nicht beschließen.");
            var required = Voting.RequiredPresent(Club.PraesidiumQuorum, praesidium.Count, eligible);
            if (!Voting.HasQuorum(m.InvitationSentAt is not null, presentEligible.Count, required))
                throw new DomainException(conflicted.Count == 0
                    ? $"Nicht beschlussfähig: alle müssen eingeladen und mindestens {required} anwesend sein."
                    : $"Nicht beschlussfähig: alle müssen eingeladen und mindestens {required} nicht befangene Mitglieder anwesend sein.");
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
            var eligible = types.Values.Count(voting.Contains);
            if (votes > eligible) throw new DomainException($"Mehr Stimmen als stimmberechtigte Mitglieder anwesend ({eligible}; stimmberechtigt: {MemberTypes.PluralLabels(voting)}).");
            m.VotingTypes = voting;
        }

        var r = await resolutions.RecordAsync(new ResolutionInput(m.Body, input.Title, input.Text, input.Yes, input.No, input.Abstain, input.ChairVotedYes,
            input.RequiresAllPraesidium, conflicted, input.MemberIds, input.CashEntryIds, input.ChangesStatutes), ct, DayOf(m));
        r.MeetingId = m.Id;
        await db.SaveChangesAsync(ct);
        return r;
    }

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
        var m = await db.Meetings.FindAsync([meetingId], ct) ?? throw new DomainException("Sitzung nicht gefunden.");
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
            log.LogWarning(ex, "Mail to a member failed");
            entry.Error = ex.Message;
        }
        db.SentMails.Add(entry);
        return entry;
    }

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    private static string D(DateTimeOffset t, string format) => ClubTime.Local(t).ToString(format, De);
}
