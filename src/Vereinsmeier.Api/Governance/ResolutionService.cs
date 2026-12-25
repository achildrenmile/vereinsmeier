using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

/// <param name="Kind">Statutes and dissolution: general assembly only. Ending a membership: Präsidium meeting only. An adopted change of the statutes opens a report to the authority (UC-G-02).</param>
public sealed record ResolutionInput(ResolutionBody Body, string Title, string Text, int Yes, int No, int Abstain, bool? ChairVotedYes,
    bool RequiresAllPraesidium = false, List<Guid>? ConflictedMemberIds = null, List<Guid>? MemberIds = null, List<Guid>? CashEntryIds = null, ResolutionKind Kind = ResolutionKind.Ordinary);

/// <summary>The meeting in which a resolution was taken.</summary>
/// <param name="PraesidiumOn">Day whose Präsidium counts.</param>
/// <param name="Present">Everybody present.</param>
/// <param name="Voters">Who of them may vote, without conflicts of interest.</param>
public sealed record MeetingDecision(Meeting Meeting, DateOnly PraesidiumOn, IReadOnlyCollection<Guid> Present, IReadOnlyCollection<Guid> Voters, string? QuorumNote);

public sealed class ResolutionService(VereinsDb db, TimeProvider clock, IOptions<ClubOptions>? club = null)
{
    private string ChairFunction => club?.Value.ChairFunction ?? new ClubOptions().ChairFunction;

    /// <summary>Active members with a Präsidium function on the day, default today.</summary>
    public Task<List<Member>> PraesidiumAsync(CancellationToken ct = default, DateOnly? on = null) =>
        OfficeDirectory.PraesidiumAsync(db, club?.Value.Offices ?? new OfficeOptions(), on ?? ClubTime.Today(clock), ct);

    /// <summary>Everyone with the function whose vote decides a tie (configured chair function, default "Präsident").</summary>
    public List<Member> Chairs(IEnumerable<Member> praesidium) => praesidium.Where(m => OfficeFunctions.Has(m.PraesidiumFunction, ChairFunction)).ToList();

    /// <summary>The member whose vote decides a tie; null if nobody or more than one has the function, so it never goes to the wrong person.</summary>
    public Member? Chair(IEnumerable<Member> praesidium) => Chairs(praesidium) is [var only] ? only : null;

    public string ChairConflict => $"Die Funktion „{ChairFunction}“ haben mehrere Personen. Bei Stimmengleichheit ist deshalb nicht klar, wessen Stimme entscheidet. Bitte zuerst unter „Funktionen & Meldungen“ klären.";

