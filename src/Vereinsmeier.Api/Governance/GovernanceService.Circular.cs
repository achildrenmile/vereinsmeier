using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

public sealed record CircularInput(string Title, string Text, DateTimeOffset Deadline, bool RequiresAllPraesidium = false,
    List<Guid>? ConflictedMemberIds = null, List<Guid>? MemberIds = null, List<Guid>? CashEntryIds = null);

/// <param name="Notice">Why the account cannot vote and what to do about it; null if it can.</param>
public sealed record CircularVoter(Member? Member, string? Notice)
{
    public Member Required => Member ?? throw new DomainException(Notice!);
}

/// <summary>Circular resolutions in writing (Umlaufbeschluss, UC-B-02).</summary>
public sealed partial class GovernanceService
{
    private const int MaxCircularDays = 90;

    /// <summary>
    /// The active Präsidium member this account acts for. Only the link confirmed by the Präsidium counts (ADR 0002),
    /// never the address of the account.
    /// </summary>
    public async Task<CircularVoter> VoterAsync(string? subject, CancellationToken ct = default)
    {
        var link = string.IsNullOrEmpty(subject) ? null : await db.AccountLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Subject == subject, ct);
        if (link is { Status: LinkStatus.Pending })
            return new(null, "Die Verknüpfung deines Zugangs ist angefragt, aber noch nicht bestätigt. Das geht unter „Zugänge & DSGVO“. Danach kannst du Umlaufbeschlüsse starten und abstimmen.");
        if (link is not { Status: LinkStatus.Confirmed, MemberId: { } id })
            return new(null, "Dein Zugang ist noch nicht mit deinem Mitgliedseintrag verknüpft. Öffne „Mein Bereich“ und klick auf „Verknüpfung anfragen“. "
                + "Bestätigt wird die Anfrage unter „Zugänge & DSGVO“. Danach kannst du Umlaufbeschlüsse starten und abstimmen.");
        var member = (await Offices.OfficeDirectory.PraesidiumAsync(db, Club.Offices, ClubTime.Today(clock), ct)).FirstOrDefault(m => m.Id == id)
            // The group is fixed at the start: whoever was in it may still vote after the own term ended.
            ?? await db.Members.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id && m.Status == MemberStatus.Active
                && db.CircularResolutions.Any(c => c.Status == CircularStatus.Open && c.PraesidiumMemberIds.Contains(m.Id)), ct);
        return member is not null ? new(member, null)
            : new(null, "Dein Mitgliedseintrag hat keine aktive Funktion im Präsidium. Umlaufbeschlüsse starten und abstimmen können nur Präsidiumsmitglieder.");
    }

    public async Task<CircularResolution> StartCircularAsync(CircularInput input, Guid starterMemberId, string actor, ResolutionService resolutions,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.Title)) throw new DomainException("Titel ist Pflicht.");
        if (string.IsNullOrWhiteSpace(input.Text)) throw new DomainException("Der Antragstext ist Pflicht.");
        var now = clock.GetUtcNow();
        if (input.Deadline <= now) throw new DomainException("Die Frist muss in der Zukunft liegen.");
        if (input.Deadline > now.AddDays(MaxCircularDays)) throw new DomainException($"Die Frist darf höchstens {MaxCircularDays} Tage betragen.");

        var praesidium = await resolutions.PraesidiumAsync(ct);
        if (praesidium.All(p => p.Id != starterMemberId)) throw new DomainException("Nur Präsidiumsmitglieder können einen Umlaufbeschluss starten.");
        var conflicted = (input.ConflictedMemberIds ?? []).Distinct().ToList();
        if (conflicted.Any(id => praesidium.All(p => p.Id != id))) throw new DomainException("Befangen können nur Präsidiumsmitglieder sein.");
        if (praesidium.Count == conflicted.Count) throw new DomainException("Alle Präsidiumsmitglieder sind befangen – das Präsidium kann nicht beschließen.");
        var (memberIds, cashEntryIds) = await resolutions.ValidateLinksAsync(input.MemberIds, input.CashEntryIds, ct);

        var c = new CircularResolution
        {
            Title = input.Title.Trim(), Text = input.Text, StartedAt = now, StartedBy = actor, StartedByMemberId = starterMemberId,
            Deadline = input.Deadline, RequiresAllPraesidium = input.RequiresAllPraesidium,
            PraesidiumMemberIds = praesidium.Select(p => p.Id).ToList(), ChairMemberIds = resolutions.Chairs(praesidium).Select(p => p.Id).ToList(), ConflictedMemberIds = conflicted,
            MemberIds = memberIds, CashEntryIds = cashEntryIds, Status = CircularStatus.Open,
        };
        db.CircularResolutions.Add(c);
        await db.SaveChangesAsync(ct);

        var starter = praesidium.First(p => p.Id == starterMemberId);
        var subject = $"Umlaufbeschluss: {c.Title}";
        foreach (var p in praesidium)
        {
            var body = string.Join('\n',
                $"Liebe/r {p.FirstName},",
                "",
                $"{starter.FullName} hat einen Umlaufbeschluss des Präsidiums gestartet.",
                "",
                $"Antrag: {c.Title}",
                c.Text,
                "",
                $"Frist: {D(c.Deadline, "dddd, dd.MM.yyyy, HH:mm")} Uhr",
                c.RequiresAllPraesidium ? "Dieses Geschäft braucht die Zustimmung aller Präsidiumsmitglieder ohne Befangenheit (§ 15.3 Statuten)." : "",
                conflicted.Contains(p.Id)
                    ? "Du bist bei diesem Beschluss befangen und stimmst nicht mit."
                    : "Bitte stimme in Vereinsmeier unter „Beschlüsse“ ab (Ja, Nein oder Enthaltung).",
                "",
                $"Das Präsidium von {Club.Name}");
            await SendLoggedAsync(p.Email, subject, body, "circular", c.Id, ct);
        }
        await db.SaveChangesAsync(ct);
        return c;
    }

    /// <summary>Records one member's vote. Each member votes once; when everybody eligible has voted, the result is evaluated.</summary>
    public async Task<CircularResolution> VoteCircularAsync(Guid circularId, Guid memberId, VoteChoice choice, string actor, ResolutionService resolutions,
        CancellationToken ct = default)
    {
        var c = await db.CircularResolutions.FindAsync([circularId], ct) ?? throw new DomainException("Umlaufbeschluss nicht gefunden.");
        var now = clock.GetUtcNow();
        if (c.Status == CircularStatus.Open && now > c.Deadline)
        {
            await EvaluateCircularAsync(c, resolutions, ct);
            throw new DomainException("Die Frist ist abgelaufen.");
        }
        if (c.Status != CircularStatus.Open) throw new DomainException("Der Umlaufbeschluss ist bereits abgeschlossen.");
        if (!c.PraesidiumMemberIds.Contains(memberId)) throw new DomainException("Nur Präsidiumsmitglieder stimmen ab.");
        if (c.ConflictedMemberIds.Contains(memberId)) throw new DomainException("Du bist bei diesem Beschluss befangen und stimmst nicht mit.");
        if (await db.CircularVotes.AnyAsync(v => v.CircularId == c.Id && v.MemberId == memberId, ct)) throw new DomainException("Du hast bereits abgestimmt.");

        db.CircularVotes.Add(new CircularVote { CircularId = c.Id, MemberId = memberId, Choice = choice, At = now, Actor = actor });
        await db.SaveChangesAsync(ct);

        var eligible = c.EligibleMemberIds.ToList();
        var voted = await db.CircularVotes.CountAsync(v => v.CircularId == c.Id && eligible.Contains(v.MemberId), ct);
        if (voted >= eligible.Count) await EvaluateCircularAsync(c, resolutions, ct);
        return c;
    }

    /// <summary>Evaluates every open circular resolution whose deadline has passed. Returns how many were closed.</summary>
    public async Task<int> CloseExpiredCircularsAsync(ResolutionService resolutions, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var expired = await db.CircularResolutions.Where(c => c.Status == CircularStatus.Open && c.Deadline < now).ToListAsync(ct);
        foreach (var c in expired) await EvaluateCircularAsync(c, resolutions, ct);
        return expired.Count;
    }

    /// <summary>
    /// Applies the configured rule (<see cref="Voting.DecideCircular"/>). A valid result becomes a numbered resolution
    /// dated today (the real day of the decision); otherwise the circular fails without a register entry.
    /// </summary>
    private async Task EvaluateCircularAsync(CircularResolution c, ResolutionService resolutions, CancellationToken ct)
    {
        var votes = await db.CircularVotes.Where(v => v.CircularId == c.Id).ToListAsync(ct);
        var eligible = c.EligibleMemberIds.ToList();
        var counted = votes.Where(v => eligible.Contains(v.MemberId)).ToList();
        int Count(VoteChoice x) => counted.Count(v => v.Choice == x);

        var praesidium = await db.Members.Where(m => c.PraesidiumMemberIds.Contains(m.Id)).ToListAsync(ct);
        // The casting vote belongs to whoever had the function at the start, also if the term ended since.
        var chairs = c.ChairMemberIds ?? resolutions.Chairs(await resolutions.PraesidiumAsync(ct, ClubTime.Date(c.StartedAt))).Select(m => m.Id).Where(c.PraesidiumMemberIds.Contains).ToList();
        Guid? chair = chairs is [var only] ? only : null;
        var chairConflicted = chair is { } id && c.ConflictedMemberIds.Contains(id);
        bool? chairVotedYes = counted.FirstOrDefault(v => v.MemberId == chair)?.Choice switch
        {
            VoteChoice.Yes => true,
            VoteChoice.No => false,
            _ => null,
        };

        var result = Voting.DecideCircular(Club.CircularResolution, Club.PraesidiumQuorum, c.PraesidiumMemberIds.Count, eligible.Count,
            Count(VoteChoice.Yes), Count(VoteChoice.No), Count(VoteChoice.Abstain), chairVotedYes, chairConflicted, c.RequiresAllPraesidium);
        if (result.IsValid && chairs.Count > 1 && !c.RequiresAllPraesidium && !Club.CircularResolution.RequireUnanimity && Count(VoteChoice.Yes) > 0 && Count(VoteChoice.Yes) == Count(VoteChoice.No))
            result = CircularOutcome.Invalid(resolutions.ChairConflict);

        c.ClosedAt = clock.GetUtcNow();
        Resolution? r = null;
        if (result.IsValid)
        {
            r = new Resolution
            {
                Body = ResolutionBody.Praesidium, Title = c.Title, Text = c.Text,
                Yes = Count(VoteChoice.Yes), No = Count(VoteChoice.No), Abstain = Count(VoteChoice.Abstain),
                Outcome = result.Outcome, CastingVoteUsed = result.CastingVoteUsed, RequiresAllPraesidium = c.RequiresAllPraesidium,
                ConflictedMemberIds = [.. c.ConflictedMemberIds], MemberIds = [.. c.MemberIds], CashEntryIds = [.. c.CashEntryIds],
                CircularId = c.Id,
            };
            c.Status = CircularStatus.Decided;
            c.ResolutionId = r.Id;
            // Resolution and circular status are saved together; a concurrent evaluation fails on the row version.
            await resolutions.AddAsync(r, ct);
        }
        else
        {
            c.Status = CircularStatus.Failed;
            c.FailureReason = result.FailureReason;
            await db.SaveChangesAsync(ct);
        }

        var outcome = r is null
            ? $"ist nicht zustande gekommen: {c.FailureReason}"
            : $"wurde {(r.Outcome == ResolutionOutcome.Adopted ? "angenommen" : "abgelehnt")} ({r.Label}, Ja {r.Yes}, Nein {r.No}, Enthaltung {r.Abstain}"
              + (r.CastingVoteUsed ? ", Dirimierung" : "") + ").";
        foreach (var p in praesidium)
            await SendLoggedAsync(p.Email, $"Ergebnis Umlaufbeschluss: {c.Title}",
                $"Liebe/r {p.FirstName},\n\nder Umlaufbeschluss „{c.Title}“ {outcome}\n\nDas Präsidium von {Club.Name}", "circular-result", c.Id, ct);
        await db.SaveChangesAsync(ct);
    }
}
