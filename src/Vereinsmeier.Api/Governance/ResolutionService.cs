using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

/// <param name="Voters">Präsidium meeting: how many were present and may vote.</param>
/// <param name="Kind">Statutes and dissolution: general assembly only. Ending a membership: Präsidium meeting only. An adopted change of the statutes opens a report to the authority (UC-G-02).</param>
public sealed record ResolutionInput(ResolutionBody Body, string Title, string Text, int Yes, int No, int Abstain, bool? ChairVotedYes,
    bool RequiresAllPraesidium = false, List<Guid>? ConflictedMemberIds = null, List<Guid>? MemberIds = null, List<Guid>? CashEntryIds = null, ResolutionKind Kind = ResolutionKind.Ordinary, int? Voters = null);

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
    /// Records a resolution with today's date and the next number of the year. No backdating.
    /// Members with a conflict of interest are excluded; see <see cref="Voting.DecideWithConflicts"/>.
    /// </summary>
    /// <param name="on">Day whose Präsidium counts; null: today.</param>
    public async Task<Resolution> RecordAsync(ResolutionInput input, CancellationToken ct = default, DateOnly? on = null)
    {
        if (string.IsNullOrWhiteSpace(input.Title)) throw new DomainException("Titel ist Pflicht.");
        if (input.Yes < 0 || input.No < 0 || input.Abstain < 0) throw new DomainException("Stimmen dürfen nicht negativ sein.");
        var conflicted = (input.ConflictedMemberIds ?? []).Distinct().ToList();
        var requiresAll = input.RequiresAllPraesidium && input.Body == ResolutionBody.Praesidium;

        var chairConflicted = false;
        var eligible = 0;
        var tie = !requiresAll && input.ChairVotedYes is not null && input.Yes > 0 && input.Yes == input.No;
        if (conflicted.Count > 0 || requiresAll || tie)
        {
            var praesidium = await PraesidiumAsync(ct, on);
            if (tie && Chairs(praesidium).Count > 1) throw new DomainException(ChairConflict);
            if (input.Body == ResolutionBody.Praesidium && (conflicted.Count > 0 || requiresAll))
            {
                if (conflicted.Any(id => praesidium.All(p => p.Id != id)))
                    throw new DomainException("Befangen können nur Präsidiumsmitglieder sein.");
                eligible = praesidium.Count(p => !conflicted.Contains(p.Id));
                if (eligible == 0) throw new DomainException("Alle Präsidiumsmitglieder sind befangen – das Präsidium kann nicht beschließen.");
                if (input.Yes + input.No + input.Abstain > eligible)
                    throw new DomainException($"Mehr Stimmen als nicht befangene Präsidiumsmitglieder ({eligible}).");
            }
            else if (await db.Members.CountAsync(m => conflicted.Contains(m.Id), ct) != conflicted.Count)
                throw new DomainException("Unbekanntes Mitglied bei den Befangenen.");
            chairConflicted = Chair(praesidium) is { } chair && conflicted.Contains(chair.Id);
        }

        var (outcome, casting) = Voting.DecideWithConflicts(input.Yes, input.No, input.ChairVotedYes, chairConflicted, requiresAll, eligible);
        var r = new Resolution
        {
            Body = input.Body, Title = input.Title.Trim(), Text = input.Text,
            Yes = input.Yes, No = input.No, Abstain = input.Abstain, Outcome = outcome, CastingVoteUsed = casting,
            RequiresAllPraesidium = requiresAll, ConflictedMemberIds = conflicted,
        };
        Majorities.Apply(r, input.Kind, club?.Value ?? new ClubOptions(), input.Voters);
        await SetLinksAsync(r, input.MemberIds, input.CashEntryIds, ct);
        if (r.Kind == ResolutionKind.StatuteChange && r.Outcome == ResolutionOutcome.Adopted)
        {
            r.Date = ClubTime.Today(clock);
            db.AuthorityReports.Add(AuthorityReportService.ForStatutes(r, clock.GetUtcNow(), "system"));
        }
        return await AddAsync(r, ct);
    }

    /// <summary>Gives the resolution today's date and the next number of the year for its body, then saves it.</summary>
    public async Task<Resolution> AddAsync(Resolution r, CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        var yearStart = new DateOnly(today.Year, 1, 1);
        r.Date = today;
        r.Number = (await db.Resolutions
            // Taken-over resolutions have a series of their own and do not count here.
            .Where(x => x.Body == r.Body && x.Date >= yearStart && !x.Historic)
            .MaxAsync(x => (int?)x.Number, ct) ?? 0) + 1;
        db.Resolutions.Add(r);
        if (r.Outcome == ResolutionOutcome.Adopted) db.TaskQuestions.Add(new() { ResolutionId = r.Id });
        await db.SaveChangesAsync(ct);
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