    /// <summary>
    /// Records a resolution. In a meeting it gets the day of the meeting (UC-B-02), without one today's date; the time of entry is kept in
    /// <see cref="Resolution.EnteredAt"/>. The number is the next one of that year. A person cannot choose the date.
    /// Members with a conflict of interest are excluded; see <see cref="Voting.DecideWithConflicts"/>.
    /// </summary>
    /// <param name="decision">The meeting; null: without a meeting.</param>
    public async Task<Resolution> RecordAsync(ResolutionInput input, CancellationToken ct = default, MeetingDecision? decision = null)
    {
        if (string.IsNullOrWhiteSpace(input.Title)) throw new DomainException("Titel ist Pflicht.");
        if (input.Yes < 0 || input.No < 0 || input.Abstain < 0) throw new DomainException("Stimmen dürfen nicht negativ sein.");
        var conflicted = (input.ConflictedMemberIds ?? []).Distinct().ToList();
        var praesidiumDecides = input.Body == ResolutionBody.Praesidium;
        var requiresAll = input.RequiresAllPraesidium && praesidiumDecides;
        var praesidium = await PraesidiumAsync(ct, decision?.PraesidiumOn);

        var eligible = 0;
        if (praesidiumDecides)
        {
            if (conflicted.Any(id => praesidium.All(p => p.Id != id)))
                throw new DomainException("Befangen können nur Präsidiumsmitglieder sein.");
            eligible = praesidium.Count(p => !conflicted.Contains(p.Id));
            if (eligible == 0 && (conflicted.Count > 0 || requiresAll)) throw new DomainException("Alle Präsidiumsmitglieder sind befangen – das Präsidium kann nicht beschließen.");
            // While nobody has a function yet, e.g. right after the installation, the app does not know how many may vote.
            if (praesidium.Count > 0 && (long)input.Yes + input.No + input.Abstain > eligible)
                throw new DomainException(conflicted.Count == 0
                    ? $"Mehr Stimmen als Mitglieder des Präsidiums ({eligible})."
                    : $"Mehr Stimmen als nicht befangene Präsidiumsmitglieder ({eligible}).");
        }
        else if (conflicted.Count > 0 && await db.Members.CountAsync(m => conflicted.Contains(m.Id), ct) != conflicted.Count)
            throw new DomainException("Unbekanntes Mitglied bei den Befangenen.");

        // Without a tie the vote of the chair decides nothing, and some kinds of resolution know no casting vote.
        var tie = !requiresAll && input.Kind is (ResolutionKind.Ordinary or ResolutionKind.ArrearsEnding) && input.Yes > 0 && input.Yes == input.No;
        var chairVotedYes = tie ? input.ChairVotedYes : null;
        if (chairVotedYes is not null && CastingVoteProblem(praesidium, conflicted, decision) is { } problem) throw new DomainException(problem);

        var (outcome, casting) = Voting.DecideWithConflicts(input.Yes, input.No, chairVotedYes, false, requiresAll, eligible);
        var r = new Resolution
        {
            Body = input.Body, Title = input.Title.Trim(), Text = input.Text,
            Yes = input.Yes, No = input.No, Abstain = input.Abstain, Outcome = outcome, CastingVoteUsed = casting,
            RequiresAllPraesidium = requiresAll, ConflictedMemberIds = conflicted,
            MeetingId = decision?.Meeting.Id, QuorumNote = decision?.QuorumNote,
            PresentMemberIds = praesidiumDecides ? decision?.Present.ToList() : null,
        };
        Majorities.Apply(r, input.Kind, club?.Value ?? new ClubOptions(), praesidiumDecides ? decision?.Voters.Count : null);
        await SetLinksAsync(r, input.MemberIds, input.CashEntryIds, ct);
        r.Date = decision is null ? ClubTime.Today(clock) : ClubTime.Date(decision.Meeting.StartsAt);
        if (r.Kind == ResolutionKind.StatuteChange && r.Outcome == ResolutionOutcome.Adopted)
            db.AuthorityReports.Add(AuthorityReportService.ForStatutes(r, clock.GetUtcNow(), "system"));
        return await NumberAndSaveAsync(r, ct);
    }

    /// <summary>
    /// Why there is no casting vote on a tie; null: the vote of the chair decides. It needs exactly one chair on that day who voted: without a
    /// conflict of interest and, in a meeting, present and entitled to vote. Nobody steps in for the chair (ADR 0006).
    /// </summary>
    public string? CastingVoteProblem(IReadOnlyCollection<Member> praesidium, IReadOnlyCollection<Guid> conflicted, MeetingDecision? decision)
    {
        const string rejected = "Bei Stimmengleichheit ist der Antrag damit abgelehnt. Bitte ohne die Stimme für die Dirimierung speichern.";
        var chairs = Chairs(praesidium);
        if (chairs.Count > 1) return ChairConflict;
        if (chairs.Count == 0) return $"Keine Dirimierung: An diesem Tag hatte niemand die Funktion „{ChairFunction}“. {rejected}";
        var chair = chairs[0];
        if (conflicted.Contains(chair.Id)) return $"Keine Dirimierung: {chair.FullName} ist befangen. {rejected}";
        if (decision is null) return null;
        if (!decision.Present.Contains(chair.Id)) return $"Keine Dirimierung: {chair.FullName} ist nicht als anwesend vermerkt. {rejected}";
        return decision.Voters.Contains(chair.Id) ? null : $"Keine Dirimierung: {chair.FullName} ist nicht stimmberechtigt. {rejected}";
    }

