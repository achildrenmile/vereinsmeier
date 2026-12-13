using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Handover;

public sealed record PersonRef(Guid Id, string Name, bool Active);

public sealed record EntrustedInput(EntrustedKind Kind, string? Name, List<Guid>? HolderIds, Guid? DeputyId, string? KeptAt, bool Important = true);

public sealed record EntryDto(Guid Id, string Kind, string KindLabel, string Name, List<PersonRef> Holders, PersonRef? Deputy, string KeptAt, bool Important,
    bool SingleHolder, bool HolderGone, string? Warning, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <param name="State">Done, Noted (cannot be handed over, with a note) or Open.</param>
/// <param name="Derived">The state comes from the inventory, the login roles or the tasks and is not ticked here.</param>
public sealed record ItemDto(Guid Id, string Kind, string Title, string? Hint, PersonRef? Successor, string State, DateOnly? DoneOn, string? DoneBy, string? Note, bool Derived, bool CanTick);

public sealed record ChecklistDto(Guid Id, Guid? MemberId, string Name, string Reason, string? Function, DateOnly? EndsOn, bool EndPassed, DateOnly StartedOn, string StartedBy,
    string Status, DateOnly? ClosedOn, string? ClosedByName, int Done, int Noted, int Open, List<ItemDto> Items);

public sealed record SuggestionDto(Guid MemberId, string Name, Guid? OfficeTermId, string Reason, string? Function, DateOnly? EndsOn, List<string> Why, List<ItemDto> Items);

public sealed record StartInput(Guid MemberId, Guid? OfficeTermId = null, DateOnly? EndsOn = null);

public sealed record ItemEdit(Guid? SuccessorId, string? Note);

public sealed record TickInput(Guid? SuccessorId);

public sealed record NewItemInput(string? Title, string? Hint);

/// <summary>UC-G-03: what is entrusted to people and the handover when somebody leaves a function or the club.</summary>
public sealed class HandoverService(VereinsDb db, IHandoverTaskSource tasks, IOptions<ClubOptions> club, ICurrentActor actor, TimeProvider clock)
{
    private const long LockKey = 7300850;

    private DateOnly Today => ClubTime.Today(clock);
    private HandoverOptions Options => club.Value.Handover;

    /// <summary>Entries and checklists change one at a time, so two people cannot tick and close at the same moment.</summary>
    public static Task LockAsync(VereinsDb db, CancellationToken ct) => db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockKey})", ct);

    private async Task<T> LockedAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ct);
        var result = await work();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public static string KindLabel(EntrustedKind k) => k switch
    {
        EntrustedKind.BankAuthority => "Zeichnungsberechtigung bei der Bank",
        EntrustedKind.Account => "Konto oder Dienst",
        EntrustedKind.Domain => "Domain",
        EntrustedKind.Key => "Schlüssel",
        EntrustedKind.Device => "Gerät",
        EntrustedKind.Document => "Dokumente",
        EntrustedKind.SocialMedia => "Social Media",
        EntrustedKind.ChatGroup => "Chatgruppe",
        _ => "Sonstiges",
    };

    /// <summary>What the person has to do outside the app: the app withdraws nothing there.</summary>
    private static string OutsideHint(EntrustedKind k) => k switch
    {
        EntrustedKind.BankAuthority => "Bei der Bank: Zeichnungsberechtigung ändern oder löschen lassen.",
        EntrustedKind.Key => "Schlüssel zurückgeben oder weitergeben.",
        EntrustedKind.Document => "Unterlagen übergeben.",
        EntrustedKind.Device => "Gerät zurückgeben und den Zugang am Gerät ändern.",
        EntrustedKind.ChatGroup => "In der Gruppe: Verwaltung übergeben oder die Person entfernen.",
        _ => "Beim Anbieter: Zugang übergeben oder ändern. Passwörter werden hier nicht erfasst.",
    };

    // ---- Entries ----

    private async Task<Dictionary<Guid, PersonRef>> PeopleAsync(IEnumerable<Guid?> ids, CancellationToken ct)
    {
        var wanted = ids.OfType<Guid>().Distinct().ToList();
        return (await db.Members.AsNoTracking().Where(m => wanted.Contains(m.Id)).ToListAsync(ct))
            .ToDictionary(m => m.Id, m => new PersonRef(m.Id, m.AnonymisedAt is null ? m.FullName : RetentionService.AnonymisedName, m.Status == MemberStatus.Active && m.AnonymisedAt is null));
    }

    private static PersonRef Gone(Guid id) => new(id, "(unbekannt)", false);

    public async Task<List<EntryDto>> EntriesAsync(CancellationToken ct = default)
    {
        var entries = await db.EntrustedEntries.AsNoTracking().OrderBy(e => e.Kind).ThenBy(e => e.Name).ToListAsync(ct);
        var people = await PeopleAsync(entries.SelectMany(e => e.HolderIds.Select(h => (Guid?)h).Append(e.DeputyId)), ct);
        return entries.Select(e => ToDto(e, people)).ToList();
    }

    private static EntryDto ToDto(EntrustedEntry e, Dictionary<Guid, PersonRef> people)
    {
        var holders = e.HolderIds.Distinct().Select(h => people.GetValueOrDefault(h) ?? Gone(h)).ToList();
        var single = HandoverRules.SingleHolder(e);
        var gone = holders.Any(h => !h.Active);
        var warning = holders.Count == 0 ? "Niemand ist als Halter eingetragen."
            : gone ? "Ein Halter ist nicht mehr im Verein."
            : single ? "Nur eine Person hat diesen Zugang." : null;
        return new(e.Id, e.Kind.ToString(), KindLabel(e.Kind), e.Name, holders, e.DeputyId is { } d ? people.GetValueOrDefault(d) ?? Gone(d) : null, e.KeptAt, e.Important,
            single, gone, warning, e.UpdatedAt, e.UpdatedBy);
    }

    private async Task CheckEntryAsync(EntrustedInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) throw new DomainException("Bezeichnung ist Pflicht.");
        if (input.Name.Trim().Length > 200) throw new DomainException("Die Bezeichnung ist zu lang (höchstens 200 Zeichen).");
        if (string.IsNullOrWhiteSpace(input.KeptAt)) throw new DomainException("Bitte angeben, wo der Zugang verwahrt wird, zum Beispiel „Passwortmanager des Vereins“.");
        if (input.KeptAt.Trim().Length > 300) throw new DomainException("Die Angabe, wo der Zugang verwahrt wird, ist zu lang (höchstens 300 Zeichen).");
        if (!Enum.IsDefined(input.Kind)) throw new DomainException("Unbekannte Art.");
        HandoverRules.RejectSecrets(input.Name, input.KeptAt);
        var holders = (input.HolderIds ?? []).Distinct().ToList();
        if (holders.Count == 0) throw new DomainException("Mindestens ein Halter ist nötig.");
        if (holders.Count > 20) throw new DomainException("Höchstens 20 Halter.");
        if (input.DeputyId is { } deputy && holders.Contains(deputy)) throw new DomainException("Die Vertretung ist schon Halter.");
        var ids = holders.Concat(input.DeputyId is { } d ? [d] : []).ToList();
        var found = await db.Members.AsNoTracking().Where(m => ids.Contains(m.Id) && m.AnonymisedAt == null && m.Status != MemberStatus.Rejected && m.Status != MemberStatus.Applied).CountAsync(ct);
        if (found != ids.Count) throw new DomainException("Halter und Vertretung müssen Mitglieder sein.");
    }

    public Task<EntryDto> AddEntryAsync(EntrustedInput input, CancellationToken ct = default) => LockedAsync(async () =>
    {
        await CheckEntryAsync(input, ct);
        var e = new EntrustedEntry { UpdatedAt = clock.GetUtcNow(), UpdatedBy = actor.Name };
        Apply(e, input);
        db.EntrustedEntries.Add(e);
        return await DescribeAsync(e, ct);
    }, ct);

    public Task<EntryDto> UpdateEntryAsync(Guid id, EntrustedInput input, CancellationToken ct = default) => LockedAsync(async () =>
    {
        var e = await db.EntrustedEntries.FindAsync([id], ct) ?? throw new DomainException("Eintrag nicht gefunden.");
        await CheckEntryAsync(input, ct);
        Apply(e, input);
        e.UpdatedAt = clock.GetUtcNow();
        e.UpdatedBy = actor.Name;
        return await DescribeAsync(e, ct);
    }, ct);

    private static void Apply(EntrustedEntry e, EntrustedInput input)
    {
        e.Kind = input.Kind;
        e.Name = input.Name!.Trim();
        e.HolderIds = input.HolderIds!.Distinct().ToList();
        e.DeputyId = input.DeputyId;
        e.KeptAt = input.KeptAt!.Trim();
        e.Important = input.Important;
    }

    private async Task<EntryDto> DescribeAsync(EntrustedEntry e, CancellationToken ct) =>
        ToDto(e, await PeopleAsync(e.HolderIds.Select(h => (Guid?)h).Append(e.DeputyId), ct));

    public Task DeleteEntryAsync(Guid id, CancellationToken ct = default) => LockedAsync(async () =>
    {
        var e = await db.EntrustedEntries.FindAsync([id], ct) ?? throw new DomainException("Eintrag nicht gefunden.");
        db.EntrustedEntries.Remove(e);
        return true;
    }, ct);

    /// <summary>Visible, not blocking: things the Präsidium should look at.</summary>
    public async Task<List<string>> WarningsAsync(CancellationToken ct = default)
    {
        var result = new List<string>();
        foreach (var e in (await EntriesAsync(ct)).Where(e => e.Important && e.Warning is not null))
            result.Add($"„{e.Name}“: {e.Warning}");
        var suggestions = await SuggestionsAsync(ct);
        if (suggestions.Count > 0) result.Add(suggestions.Count == 1 ? "Für eine Person wird eine Übergabe vorgeschlagen." : $"Für {suggestions.Count} Personen wird eine Übergabe vorgeschlagen.");
        var today = Today;
        var open = await db.HandoverChecklists.AsNoTracking().Include(c => c.Items).AsSplitQuery().Where(c => c.Status == HandoverStatus.Open).ToListAsync(ct);
        var ends = await TermEndsAsync(open, ct);
        var derived = await DerivedAsync(db, tasks, open, ct);
        var late = open.Count(c => HandoverRules.EffectiveEnd(c, c.OfficeTermId is { } t ? ends.GetValueOrDefault(t) : null) is { } e && e <= today && c.Items.Any(i => i.DoneOn is null && !derived.ContainsKey(i.Id) && string.IsNullOrWhiteSpace(i.Note)));
        if (late > 0) result.Add(late == 1 ? "Eine Übergabe ist nach dem Ende noch offen." : $"{late} Übergaben sind nach dem Ende noch offen.");
        return result;
    }

    private async Task<Dictionary<Guid, DateOnly?>> TermEndsAsync(IEnumerable<HandoverChecklist> lists, CancellationToken ct)
    {
        var ids = lists.Select(c => c.OfficeTermId).OfType<Guid>().Distinct().ToList();
        return await db.OfficeTerms.AsNoTracking().Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.EndedOn, ct);
    }

    // ---- Suggestions and the items of a new checklist ----

    private sealed record Source(Guid MemberId, Guid? TermId, HandoverReason Reason, string? Function, DateOnly? EndsOn, List<string> Why);

    public async Task<List<SuggestionDto>> SuggestionsAsync(CancellationToken ct = default)
    {
        var today = Today;
        var since = today.AddMonths(-Math.Max(1, Options.SuggestMonths));
        var terms = await db.OfficeTerms.AsNoTracking().Where(t => !t.EndedWhenRecorded).ToListAsync(ct);
        var members = await db.Members.AsNoTracking().Where(m => m.AnonymisedAt == null && m.Status != MemberStatus.Applied && m.Status != MemberStatus.Rejected).ToListAsync(ct);
        var byId = members.ToDictionary(m => m.Id);
        var started = await db.HandoverChecklists.AsNoTracking().Select(c => new { c.MemberId, c.OfficeTermId, c.Reason, c.Status }).ToListAsync(ct);
        var withLogin = (await db.AccountLinks.AsNoTracking().Where(l => l.Status == LinkStatus.Confirmed).Select(l => l.MemberId).ToListAsync(ct)).OfType<Guid>().ToHashSet();
        var sources = new List<Source>();

        foreach (var t in terms)
        {
            if (!byId.ContainsKey(t.MemberId)) continue;
            var resigned = t.EndedOn is null && t.ResignationReceivedOn is not null;
            var ended = t.EndedOn is { } end && end >= since;
            if (!resigned && !ended) continue;
            // A re-election ends one term and starts the next one on the same day: nothing to hand over.
            if (t.EndedOn is { } e && terms.Any(o => o.Id != t.Id && o.MemberId == t.MemberId && OfficeFunctions.Same(o.Function, t.Function) && OfficeRules.HoldsOn(o, e))) continue;
            if (started.Any(s => s.OfficeTermId == t.Id)) continue;
            sources.Add(new(t.MemberId, t.Id, resigned ? HandoverReason.ResignationDeclared : HandoverReason.FunctionEnded, t.Function, t.EndedOn,
                [resigned ? $"Rücktritt als {t.Function} erklärt" : $"Funktion {t.Function} endet" + (t.EndedOn > today ? $" am {ClubTime.Text(t.EndedOn!.Value)}" : $" (seit {ClubTime.Text(t.EndedOn!.Value)})")]));
        }
        foreach (var m in members.Where(m => m.Status == MemberStatus.Left || m.ExitDate is not null))
        {
            if (m.ExitDate is { } exit && exit < since) continue;
            if (started.Any(s => s.MemberId == m.Id && s.Reason == HandoverReason.MemberLeft)) continue;
            var has = withLogin.Contains(m.Id) || await db.EntrustedEntries.AnyAsync(e => e.HolderIds.Contains(m.Id) || e.DeputyId == m.Id, ct)
                || await db.Loans.AnyAsync(l => l.MemberId == m.Id && l.ReturnedOn == null, ct) || (await tasks.OpenAsync(m.Id, ct)).Count > 0;
            if (!has) continue;
            sources.Add(new(m.Id, null, HandoverReason.MemberLeft, null, m.ExitDate,
                [m.ExitDate is { } x ? $"Austritt am {ClubTime.Text(x)}" : "Ausgetreten"]));
        }

        var result = new List<SuggestionDto>();
        foreach (var g in sources.GroupBy(s => s.MemberId))
        {
            if (started.Any(s => s.MemberId == g.Key && s.Status == HandoverStatus.Open)) continue;
            var first = g.OrderBy(s => s.Reason == HandoverReason.MemberLeft ? 0 : s.Reason == HandoverReason.FunctionEnded ? 1 : 2).First();
            var m = byId[g.Key];
            // A person who left and also held a function: one checklist, tied to the term so it is not suggested a second time.
            var term = g.FirstOrDefault(s => s.TermId is not null);
            var items = await BuildAsync(m, term?.TermId, term?.Function, ct);
            result.Add(new(m.Id, m.FullName, term?.TermId, first.Reason.ToString(), term?.Function, first.EndsOn ?? m.ExitDate, g.SelectMany(s => s.Why).Distinct().ToList(), items.Select(i => Preview(i)).ToList()));
        }
        return result.OrderBy(s => s.EndsOn ?? DateOnly.MaxValue).ThenBy(s => s.Name).ToList();
    }

    private static ItemDto Preview(HandoverItem i) => new(i.Id, i.Kind.ToString(), i.Title, i.Hint, null, "Open", null, null, null, false, false);

    /// <summary>The items a new checklist would have. Entries, loans and tasks come from their own modules and are not entered twice.</summary>
    private async Task<List<HandoverItem>> BuildAsync(Member m, Guid? termId, string? function, CancellationToken ct)
    {
        var items = new List<HandoverItem>();
        var sort = 0;
        HandoverItem Add(HandoverItemKind kind, Guid? source, string title, string? hint)
        {
            var i = new HandoverItem { Kind = kind, SourceId = source, Title = title, Hint = hint, Sort = sort++ };
            items.Add(i);
            return i;
        }

        foreach (var e in await db.EntrustedEntries.AsNoTracking().Where(e => e.HolderIds.Contains(m.Id) || e.DeputyId == m.Id).OrderBy(e => e.Kind).ThenBy(e => e.Name).ToListAsync(ct))
            Add(HandoverItemKind.Entry, e.Id, $"{KindLabel(e.Kind)}: {e.Name}",
                $"{(e.DeputyId == m.Id && !e.HolderIds.Contains(m.Id) ? "Vertretung" : "Halter")}. Verwahrt: {e.KeptAt}. {OutsideHint(e.Kind)}");

        var loans = await db.Loans.AsNoTracking().Where(l => l.MemberId == m.Id && l.ReturnedOn == null).OrderBy(l => l.DueOn).ToListAsync(ct);
        var loanItemIds = loans.Select(l => l.ItemId).ToList();
        var loanItems = await db.InventoryItems.AsNoTracking().Where(i => loanItemIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
        foreach (var l in loans)
            Add(HandoverItemKind.Loan, l.Id, loanItems.TryGetValue(l.ItemId, out var item) ? $"{item.Label} {item.Name}" : "Gegenstand aus dem Inventar",
                $"Ausgeliehen bis {ClubTime.Text(l.DueOn)}. Die Rückgabe wird im Inventar erfasst und hier angezeigt.");

        foreach (var t in await tasks.OpenAsync(m.Id, ct))
            Add(HandoverItemKind.Task, t.Id, $"Aufgabe: {t.Title}", "Die Aufgabe wird bei den Aufgaben erledigt oder einer anderen Person gegeben.");

        var roles = club.Value.Offices.Functions;
        var today = Today;
        foreach (var t in await db.OfficeTerms.AsNoTracking().Where(t => t.MemberId == m.Id && !t.EndedWhenRecorded).ToListAsync(ct))
        {
            if (t.Id != termId && !OfficeRules.HoldsOn(t, today)) continue;
            if (roles.FirstOrDefault(f => OfficeFunctions.Same(f.Name, t.Function))?.Role is not { } role) continue;
            if (t.RoleGrantedAt is null && t.RoleWithdrawnAt is null) continue;
            Add(HandoverItemKind.Role, t.Id, $"Rolle „{OfficeFunctions.RoleName(role)}“ im Zugang entziehen ({t.Function})",
                "Im Anmeldedienst: Rolle entziehen. Die App ändert keine Rollen; die Person trägt ein, dass es geschehen ist (Funktionen & Meldungen).");
        }
        if (m.Status == MemberStatus.Left || m.ExitDate is not null)
            if (await db.AccountLinks.AnyAsync(l => l.MemberId == m.Id && l.Status == LinkStatus.Confirmed, ct))
                Add(HandoverItemKind.Role, null, "Zugang im Anmeldedienst sperren oder löschen", "Im Anmeldedienst: das Konto der Person sperren. Die App löscht keine Konten.");

        var functions = OfficeFunctions.Split(m.PraesidiumFunction).Concat(function is null ? [] : [function]).ToList();
        foreach (var s in Options.StandardItems.Where(s => string.IsNullOrWhiteSpace(s.Function) || functions.Any(f => OfficeFunctions.Same(f, s.Function))))
            Add(HandoverItemKind.Standard, null, s.Text.Trim(), null);
        return items;
    }

    public async Task<List<ItemDto>> PreviewAsync(Guid memberId, Guid? termId, CancellationToken ct = default)
    {
        var m = await RequireMemberAsync(memberId, ct);
        var term = termId is { } t ? await db.OfficeTerms.AsNoTracking().FirstOrDefaultAsync(x => x.Id == t && x.MemberId == memberId, ct) ?? throw new DomainException("Funktionsperiode nicht gefunden.") : null;
        return (await BuildAsync(m, term?.Id, term?.Function, ct)).Select(Preview).ToList();
    }

    private async Task<Member> RequireMemberAsync(Guid id, CancellationToken ct)
    {
        var m = await db.Members.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (m.AnonymisedAt is not null || m.Status is MemberStatus.Applied or MemberStatus.Rejected) throw new DomainException("Für diese Person gibt es keine Übergabe.");
        return m;
    }

    // ---- Checklists ----

    public Task<ChecklistDto> StartAsync(StartInput input, CancellationToken ct = default) => LockedAsync(async () =>
    {
        var today = Today;
        var m = await RequireMemberAsync(input.MemberId, ct);
        if (await db.HandoverChecklists.AnyAsync(c => c.MemberId == m.Id && c.Status == HandoverStatus.Open, ct))
            throw new DomainException("Für diese Person gibt es schon eine offene Übergabe.");
        OfficeTerm? term = null;
        if (input.OfficeTermId is { } tid)
            term = await db.OfficeTerms.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid && t.MemberId == m.Id, ct) ?? throw new DomainException("Funktionsperiode nicht gefunden.");
        OfficeRules.RequirePlausible(today, input.EndsOn);
        var reason = m.Status == MemberStatus.Left || m.ExitDate is not null ? HandoverReason.MemberLeft
            : term is { EndedOn: not null } ? HandoverReason.FunctionEnded
            : term is { ResignationReceivedOn: not null } ? HandoverReason.ResignationDeclared : HandoverReason.Manual;
        var c = new HandoverChecklist
        {
            MemberId = m.Id, Reason = reason, OfficeTermId = term?.Id, Function = term?.Function, StartedOn = today, StartedBy = actor.Name, Status = HandoverStatus.Open,
            EndsOn = input.EndsOn ?? (reason == HandoverReason.MemberLeft ? m.ExitDate : term?.EndedOn),
        };
        c.Items.AddRange(await BuildAsync(m, term?.Id, term?.Function, ct));
        foreach (var i in c.Items) i.ChecklistId = c.Id;
        db.HandoverChecklists.Add(c);
        await db.SaveChangesAsync(ct);
        return await DescribeAsync(c, ct);
    }, ct);

    private IQueryable<HandoverChecklist> Lists => db.HandoverChecklists.Include(c => c.Items.OrderBy(i => i.Sort)).AsSplitQuery();

    public async Task<List<ChecklistDto>> ListAsync(CancellationToken ct = default)
    {
        var lists = await Lists.AsNoTracking().OrderBy(c => c.Status).ThenByDescending(c => c.StartedOn).ToListAsync(ct);
        return await DescribeAsync(lists, ct);
    }

    public async Task<ChecklistDto?> GetAsync(Guid id, CancellationToken ct = default) =>
        await Lists.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct) is { } c ? (await DescribeAsync([c], ct))[0] : null;

    /// <summary>The checklists of one person, for the person's own view.</summary>
    public async Task<List<ChecklistDto>> OfMemberAsync(Guid memberId, CancellationToken ct = default) =>
        await DescribeAsync(await Lists.AsNoTracking().Where(c => c.MemberId == memberId).OrderBy(c => c.Status).ThenByDescending(c => c.StartedOn).ToListAsync(ct), ct);

    private async Task<ChecklistDto> DescribeAsync(HandoverChecklist c, CancellationToken ct) => (await DescribeAsync([c], ct))[0];

    /// <summary>
    /// A day for each item, by its id, that was handled in another module: returned loan, withdrawn role, task closed or given
    /// to somebody else. Open items are missing.
    /// </summary>
    public static async Task<Dictionary<Guid, DateOnly>> DerivedAsync(VereinsDb db, IHandoverTaskSource tasks, IEnumerable<HandoverChecklist> lists, CancellationToken ct)
    {
        var all = lists.Where(c => c.Status == HandoverStatus.Open).SelectMany(c => c.Items.Where(i => i.DoneOn is null && i.SourceId is not null).Select(i => (c.MemberId, Item: i))).ToList();
        var items = all.Select(x => x.Item).ToList();
        var result = new Dictionary<Guid, DateOnly>();
        void Set(HandoverItemKind kind, Guid source, DateOnly day)
        {
            foreach (var i in items.Where(i => i.Kind == kind && i.SourceId == source)) result[i.Id] = day;
        }
        var loanIds = items.Where(i => i.Kind == HandoverItemKind.Loan).Select(i => i.SourceId!.Value).ToList();
        foreach (var l in await db.Loans.AsNoTracking().Where(l => loanIds.Contains(l.Id) && l.ReturnedOn != null).ToListAsync(ct)) Set(HandoverItemKind.Loan, l.Id, l.ReturnedOn!.Value);
        var termIds = items.Where(i => i.Kind == HandoverItemKind.Role).Select(i => i.SourceId!.Value).ToList();
        foreach (var t in await db.OfficeTerms.AsNoTracking().Where(t => termIds.Contains(t.Id) && t.RoleWithdrawnAt != null).ToListAsync(ct))
            if (t.RoleGrantedAt is null || t.RoleWithdrawnAt >= t.RoleGrantedAt) Set(HandoverItemKind.Role, t.Id, ClubTime.Date(t.RoleWithdrawnAt!.Value));
        var given = all.Where(x => x.Item.Kind == HandoverItemKind.Task).ToLookup(x => new HandoverTaskRef(x.Item.SourceId!.Value, x.MemberId), x => x.Item.Id);
        foreach (var (task, day) in await tasks.EndedOnAsync(given.Select(g => g.Key).ToList(), ct))
            foreach (var id in given[task]) result[id] = day;
        return result;
    }

    private async Task<List<ChecklistDto>> DescribeAsync(List<HandoverChecklist> lists, CancellationToken ct)
    {
        var today = Today;
        var items = lists.SelectMany(c => c.Items).ToList();
        var derived = await DerivedAsync(db, tasks, lists, ct);
        var people = await PeopleAsync(lists.SelectMany(c => new Guid?[] { c.MemberId, c.ClosedByMemberId }).Concat(items.Select(i => i.SuccessorId)), ct);
        var ends = await TermEndsAsync(lists, ct);
        return lists.Select(c =>
        {
            var dtos = c.Items.OrderBy(i => i.Sort).Select(i =>
            {
                var auto = i.DoneOn is null && derived.TryGetValue(i.Id, out var d) ? (DateOnly?)d : null;
                var done = i.DoneOn ?? auto;
                var note = string.IsNullOrWhiteSpace(i.Note) ? null : i.Note;
                var state = done is not null ? "Done" : note is not null ? "Noted" : "Open";
                var isDerived = auto is not null || (i.Kind is HandoverItemKind.Loan or HandoverItemKind.Task);
                return new ItemDto(i.Id, i.Kind.ToString(), i.Title, i.Hint, i.SuccessorId is { } sid ? people.GetValueOrDefault(sid) ?? Gone(sid) : null,
                    state, done, i.DoneBy ?? (auto is null ? null : "automatisch"), note, isDerived, c.Status == HandoverStatus.Open && done is null && i.Kind is not (HandoverItemKind.Loan or HandoverItemKind.Task));
            }).ToList();
            var end = HandoverRules.EffectiveEnd(c, c.OfficeTermId is { } t ? ends.GetValueOrDefault(t) : null);
            var person = c.MemberId is { } mid ? people.GetValueOrDefault(mid) : null;
            return new ChecklistDto(c.Id, c.MemberId, person?.Name ?? RetentionService.AnonymisedName, c.Reason.ToString(), c.Function, end, end is { } e && e <= today, c.StartedOn, c.StartedBy,
                c.Status.ToString(), c.ClosedOn, c.ClosedByMemberId is { } cb ? people.GetValueOrDefault(cb)?.Name : c.ClosedBy,
                dtos.Count(d => d.State == "Done"), dtos.Count(d => d.State == "Noted"), dtos.Count(d => d.State == "Open"), dtos);
        }).ToList();
    }

    /// <summary>The open checklist with its items, loaded for a change. The caller holds the lock.</summary>
    private async Task<HandoverChecklist> OpenAsync(Guid id, CancellationToken ct)
    {
        var c = await Lists.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new DomainException("Übergabe nicht gefunden.");
        if (c.Status != HandoverStatus.Open) throw new DomainException("Die Übergabe ist schon abgeschlossen.");
        return c;
    }

    private static HandoverItem Item(HandoverChecklist c, Guid itemId) =>
        c.Items.FirstOrDefault(i => i.Id == itemId) ?? throw new DomainException("Punkt nicht gefunden.");

    private async Task<Member?> SuccessorAsync(Guid? id, HandoverChecklist c, CancellationToken ct)
    {
        if (id is not { } sid) return null;
        if (sid == c.MemberId) throw new DomainException("Die Nachfolge kann nicht die Person selbst sein.");
        var m = await db.Members.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sid, ct);
        if (m is not { Status: MemberStatus.Active, AnonymisedAt: null }) throw new DomainException("Die Nachfolge muss ein aktives Mitglied sein.");
        return m;
    }

    private static string? CleanNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        if (note.Trim().Length > 1000) throw new DomainException("Der Vermerk ist zu lang (höchstens 1000 Zeichen).");
        HandoverRules.RejectSecrets(note);
        return note.Trim();
    }

    /// <summary>Sets successor and note of an item exactly as given. A note on an open item says why it cannot be handed over.</summary>
    public Task<ChecklistDto> EditItemAsync(Guid id, Guid itemId, ItemEdit input, CancellationToken ct = default) => LockedAsync(async () =>
    {
        var c = await OpenAsync(id, ct);
        var i = Item(c, itemId);
        if (i.DoneOn is not null) throw new DomainException("Der Punkt ist schon erledigt.");
        await SuccessorAsync(input.SuccessorId, c, ct);
        i.SuccessorId = input.SuccessorId;
        i.Note = CleanNote(input.Note);
        return await DescribeAsync(c, ct);
    }, ct);

    /// <summary>Ticks an item off with today's date. For an entry the successor takes over the place of the person in the list.</summary>
    public Task<ChecklistDto> TickAsync(Guid id, Guid itemId, TickInput input, CancellationToken ct = default) => LockedAsync(async () =>
    {
        var c = await OpenAsync(id, ct);
        var i = Item(c, itemId);
        if (i.DoneOn is not null) throw new DomainException("Der Punkt ist schon erledigt.");
        if (i.Kind == HandoverItemKind.Loan) throw new DomainException("Die Rückgabe wird im Inventar erfasst.");
        if (i.Kind == HandoverItemKind.Task) throw new DomainException("Die Aufgabe wird bei den Aufgaben erledigt oder einer anderen Person gegeben.");
        var successor = await SuccessorAsync(input.SuccessorId ?? i.SuccessorId, c, ct);
        i.SuccessorId = successor?.Id;
        i.DoneOn = Today;
        i.DoneBy = actor.Name;
        if (i.Kind == HandoverItemKind.Entry && i.SourceId is { } eid && c.MemberId is { } leaving && await db.EntrustedEntries.FindAsync([eid], ct) is { } entry)
        {
            var holders = entry.HolderIds.Where(h => h != leaving).ToList();
            var wasHolder = holders.Count != entry.HolderIds.Count;
            var wasDeputy = entry.DeputyId == leaving;
            if (successor is not null)
            {
                if (wasHolder && !holders.Contains(successor.Id)) holders.Add(successor.Id);
                if (wasHolder && entry.DeputyId == successor.Id) entry.DeputyId = null;
                if (wasDeputy) entry.DeputyId = holders.Contains(successor.Id) ? null : successor.Id;
            }
            else if (wasDeputy) entry.DeputyId = null;
            entry.HolderIds = holders;
            entry.UpdatedAt = clock.GetUtcNow();
            entry.UpdatedBy = actor.Name;
        }
        return await DescribeAsync(c, ct);
    }, ct);

    public Task<ChecklistDto> AddItemAsync(Guid id, NewItemInput input, CancellationToken ct = default) => LockedAsync(async () =>
    {
        var c = await OpenAsync(id, ct);
        if (string.IsNullOrWhiteSpace(input.Title)) throw new DomainException("Text ist Pflicht.");
        if (input.Title.Trim().Length > 200 || input.Hint?.Trim().Length > 500) throw new DomainException("Der Text ist zu lang.");
        HandoverRules.RejectSecrets(input.Title, input.Hint);
        // Added through the set: a new item with a ready key would otherwise be taken for an existing one.
        db.HandoverItems.Add(new HandoverItem { ChecklistId = c.Id, Kind = HandoverItemKind.Manual, Title = input.Title.Trim(), Hint = string.IsNullOrWhiteSpace(input.Hint) ? null : input.Hint.Trim(), Sort = c.Items.Count == 0 ? 0 : c.Items.Max(i => i.Sort) + 1 });
        return await DescribeAsync(c, ct);
    }, ct);

    public Task<ChecklistDto> RemoveItemAsync(Guid id, Guid itemId, CancellationToken ct = default) => LockedAsync(async () =>
    {
        var c = await OpenAsync(id, ct);
        var i = Item(c, itemId);
        if (i.Kind != HandoverItemKind.Manual || i.DoneOn is not null) throw new DomainException("Nur ein selbst hinzugefügter, offener Punkt kann entfernt werden.");
        c.Items.Remove(i);
        db.HandoverItems.Remove(i);
        return await DescribeAsync(c, ct);
    }, ct);

    /// <summary>Entries, loans and tasks of the person that are not on the list yet. Items already on the list stay as they are.</summary>
    private async Task<List<HandoverItem>> NewItemsAsync(HandoverChecklist c, CancellationToken ct)
    {
        if (c.MemberId is not { } mid) throw new DomainException("Die Person ist anonymisiert.");
        var m = await db.Members.AsNoTracking().FirstAsync(x => x.Id == mid, ct);
        var fresh = (await BuildAsync(m, c.OfficeTermId, c.Function, ct))
            .Where(i => i.Kind is not (HandoverItemKind.Standard or HandoverItemKind.Manual) && !c.Items.Any(x => x.Kind == i.Kind && x.SourceId == i.SourceId && (i.SourceId != null))).ToList();
        // The login of a person who left is not tied to a source.
        return fresh.Where(i => i.SourceId is not null || !c.Items.Any(x => x.Kind == i.Kind && x.SourceId is null && x.Title == i.Title)).ToList();
    }

    /// <summary>Adds what came after the start: new entries, loans and tasks of the person. Items already on the list stay as they are.</summary>
    public Task<(ChecklistDto Checklist, int Added)> RefreshAsync(Guid id, CancellationToken ct = default) => LockedAsync(async () =>
    {
        var c = await OpenAsync(id, ct);
        var fresh = await NewItemsAsync(c, ct);
        var sort = c.Items.Count == 0 ? 0 : c.Items.Max(i => i.Sort) + 1;
        foreach (var i in fresh)
        {
            i.ChecklistId = c.Id;
            i.Sort = sort++;
            db.HandoverItems.Add(i);
        }
        return (await DescribeAsync(c, ct), fresh.Count);
    }, ct);

    /// <summary>The member a login is linked to; null without a confirmed link. Never matched by address.</summary>
    public async Task<Guid?> MemberIdAsync(ClaimsPrincipal user, CancellationToken ct = default) =>
        AccountIdentity.From(user) is { } who
            ? await db.AccountLinks.AsNoTracking().Where(l => l.Subject == who.Subject && l.Status == LinkStatus.Confirmed).Select(l => l.MemberId).FirstOrDefaultAsync(ct) : null;

    /// <summary>
    /// Closes the checklist. The person who closes it is another member of the Präsidium than the departing one, and every item is
    /// done or has a note. Items whose state comes from another module are written down as they are now, so the record stays as it was.
    /// </summary>
    public Task<ChecklistDto> CloseAsync(Guid id, ClaimsPrincipal user, CancellationToken ct = default) => LockedAsync(async () =>
    {
        var c = await OpenAsync(id, ct);
        var closer = await MemberIdAsync(user, ct)
            ?? throw new DomainException("Dein Zugang ist mit keinem Mitglied verknüpft. So lässt sich nicht prüfen, dass nicht die Person selbst die Übergabe abschließt.");
        if (closer == c.MemberId) throw new DomainException("Die eigene Übergabe kann nicht selbst abgeschlossen werden. Bitte ein anderes Mitglied des Präsidiums.");
        var added = await NewItemsAsync(c, ct);
        if (added.Count > 0)
            throw new DomainException("Seit dem Start ist Neues dazugekommen: " + string.Join("; ", added.Select(i => i.Title)) + ". Bitte zuerst „Neue Punkte übernehmen“ und die Punkte erledigen.");
        var derived = await DerivedAsync(db, tasks, [c], ct);
        var missing = c.Items.OrderBy(i => i.Sort).Where(i => i.DoneOn is null && !derived.ContainsKey(i.Id) && string.IsNullOrWhiteSpace(i.Note)).ToList();
        if (missing.Count > 0)
            throw new DomainException("Für diese Punkte fehlt noch ein Vermerk, warum sie nicht übergeben werden können: " + string.Join("; ", missing.Select(i => i.Title)) + ".");
        foreach (var i in c.Items.Where(i => i.DoneOn is null && derived.ContainsKey(i.Id)))
        {
            i.DoneOn = derived[i.Id];
            i.DoneBy = "automatisch";
        }
        c.Status = HandoverStatus.Closed;
        c.ClosedOn = Today;
        c.ClosedBy = actor.Name;
        c.ClosedByMemberId = closer;
        return await DescribeAsync(c, ct);
    }, ct);
}
