using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

public sealed record NamedRef(Guid Id, string Label);

public sealed record ResolutionDetailDto(Guid Id, string Label, string Body, DateOnly Date, string Title, string Text, int Yes, int No, int Abstain,
    string Outcome, bool CastingVoteUsed, bool RequiresAllPraesidium, Guid? MeetingId, Guid? CircularId,
    List<NamedRef> Conflicted, List<NamedRef> Members, List<NamedRef> CashEntries, string? WithoutMeetingReason, string? Requirement, string Kind, List<EndingReasonRef> EndingReasons,
    string? QuorumNote, bool Historic = false, string? OriginalNumber = null, DateTimeOffset? EnteredAt = null, string? EnteredBy = null, Guid? ScanId = null, DateOnly? EnteredLaterOn = null);

/// <summary>Why the membership of the member ended by this resolution. Only for the Präsidium.</summary>
public sealed record EndingReasonRef(Guid MemberId, string Member, string Text);

public sealed record LinksInput(List<Guid>? MemberIds, List<Guid>? CashEntryIds);

public sealed record VoteInput(VoteChoice Choice);

public sealed record MinutesInput(string Minutes);

public sealed record CircularVoteDto(Guid MemberId, string Member, string Choice, DateTimeOffset At, string Actor);

public sealed record CircularDto(Guid Id, string Title, string Text, DateTimeOffset StartedAt, string StartedBy, DateTimeOffset Deadline,
    bool RequiresAllPraesidium, string Status, DateTimeOffset? ClosedAt, string? FailureReason, Guid? ResolutionId, string? ResolutionLabel,
    List<NamedRef> Eligible, List<NamedRef> Conflicted, List<NamedRef> Members, List<NamedRef> CashEntries, List<CircularVoteDto> Votes);

