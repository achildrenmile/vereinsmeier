using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

public sealed record TypeChangeDto(Guid Id, string From, string To, DateOnly Date, Guid ResolutionId, string? ResolutionLabel, string? ResolutionTitle);

/// <summary>A type the member can change to, with the body that decides and what a person has to consider first.</summary>
public sealed record TypeTargetDto(string Type, string Label, string DecidedBy, List<string> Warnings);

public sealed record OpenClaimDto(Guid Id, int Year, string Reference, decimal Outstanding, DateOnly DueDate);

public sealed record HouseholdPersonDto(Guid Id, string Name, string Type, bool Payer, bool CanPay);

public sealed record MemberLifecycleDto(
    Guid MemberId, string Type, string Status, string? ExitReason, DateOnly? ExemptionProofUntil,
    bool TerminationLetterAvailable, List<TypeChangeDto> TypeChanges, List<TypeTargetDto> Targets, List<OpenClaimDto> OpenClaims,
    List<HouseholdPersonDto> Household, string? HouseholdWarning, List<string> AfterExit, DateOnly? PlannedExit, bool CanWithdrawExit);

public sealed class MemberLifecycleService(VereinsDb db, TimeProvider clock, IOptions<ClubOptions> club)
{
    private ClubOptions Club => club.Value;
    private DateOnly Today => ClubTime.Today(clock);

    /// <summary>
    /// The type changes only by an adopted resolution of the body the settings name (UC-M-04, UC-M-11). The history
    /// entry carries today's date. Warnings do not block, but a person has to confirm them.
    /// </summary>
    public async Task<MemberTypeChange> ChangeTypeAsync(Guid memberId, MemberType to, Guid resolutionId, bool confirmWarnings = false, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(to)) throw new DomainException("Unbekannte Mitgliedsart.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Two people may change the same member at once: the second one waits here and sees the new type.
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM members WHERE id = {memberId} FOR UPDATE", ct);
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        await db.Entry(member).ReloadAsync(ct);
        if (member.Status != MemberStatus.Active) throw new DomainException("Nur bei aktiven Mitgliedern kann die Art geändert werden.");
        if (member.Type == to) throw new DomainException("Das Mitglied hat diese Art bereits.");
        var resolution = await ResolutionLookup.FindAsync(db, resolutionId, ResolutionUse.Decision, ct);
        MemberLifecycleRules.RequireAdoptedResolution(resolution, MemberTypes.DecidedBy(Club, member.Type, to), "Die Änderung der Mitgliedsart");
        if (resolutionId == member.AdmissionResolutionId || resolutionId == member.TakeoverResolutionId || await db.MemberTypeChanges.AnyAsync(c => c.MemberId == memberId && c.ResolutionId == resolutionId, ct))
            throw new DomainException("Dieser Beschluss wurde für dieses Mitglied bereits verwendet.");
        if (member.EntryDate is { } entry && resolution!.Date < entry)
            throw new DomainException("Der Beschluss ist älter als der Eintritt des Mitglieds.");
        if (!confirmWarnings && await WarningsAsync(member, to, ct) is { Count: > 0 } warnings)
            throw new DomainException("Bitte zuerst bestätigen: " + string.Join(" ", warnings));

        var change = new MemberTypeChange { MemberId = memberId, From = member.Type, To = to, Date = Today, ResolutionId = resolutionId, RecordedAt = clock.GetUtcNow() };
        member.Type = to;
        db.MemberTypeChanges.Add(change);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return change;
    }

    /// <summary>
    /// Enters or corrects the real entry date of a member taken over from older lists (UC-T-04), or of one whose date is
    /// unknown. Null: unknown. A date that follows from an admission in the app is never changed.
    /// </summary>
    public async Task<Member> SetEntryDateAsync(Guid memberId, DateOnly? date, CancellationToken ct = default)
    {
        var m = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (m.AnonymisedAt is not null || m.Status is not (MemberStatus.Active or MemberStatus.Left)) throw new DomainException("Bei diesem Eintrag gibt es kein Eintrittsdatum.");
        if (m.TakenOverAt is null && m.EntryDate is not null) throw new DomainException("Das Eintrittsdatum stammt aus der Aufnahme in der App und kann nicht geändert werden.");
        if (date is { } d)
        {
            if (d > Today || d < Today.AddYears(-120)) throw new DomainException("Das Eintrittsdatum ist ungültig.");
            if (m.TakenOverAt is { } at && d > ClubTime.Date(at))
                throw new DomainException("Das Eintrittsdatum liegt nach der Übernahme in die App.");
            if (d < m.BirthDate) throw new DomainException("Das Eintrittsdatum liegt vor dem Geburtsdatum.");
            if (d > m.ExitDate) throw new DomainException("Das Eintrittsdatum liegt nach dem Austritt.");
        }
        m.EntryDate = date;
        await db.SaveChangesAsync(ct);
        return m;
    }