    /// <summary>Gives a resolution without a meeting today's date and the next number of the year for its body, then saves it.</summary>
    public Task<Resolution> AddAsync(Resolution r, CancellationToken ct = default)
    {
        r.Date = ClubTime.Today(clock);
        return NumberAndSaveAsync(r, ct);
    }

    private const long NumberLock = 0x766D_0010;

    /// <summary>The number belongs to the year of <see cref="Resolution.Date"/>. Numbers are given out one at a time, whatever day the resolutions have.</summary>
    private async Task<Resolution> NumberAndSaveAsync(Resolution r, CancellationToken ct)
    {
        await using var own = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({NumberLock})", ct);
        var (first, last) = (new DateOnly(r.Date.Year, 1, 1), new DateOnly(r.Date.Year, 12, 31));
        r.EnteredAt = clock.GetUtcNow();
        r.Number = (await db.Resolutions
            // Taken-over resolutions have a series of their own and do not count here.
            .Where(x => x.Body == r.Body && x.Date >= first && x.Date <= last && !x.Historic)
            .MaxAsync(x => (int?)x.Number, ct) ?? 0) + 1;
        db.Resolutions.Add(r);
        if (r.Outcome == ResolutionOutcome.Adopted) db.TaskQuestions.Add(new() { ResolutionId = r.Id });
        await db.SaveChangesAsync(ct);
        if (own is not null) await own.CommitAsync(ct);
        return r;
    }

    /// <summary>Sets the links to members and cash entries (register metadata; the decision itself is not changed).</summary>
    public async Task<Resolution> LinkAsync(Guid id, List<Guid>? memberIds, List<Guid>? cashEntryIds, CancellationToken ct = default)
    {
        var r = await db.Resolutions.FindAsync([id], ct) ?? throw new DomainException("Beschluss nicht gefunden.");
        if (Majorities.IsEnding(r.Kind) && !r.MemberIds.ToHashSet().SetEquals(memberIds ?? []))
            throw new DomainException("Wen dieser Beschluss betrifft, steht seit der Sitzung fest und kann nicht geändert werden.");
        // A taken-over resolution cannot be the reason for a booking of today.
        if (r.Historic && cashEntryIds is { Count: > 0 }) ResolutionLookup.Require(r, ResolutionUse.Decision);
        await SetLinksAsync(r, memberIds, cashEntryIds, ct);
        await db.SaveChangesAsync(ct);
        return r;
    }

    private async Task SetLinksAsync(Resolution r, List<Guid>? memberIds, List<Guid>? cashEntryIds, CancellationToken ct) =>
        (r.MemberIds, r.CashEntryIds) = await ValidateLinksAsync(memberIds, cashEntryIds, ct);

    /// <summary>Checks that linked members and cash entries exist; returns the de-duplicated lists.</summary>
    public async Task<(List<Guid> MemberIds, List<Guid> CashEntryIds)> ValidateLinksAsync(List<Guid>? memberIds, List<Guid>? cashEntryIds, CancellationToken ct = default)
    {
        var members = (memberIds ?? []).Distinct().ToList();
        var entries = (cashEntryIds ?? []).Distinct().ToList();
        if (members.Count > 0 && await db.Members.CountAsync(m => members.Contains(m.Id), ct) != members.Count)
            throw new DomainException("Unbekanntes Mitglied verknüpft.");
        if (entries.Count > 0 && await db.CashEntries.CountAsync(e => entries.Contains(e.Id), ct) != entries.Count)
            throw new DomainException("Unbekannte Buchung verknüpft.");
        return (members, entries);
    }
}