/// <summary>Endpoints for UC-B-01..04 beyond the basic ones in Program.cs: register search and PDFs, circular resolutions, minutes.</summary>
public static class GovernanceEndpoints
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    public static RouteGroupBuilder MapGovernance(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("").RequireAuthorization(Policies.Praesidium);

        g.MapGet("/praesidium", async (ResolutionService s, CancellationToken ct) =>
            (await s.PraesidiumAsync(ct)).Select(m => new { m.Id, name = m.FullName, function = m.PraesidiumFunction, chair = s.Chairs([m]).Count > 0 }));

        g.MapGet("/majorities", (IOptions<ClubOptions> club) => new MajoritiesDto(club.Value.Majorities.UnanimousExpulsion, club.Value.Majorities.Qualified,
            club.Value.ExpulsionGround, club.Value.TerminationSuggestionMonths));

        // Register (UC-B-03)
        g.MapGet("/resolutions/search", async ([AsParameters] ResolutionQuery q, VereinsDb db, CancellationToken ct) =>
            await DetailsAsync(db, await ResolutionRegister.SearchAsync(db, q, ct), ct));
        g.MapGet("/resolutions/export.pdf", async ([AsParameters] ResolutionQuery q, VereinsDb db, IOptions<ClubOptions> club, TimeProvider clock,
            CancellationToken ct) =>
        {
            var list = (await ResolutionRegister.SearchAsync(db, q, ct)).OrderBy(r => r.Date).ThenBy(r => r.Body).ThenBy(r => r.Number).ToList();
            var pdf = ResolutionPdf.RenderRegister(club.Value, list, await ResolutionRegister.DescribeAsync(db, q, ct), Today(clock));
            return Results.File(pdf, "application/pdf", "Beschlussregister.pdf");
        });
        g.MapGet("/resolutions/{id:guid}/detail", async (Guid id, VereinsDb db, CancellationToken ct) =>
            await db.Resolutions.FindAsync([id], ct) is { } r ? Results.Ok((await DetailsAsync(db, [r], ct))[0]) : Results.NotFound());
        g.MapGet("/resolutions/{id:guid}/pdf", async (Guid id, VereinsDb db, IOptions<ClubOptions> club, TimeProvider clock, CancellationToken ct) =>
        {
            if (await db.Resolutions.FindAsync([id], ct) is not { } r) return Results.NotFound();
            var (names, entries) = await NamesAsync(db, [r], ct);
            List<(string, VoteChoice, DateTimeOffset)>? votes = null;
            string? origin = null;
            if (r.CircularId is { } cid)
            {
                origin = "Umlaufbeschluss (schriftlich)";
                var vs = await db.CircularVotes.Where(v => v.CircularId == cid).OrderBy(v => v.At).ToListAsync(ct);
                var voterNames = await MemberNamesAsync(db, vs.Select(v => v.MemberId), ct);
                votes = vs.Select(v => (voterNames.GetValueOrDefault(v.MemberId, "?"), v.Choice, v.At)).ToList();
            }
            else if (r.MeetingId is { } mid && await db.Meetings.FindAsync([mid], ct) is { } m)
                origin = $"{(m.Body == ResolutionBody.Praesidium ? "Präsidiumssitzung" : "Generalversammlung")} am {Local(m.StartsAt):dd.MM.yyyy}";
            else if (r.WithoutMeetingReason is { } reason) origin = $"{DirectResolutionService.Mark}: {reason}";
            var pdf = ResolutionPdf.RenderSingle(club.Value, r, new ResolutionContext(names, entries, votes, origin), Today(clock));
            return Results.File(pdf, "application/pdf", $"Beschluss-{r.Label}.pdf");
        });
        g.MapPut("/resolutions/{id:guid}/links", async (Guid id, LinksInput input, ResolutionService s, VereinsDb db, CancellationToken ct) =>
            (await DetailsAsync(db, [await s.LinkAsync(id, input.MemberIds, input.CashEntryIds, ct)], ct))[0]);

        // Circular resolutions in writing (UC-B-02)
        g.MapGet("/circulars", async (GovernanceService gov, VereinsDb db, IOptions<ClubOptions> club, ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var me = await gov.VoterAsync(user.FindFirst("sub")?.Value, ct);
            var list = await db.CircularResolutions.OrderByDescending(c => c.StartedAt).Take(200).ToListAsync(ct);
            return new { me = me.Member?.Id, notice = me.Notice, rule = club.Value.CircularResolution, items = await CircularsAsync(db, list, ct) };
        });
        g.MapPost("/circulars", async (CircularInput input, GovernanceService gov, ResolutionService s, VereinsDb db, ICurrentActor actor,
            ClaimsPrincipal user, CancellationToken ct) =>
        {
            var me = (await gov.VoterAsync(user.FindFirst("sub")?.Value, ct)).Required;
            return (await CircularsAsync(db, [await gov.StartCircularAsync(input, me.Id, actor.Name, s, ct)], ct))[0];
        });
        g.MapPost("/circulars/{id:guid}/votes", async (Guid id, VoteInput input, GovernanceService gov, ResolutionService s, VereinsDb db,
            ICurrentActor actor, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var me = (await gov.VoterAsync(user.FindFirst("sub")?.Value, ct)).Required;
            return (await CircularsAsync(db, [await gov.VoteCircularAsync(id, me.Id, input.Choice, actor.Name, s, ct)], ct))[0];
        });

        // Meetings: details, minutes (UC-B-01, UC-B-04)
        g.MapGet("/meetings/rules", (IOptions<ClubOptions> club) => new { generalAssemblyNoticeDays = club.Value.GeneralAssemblyNoticeDays });
        g.MapGet("/meetings/{id:guid}/detail", async (Guid id, VereinsDb db, GovernanceService gov, ResolutionService s, IOptions<ClubOptions> club, CancellationToken ct) =>
        {
            if (await db.Meetings.FindAsync([id], ct) is not { } m) return Results.NotFound();
            await gov.WithInvitedCountAsync(m, ct);
            var kept = await MinutesPeople.KeptAsync(db, id, ct);
            var present = await MinutesPeople.PresentAsync(db, m, kept, ct, club.Value.Offices);
            var resolutions = await db.Resolutions.Where(r => r.MeetingId == id).OrderBy(r => r.Number).ToListAsync(ct);
            var motions = await db.Motions.Where(x => x.MeetingId == id).OrderBy(x => x.SubmittedAt).ToListAsync(ct);
            var voting = club.Value.VotingTypes(m);
            return Results.Ok(new
            {
                meeting = m,
                agenda = await MeetingAgenda.LinesAsync(db, m, ct),
                notInvited = (await gov.NotInvitedAsync(m, ct)).Select(p => new { p.Member.Id, label = p.Member.FullName, mailFailed = p.Failed is not null }),
                // Who can be marked as present, and whose vote decides a tie. Closed minutes need neither.
                invitees = m.ClosedAt is null ? (await gov.InviteesAsync(m, ct)).Select(p => new { p.Id, name = p.FullName, type = p.Type.ToString(), function = p.PraesidiumFunction }).ToList() : [],
                chairFunction = club.Value.ChairFunction,
                chairs = m.ClosedAt is null ? (await gov.ChairsAsync(m, s, ct)).Select(p => new NamedRef(p.Id, p.FullName)).ToList() : [],
                motionDeadline = m.Body == ResolutionBody.GeneralAssembly ? gov.MotionDeadline(m) : (DateTimeOffset?)null,
                present = present.Select(p => new { p.Id, name = p.Name, type = p.Type.ToString(), canVote = voting.Contains(p.Type), function = p.Function }),
                resolutions = await DetailsAsync(db, resolutions, ct, kept),
                motions,
            });
        });
        g.MapGet("/meetings/arrears-suggestions", (Fees.ArrearsService s, CancellationToken ct) => s.AgendaAsync(ct));
        g.MapPost("/meetings/{id:guid}/invited", async (Guid id, InvitedInput input, GovernanceService gov, CancellationToken ct) => await gov.RecordInvitedAsync(id, input.MemberIds, ct));
        g.MapPost("/meetings/{id:guid}/invite-again", async (Guid id, InvitedInput input, GovernanceService gov, CancellationToken ct) => await gov.ResendInvitationAsync(id, input.MemberIds, ct));
        g.MapPut("/meetings/{id:guid}/minutes", async (Guid id, MinutesInput input, GovernanceService gov, CancellationToken ct) =>
            await gov.SaveMinutesAsync(id, input.Minutes, ct));
        g.MapGet("/meetings/{id:guid}/minutes.pdf", async (Guid id, VereinsDb db, GovernanceService gov, IOptions<ClubOptions> club, TimeProvider clock, CancellationToken ct) =>
        {
            if (await db.Meetings.FindAsync([id], ct) is not { } m) return Results.NotFound();
            await gov.WithInvitedCountAsync(m, ct);
            var present = await MinutesPeople.PresentAsync(db, m, await MinutesPeople.KeptAsync(db, id, ct), ct, club.Value.Offices);
            var motions = await db.Motions.Where(x => x.MeetingId == id).OrderBy(x => x.SubmittedAt).ToListAsync(ct);
            var resolutions = await db.Resolutions.Where(r => r.MeetingId == id).OrderBy(r => r.Number).ToListAsync(ct);
            var pdf = MinutesPdf.Render(club.Value, m, present, motions, resolutions, Today(clock), await MeetingAgenda.LinesAsync(db, m, ct));
            return Results.File(pdf, "application/pdf", $"Protokoll-{Local(m.StartsAt):yyyy-MM-dd}.pdf");
        });
        return api;
    }

    private static DateTime Local(DateTimeOffset t) => ClubTime.Local(t).DateTime;
    private static DateOnly Today(TimeProvider clock) => ClubTime.Today(clock);

    private static async Task<Dictionary<Guid, string>> MemberNamesAsync(VereinsDb db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var set = ids.Distinct().ToList();
        return set.Count == 0 ? [] : await db.Members.Where(m => set.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.FirstName + " " + m.LastName, ct);
    }

    private static async Task<(Dictionary<Guid, string> Members, Dictionary<Guid, string> CashEntries)> NamesAsync(VereinsDb db,
        IReadOnlyCollection<Resolution> rs, CancellationToken ct)
    {
        var members = await MemberNamesAsync(db, rs.SelectMany(r => r.MemberIds.Concat(r.ConflictedMemberIds)), ct);
        return (members, await CashLabelsAsync(db, rs.SelectMany(r => r.CashEntryIds), ct));
    }

    private static async Task<Dictionary<Guid, string>> CashLabelsAsync(VereinsDb db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var set = ids.Distinct().ToList();
        if (set.Count == 0) return [];
        var entries = await db.CashEntries.Where(e => set.Contains(e.Id)).ToListAsync(ct);
        return entries.ToDictionary(e => e.Id, e => $"{e.Date.ToString("dd.MM.yyyy", De)} {e.Amount.ToString("0.00", De)} € {e.Text}".Trim());
    }

    private static List<NamedRef> Refs(IEnumerable<Guid> ids, IReadOnlyDictionary<Guid, string> names) =>
        ids.Select(id => new NamedRef(id, names.GetValueOrDefault(id, "(unbekannt)"))).ToList();

    /// <param name="kept">Names from closed minutes; they take precedence over the member record.</param>
    public static async Task<List<ResolutionDetailDto>> DetailsAsync(VereinsDb db, IReadOnlyCollection<Resolution> rs, CancellationToken ct,
        IReadOnlyDictionary<Guid, MeetingPerson>? kept = null)
    {
        var (members, entries) = await NamesAsync(db, rs, ct);
        foreach (var p in kept?.Values ?? []) members[p.MemberId] = p.Name;
        // The scan of a taken-over resolution, for the link in the register.
        var documentIds = rs.Where(r => r.ArchiveDocumentId != null).Select(r => r.ArchiveDocumentId!.Value).ToList();
        var scans = documentIds.Count == 0 ? [] : await db.ArchiveDocuments.AsNoTracking().Where(d => documentIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.ScanId, ct);
        var reasons = await MembershipEndings.CurrentReasonsAsync(db, rs.Select(r => r.Id).ToList(), ct);
        return rs.Select(r => new ResolutionDetailDto(r.Id, r.Label, r.Body.ToString(), r.Date, r.Title, r.Text, r.Yes, r.No, r.Abstain,
            r.Outcome.ToString(), r.CastingVoteUsed, r.RequiresAllPraesidium, r.MeetingId, r.CircularId,
            Refs(r.ConflictedMemberIds, members), Refs(r.MemberIds, members), Refs(r.CashEntryIds, entries), r.WithoutMeetingReason, Majorities.Text(r), r.Kind.ToString(),
            reasons[r.Id].Select(x => new EndingReasonRef(x.MemberId, members.GetValueOrDefault(x.MemberId, "(unbekannt)"), x.Text)).ToList(), r.QuorumNote,
            r.Historic, r.OriginalNumber, r.EnteredAt, r.EnteredBy, r.ArchiveDocumentId is { } d ? scans.GetValueOrDefault(d) : null, r.EnteredLaterOn)).ToList();
    }

    private static async Task<List<CircularDto>> CircularsAsync(VereinsDb db, IReadOnlyCollection<CircularResolution> cs, CancellationToken ct)
    {
        var ids = cs.Select(c => c.Id).ToList();
        var votes = await db.CircularVotes.Where(v => ids.Contains(v.CircularId)).OrderBy(v => v.At).ToListAsync(ct);
        var members = await MemberNamesAsync(db, cs.SelectMany(c => c.PraesidiumMemberIds.Concat(c.MemberIds)), ct);
        var entries = await CashLabelsAsync(db, cs.SelectMany(c => c.CashEntryIds), ct);
        var resolutionIds = cs.Where(c => c.ResolutionId != null).Select(c => c.ResolutionId!.Value).ToList();
        var labels = (await db.Resolutions.Where(r => resolutionIds.Contains(r.Id)).ToListAsync(ct)).ToDictionary(r => r.Id, r => r.Label);
        return cs.Select(c => new CircularDto(c.Id, c.Title, c.Text, c.StartedAt, c.StartedBy, c.Deadline, c.RequiresAllPraesidium,
            c.Status.ToString(), c.ClosedAt, c.FailureReason, c.ResolutionId, c.ResolutionId is { } rid ? labels.GetValueOrDefault(rid) : null,
            Refs(c.EligibleMemberIds, members), Refs(c.ConflictedMemberIds, members), Refs(c.MemberIds, members), Refs(c.CashEntryIds, entries),
            votes.Where(v => v.CircularId == c.Id)
                .Select(v => new CircularVoteDto(v.MemberId, members.GetValueOrDefault(v.MemberId, "?"), v.Choice.ToString(), v.At, v.Actor)).ToList()))
            .ToList();
    }
}