    /// <summary>What an ordinary member loses with the new type, and what happens to the family fee.</summary>
    private async Task<List<string>> WarningsAsync(Member m, MemberType to, CancellationToken ct)
    {
        var warnings = new List<string>();
        if (m.Type == MemberType.Ordinary)
        {
            if (!string.IsNullOrWhiteSpace(m.PraesidiumFunction))
                warnings.Add($"Achtung: {m.FullName} hat derzeit die Funktion „{m.PraesidiumFunction}“ im Präsidium. Nur ordentliche Mitglieder können gewählt werden; "
                    + "bitte vorher laut Statuten klären, was mit der Funktion geschieht. Die App ändert die Funktion nicht.");
            if (to == MemberType.Honorary) warnings.Add(Club.CanVote(to)
                ? "Ehrenmitglieder können nicht ins Präsidium gewählt werden."
                : "Ehrenmitglieder haben in der Generalversammlung kein Stimmrecht und können nicht ins Präsidium gewählt werden.");
        }
        if (Club.PaysFee(m.Type) && !Club.PaysFee(to) && await PayingDependantsAsync(m, ct) is { Count: > 0 } others)
            warnings.Add($"{m.FullName} zahlt den Beitrag für den Haushalt. Als {MemberTypes.Label(to)} entfällt er auch für {string.Join(", ", others.Select(o => o.FullName))}. "
                + "Bitte danach eine andere Person als Zahler/in festlegen.");
        return warnings;
    }

    private async Task<List<Member>> PayingDependantsAsync(Member head, CancellationToken ct) =>
        (await db.Members.Where(x => x.HouseholdHeadId == head.Id && x.Status == MemberStatus.Active).OrderBy(x => x.Number).ToListAsync(ct))
        .Where(x => Club.PaysFee(x.Type)).ToList();

    /// <summary>
    /// Another person of the household pays the family fee from now on, e.g. after the previous payer became an
    /// honorary member. Existing claims stay with the person they were made out to.
    /// </summary>
    public async Task ChangePayerAsync(Guid payerId, CancellationToken ct = default)
    {
        var payer = await db.Members.FindAsync([payerId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (payer.HouseholdHeadId is not { } oldId) throw new DomainException("Diese Person zahlt bereits selbst.");
        if (payer.Status != MemberStatus.Active) throw new DomainException("Nur ein aktives Mitglied kann den Beitrag zahlen.");
        if (!Club.PaysFee(payer.Type)) throw new DomainException($"{MemberTypes.PluralLabel(payer.Type)} zahlen keinen Beitrag.");
        var others = await db.Members.Where(x => x.HouseholdHeadId == oldId && x.Id != payerId).ToListAsync(ct);
        if (await db.Members.FindAsync([oldId], ct) is { AnonymisedAt: null } old) others.Add(old);
        payer.HouseholdHeadId = null;
        foreach (var o in others) o.HouseholdHeadId = payer.Id;
        await db.SaveChangesAsync(ct);
    }

    public async Task<MemberLifecycleDto?> GetAsync(Guid memberId, CancellationToken ct = default)
    {
        var m = await db.Members.FindAsync([memberId], ct);
        if (m is null) return null;
        var changes = await (
            from c in db.MemberTypeChanges.Where(c => c.MemberId == memberId)
            join r in db.Resolutions on c.ResolutionId equals r.Id into rs
            from r in rs.DefaultIfEmpty()
            orderby c.Date descending, c.RecordedAt descending
            select new { c, r }).ToListAsync(ct);
        var targets = new List<TypeTargetDto>();
        if (m.Status == MemberStatus.Active)
            foreach (var t in MemberTypes.All.Where(t => t != m.Type))
                targets.Add(new(t.ToString(), MemberTypes.Label(t), MemberTypes.DecidedBy(Club, m.Type, t).ToString(), await WarningsAsync(m, t, ct)));
        var open = (await db.FeeClaims.AsNoTracking().Where(c => c.MemberId == m.Id && c.Status == ClaimStatus.Open).OrderBy(c => c.Year).ToListAsync(ct))
            .Where(c => c.Outstanding > 0).Select(c => new OpenClaimDto(c.Id, c.Year, c.Reference, c.Outstanding, c.DueDate)).ToList();
        var headId = m.HouseholdHeadId ?? m.Id;
        var household = await db.Members.AsNoTracking().Where(x => (x.Id == headId || x.HouseholdHeadId == headId) && x.AnonymisedAt == null).OrderBy(x => x.Number).ToListAsync(ct);
        return new MemberLifecycleDto(m.Id, m.Type.ToString(), m.Status.ToString(), m.ExitReason?.ToString(), m.ExemptionProofUntil,
            MemberLifecycleRules.HasTerminationLetter(m),
            changes.Select(x => new TypeChangeDto(x.c.Id, x.c.From.ToString(), x.c.To.ToString(), x.c.Date, x.c.ResolutionId, x.r?.Label, x.r?.Title)).ToList(),
            targets, open,
            household.Count < 2 && m.HouseholdHeadId is null ? [] : household.Select(x => new HouseholdPersonDto(x.Id, x.FullName, x.Type.ToString(), x.Id == headId,
                x.Id != headId && x.Status == MemberStatus.Active && Club.PaysFee(x.Type))).ToList(),
            HouseholdFees.Unpaid(household, Club).Select(u => u.Text).FirstOrDefault(), await AfterExitAsync(m, ct),
            Membership.PlannedExit(m), Membership.CanWithdrawExit(m, Today));
    }

    /// <summary>What a person still has to settle after the exit, shown as soon as the exit is entered. The app changes none of it by itself.</summary>
    private async Task<List<string>> AfterExitAsync(Member m, CancellationToken ct)
    {
        var result = new List<string>();
        var planned = Membership.PlannedExit(m);
        if ((m.Status != MemberStatus.Left && planned is null) || m.AnonymisedAt is not null) return result;
        if (planned is not null && await PayingDependantsAsync(m, ct) is { Count: > 0 } others)
            result.Add($"Zahlt den Beitrag auch für {string.Join(", ", others.Select(o => o.FullName))}: eine andere Person als Zahler/in festlegen, sonst wird ihnen ab dem Austritt kein Beitrag vorgeschrieben");
        var items = await (from l in db.Loans.AsNoTracking() join i in db.InventoryItems.AsNoTracking() on l.ItemId equals i.Id where l.MemberId == m.Id && l.ReturnedOn == null orderby l.DueOn select new { i, l.DueOn }).ToListAsync(ct);
        result.AddRange(items.Select(x => $"Ausleihe offen: {x.i.Name} ({x.i.Label}), Rückgabe bis {x.DueOn:dd.MM.yyyy}"));
        result.AddRange((await db.InventoryItems.AsNoTracking().Where(i => i.ResponsibleMemberId == m.Id).OrderBy(i => i.Number).ToListAsync(ct)).Select(i => $"Verantwortlich für {i.Name} ({i.Label}): neue Person festlegen"));
        result.AddRange((await db.Tasks.AsNoTracking().Where(t => t.ResponsibleId == m.Id && t.Status == Tasks.ClubTaskStatus.Open).OrderBy(t => t.DueOn).ThenBy(t => t.Title).Select(t => t.Title).ToListAsync(ct)).Select(t => $"Aufgabe „{t}“: neue Person festlegen"));
        result.AddRange((await db.EntrustedEntries.AsNoTracking().Where(e => e.HolderIds.Contains(m.Id)).OrderBy(e => e.Name).Select(e => e.Name).ToListAsync(ct)).Select(n => $"Anvertraut: „{n}“, siehe Übergabe"));
        result.AddRange((await db.OfficeTerms.AsNoTracking().Where(t => t.MemberId == m.Id && t.EndedOn == null).ToListAsync(ct)).Select(t => $"Funktion {t.Function}: Ende eintragen und Rolle im Anmeldedienst entziehen"));
        result.AddRange((await db.AccountLinks.AsNoTracking().Where(l => l.MemberId == m.Id && l.Status == LinkStatus.Confirmed && l.RolesRemovedOn == null).ToListAsync(ct)).Select(l => $"Login „{l.Username}“: Rollen entziehen und Konto im Anmeldedienst sperren, dann unter „Zugänge & DSGVO“ bestätigen"));
        return result;
    }

    /// <summary>Termination letter for an exit by termination that a resolution decided (UC-M-05). Null if there is none.</summary>
    public async Task<(byte[] Pdf, string FileName)?> TerminationLetterAsync(Guid memberId, CancellationToken ct = default)
    {
        var m = await db.Members.FindAsync([memberId], ct);
        if (m is null || !MemberLifecycleRules.HasTerminationLetter(m)) return null;
        var resolution = await ResolutionLookup.FindAsync(db, m.ExitResolutionId!.Value, ResolutionUse.HistoricalSource, ct);
        if (resolution is null) return null;
        var open = m.ExitReason == ExitReason.Arrears
            ? await db.FeeClaims.Where(c => c.MemberId == m.Id && c.Status == ClaimStatus.Open).OrderBy(c => c.Year).ToListAsync(ct)
            : [];
        // Exits from before reasons were stored have none.
        var reason = (await MembershipEndings.CurrentReasonsAsync(db, [resolution.Id], ct))[resolution.Id].Where(x => x.MemberId == m.Id).Select(x => x.Text).FirstOrDefault();
        var pdf = TerminationLetterPdf.Render(club.Value, m, resolution, open.Where(c => c.Outstanding > 0).ToList(), Today, reason);
        return (pdf, $"Beendigung-{m.Number?.ToString() ?? m.Id.ToString("N")[..8]}.pdf");
    }
}
