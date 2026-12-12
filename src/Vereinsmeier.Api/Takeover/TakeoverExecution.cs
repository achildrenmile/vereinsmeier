using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Takeover;

/// <param name="PersonIds">Null: everybody decided as a member, also those with open problems.</param>
/// <param name="Stamp">From the preview; the takeover is refused when anything changed since.</param>
public sealed record TakeoverInput(List<Guid>? PersonIds, Guid? ResolutionId, string? Stamp = null);

public sealed record FieldChange(string Label, string? From, string To);

/// <param name="Action">"Create": a new member; "Update": the linked member gets the changes.</param>
/// <param name="Problems">Must be solved first.</param>
/// <param name="Hints">Does not stop the takeover.</param>
/// <param name="Fee">What the next fee run will do with this person.</param>
public sealed record TakeoverItem(Guid PersonId, string Name, string Action, int? MemberNumber, MemberType? MemberType, string EntryDate, string? Household,
    IReadOnlyList<FieldChange> Changes, string Fee, IReadOnlyList<string> Problems, IReadOnlyList<string> Hints);

/// <param name="NotMembers">Persons decided as "not a member" whose data is deleted with this takeover.</param>
/// <param name="DeletesEverything">Nobody else is left, so the whole staging area is deleted.</param>
public sealed record TakeoverPreview(IReadOnlyList<TakeoverItem> Items, int NotMembers, bool DeletesEverything, string Stamp);

public sealed record TakeoverResult(int Created, int Updated, int Deleted, bool DeletedEverything);

/// <summary>UC-T-04: turns clarified persons into members. Creates no claims and sends no mails.</summary>
public sealed class TakeoverExecution(VereinsDb db, IOptions<ClubOptions> options, ICurrentActor actor, TimeProvider clock)
{
    private ClubOptions Club => options.Value;
    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    /// <summary>The resolution of this request, once it was checked.</summary>
    private Resolution? resolution;

    private sealed record Planned(TakeoverPerson Person, Dictionary<TakeoverField, FieldState> Fields, Member? Existing, TakeoverItem Item);

    private sealed record Plan(List<Planned> Persons, List<TakeoverPerson> NotMembers, TakeoverPreview Preview);

    public async Task<TakeoverPreview> PreviewAsync(TakeoverInput input, CancellationToken ct = default)
    {
        var state = await TakeoverState.LoadAsync(db, Club, ct);
        await RequireResolutionAsync(state, input.ResolutionId, ct);
        return BuildPlan(state, input).Preview;
    }

    public async Task<TakeoverResult> ExecuteAsync(TakeoverInput input, CancellationToken ct = default)
    {
        try
        {
            return await TakeoverModel.LockedAsync(db, async () =>
            {
                // Before reading the members, so that no admission happens in between.
                var number = await MemberNumbers.NextAsync(db, ct);
                var state = await TakeoverState.LoadAsync(db, Club, ct);
                await RequireResolutionAsync(state, input.ResolutionId, ct);
                var plan = BuildPlan(state, input);
                if (plan.Persons.Count == 0) throw new DomainException("Es ist niemand zur Übernahme ausgewählt.");
                if (plan.Persons.FirstOrDefault(p => p.Item.Problems.Count > 0) is { } blocked)
                    throw new DomainException($"{blocked.Item.Name}: {blocked.Item.Problems[0]}");
                if (input.Stamp != plan.Preview.Stamp) throw new DomainException("Seit der Vorschau hat sich etwas geändert. Bitte prüfe die neue Vorschau.");
                return await ApplyAsync(state, plan, input.ResolutionId, number, ct);
            }, ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new DomainException("Die Mitglieder wurden gerade von jemand anderem geändert. Bitte versuche es noch einmal.");
        }
    }

    private async Task<TakeoverResult> ApplyAsync(TakeoverState state, Plan plan, Guid? resolutionId, int number, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var memberIds = new Dictionary<Guid, Guid>();
        var created = new List<(Planned Planned, Member Member)>();
        foreach (var p in plan.Persons.OrderBy(p => Value(p, TakeoverField.EntryDate) ?? "9999").ThenBy(p => p.Item.Name, StringComparer.Ordinal))
        {
            var m = p.Existing;
            if (m is null)
            {
                m = new Member
                {
                    Number = number++, Status = MemberStatus.Active, Type = p.Person.MemberType, ExemptionProofUntil = p.Person.ExemptionProofUntil,
                    FeeCategory = Category(state, p.Person).Key, TakenOverAt = now, TakenOverBy = actor.Name, TakeoverResolutionId = resolutionId,
                };
                created.Add((p, m));
                db.Members.Add(m);
            }
            Apply(m, p.Fields);
            memberIds[p.Person.Id] = m.Id;
        }
        foreach (var (p, m) in created) m.HouseholdHeadId = HeadMemberId(state, p.Person, memberIds);
        foreach (var p in plan.Persons) AddDeclarations(state, p.Person, memberIds[p.Person.Id], p.Existing);
        foreach (var p in plan.Persons) await TakeoverCleanup.FinishAsync(db, state, p.Person, memberIds[p.Person.Id], ct);
        foreach (var p in plan.NotMembers) await TakeoverCleanup.FinishAsync(db, state, p, null, ct);
        if (plan.Preview.DeletesEverything)
        {
            // Saved first: the rows are deleted as they are stored now.
            await db.SaveChangesAsync(ct);
            await TakeoverCleanup.DeleteAllAsync(db, ct);
        }
        return new(created.Count, plan.Persons.Count - created.Count, plan.NotMembers.Count, plan.Preview.DeletesEverything);
    }

    private static string? Value(Planned p, TakeoverField f) => p.Fields[f].Value;

    /// <summary>Copies the valid values. An empty field never deletes a value of an existing member, unless a person chose "empty".</summary>
    private static void Apply(Member m, Dictionary<TakeoverField, FieldState> fields)
    {
        void Set(TakeoverField f, Action<string?> set)
        {
            if (fields[f].Value is not null || fields[f].Choice is not null) set(fields[f].Value);
        }
        Set(TakeoverField.FirstName, v => m.FirstName = v!);
        Set(TakeoverField.LastName, v => m.LastName = v!);
        Set(TakeoverField.Email, v => m.Email = v ?? "");
        Set(TakeoverField.Phone, v => m.Phone = v);
        Set(TakeoverField.CallSign, v => m.CallSign = v);
        Set(TakeoverField.BirthDate, v => m.BirthDate = TakeoverValues.StoredDate(v));
        Set(TakeoverField.Address, v => (m.Street, m.PostalCode, m.City) = TakeoverValues.AddressParts(v));
        // The date an existing member already has is never changed.
        if (m.EntryDate is null) Set(TakeoverField.EntryDate, v => m.EntryDate = TakeoverValues.StoredDate(v));
    }

    private void AddDeclarations(TakeoverState state, TakeoverPerson p, Guid memberId, Member? existing)
    {
        if (state.InvitationsOf(p).LastOrDefault(i => i.CompletedAt is not null) is not { } i) return;
        foreach (var d in System.Text.Json.JsonSerializer.Deserialize<List<GivenDeclaration>>(i.Declarations, TakeoverValues.Json)!)
        {
            db.Declarations.Add(new() { MemberId = memberId, Kind = d.Kind, Text = d.Text, TextVersion = d.TextVersion, GivenAt = d.GivenAt });
            var member = existing ?? db.Members.Local.Single(m => m.Id == memberId);
            if (d.Kind == DeclarationKind.Privacy) member.PrivacyConsentAt = d.GivenAt;
        }
    }

    private Guid? HeadMemberId(TakeoverState state, TakeoverPerson p, Dictionary<Guid, Guid> created)
    {
        if (p.HouseholdMemberId is { } id) return id;
        if (p.HouseholdPersonId is not { } headId || state.Persons.GetValueOrDefault(headId) is not { } head) return null;
        head = state.Root(head);
        return created.TryGetValue(head.Id, out var memberId) ? memberId : head.MemberId;
    }

    /// <summary>
    /// The resolution confirms the cleaned list, so it cannot be older than the list. It keeps its own real date; the
    /// takeover is recorded with the current time.
    /// </summary>
    private async Task RequireResolutionAsync(TakeoverState state, Guid? id, CancellationToken ct)
    {
        if (id is null) return;
        var r = await db.Resolutions.FindAsync([id.Value], ct);
        // Which body has to decide about a member type is checked per person.
        MemberLifecycleRules.RequireAdoptedResolution(r, r?.Body ?? ResolutionBody.Praesidium, "Die Übernahme");
        resolution = r;
        var start = state.Sources.Values.Select(s => (DateTimeOffset?)s.CreatedAt).Min();
        if (start is { } s && r!.Date < DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s, clock.LocalTimeZone).DateTime))
            throw new DomainException("Der Beschluss ist älter als diese Liste. Nötig ist ein Beschluss über die bereinigte Liste.");
        if (r!.Date > Today) throw new DomainException("Das Datum des Beschlusses liegt in der Zukunft.");
    }

    private Plan BuildPlan(TakeoverState state, TakeoverInput input)
    {
        var suggestions = TakeoverMatching.Find(state);
        var chosen = state.Roots.Where(p => p.Status == TakeoverStatus.Member).ToList();
        if (input.PersonIds is { } ids)
        {
            chosen = ids.Distinct().Select(state.RequireRoot).ToList();
            if (chosen.FirstOrDefault(p => p.Status != TakeoverStatus.Member) is { } undecided)
                throw new DomainException($"{state.Label(undecided)} ist nicht als Mitglied entschieden.");
        }

        var planned = chosen.Select(p => Describe(state, p, suggestions, chosen)).OrderBy(p => p.Item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var notMembers = state.Roots.Where(p => p.Status == TakeoverStatus.NotMember).ToList();
        var everything = state.Roots.All(p => p.Status == TakeoverStatus.NotMember || chosen.Contains(p));
        var items = planned.Select(p => p.Item).ToList();
        var stamp = TakeoverValues.Hash(System.Text.Json.JsonSerializer.Serialize(new
        {
            items, values = planned.Select(p => p.Fields.Values.Select(f => f.Value)), input.ResolutionId,
            notMembers = notMembers.Select(p => p.Id).Order(), everything,
        }, TakeoverValues.Json));
        return new(planned, notMembers, new(items, notMembers.Count, everything, stamp));
    }

    private FeeCategoryOption Category(TakeoverState state, TakeoverPerson p)
    {
        // One family fee for the household: everybody has the category of the head.
        if (p.HouseholdMemberId is { } memberId && state.Members.GetValueOrDefault(memberId) is { } m) return ByKey(m.FeeCategory);
        if (p.HouseholdPersonId is { } headId && state.Persons.GetValueOrDefault(headId) is { } head && state.Root(head) is var root && root != p)
            return root.MemberId is { } id && state.Members.GetValueOrDefault(id) is { } hm ? ByKey(hm.FeeCategory) : ByKey(state.Field(root, TakeoverField.FeeCategory).Value);
        return ByKey(state.Field(p, TakeoverField.FeeCategory).Value);

        FeeCategoryOption ByKey(string? key) => Club.FeeCategories.FirstOrDefault(c => c.Key == key) ?? TakeoverClarification.DefaultCategory(Club);
    }

    private static MemberType? HeadType(TakeoverState state, TakeoverPerson p)
    {
        if (p.HouseholdMemberId is { } memberId) return state.Members.GetValueOrDefault(memberId)?.Type;
        if (p.HouseholdPersonId is not { } headId || state.Persons.GetValueOrDefault(headId) is not { } h) return null;
        var head = state.Root(h);
        return head.MemberId is { } id ? state.Members.GetValueOrDefault(id)?.Type : head.MemberType;
    }

    private static bool HeadIsMember(TakeoverState state, TakeoverPerson p) => p.HouseholdMemberId is not null
        || (p.HouseholdPersonId is { } id && state.Persons.TryGetValue(id, out var head) && state.Root(head).MemberId is not null);

    private Planned Describe(TakeoverState state, TakeoverPerson p, List<Suggestion> suggestions, List<TakeoverPerson> chosen)
    {
        var fields = state.Fields(p).ToDictionary(f => f.Field);
        var existing = state.MemberOf(p);
        string? Show(TakeoverField f, string? v) => v is null ? null : TakeoverValues.Display(f, v, Club);

        var changes = new List<FieldChange>();
        foreach (var f in TakeoverValues.Decided)
        {
            if (existing is null)
            {
                if (f is not (TakeoverField.EntryDate or TakeoverField.FeeCategory) && fields[f].Value is { } v) changes.Add(new(TakeoverValues.Label(f), null, Show(f, v)!));
                continue;
            }
            if (fields[f].Value is null && fields[f].Choice is null) continue;
            var before = fields[f].Values.FirstOrDefault(v => v.Source == TakeoverState.MemberSource)?.Value;
            if ((before is null ? null : TakeoverValues.Key(f, before)) != (fields[f].Value is { } after ? TakeoverValues.Key(f, after) : null))
                changes.Add(new(TakeoverValues.Label(f), Show(f, before), Show(f, fields[f].Value) ?? "leer"));
        }

        // The household of an existing member does not change.
        var head = existing is not null ? null
            : p.HouseholdMemberId is { } hm ? state.Members.GetValueOrDefault(hm)?.FullName
            : p.HouseholdPersonId is { } hp && state.Persons.GetValueOrDefault(hp) is { } h
                ? state.Root(h) is var root && root.MemberId is { } rm ? state.Members.GetValueOrDefault(rm)?.FullName : state.Label(root)
            : null;
        var item = new TakeoverItem(p.Id, state.Label(p), existing is null ? "Create" : "Update", existing?.Number, existing is null ? p.MemberType : existing.Type,
            Show(TakeoverField.EntryDate, fields[TakeoverField.EntryDate].Value) ?? "unbekannt", head, changes, Fee(state, p, fields, existing),
            Problems(state, p, suggestions, chosen), Hints(state, p, fields, suggestions, existing));
        return new(p, fields, existing, item);
    }

    /// <summary>Uses the rules of the fee run itself, with a member record that is not stored.</summary>
    private string Fee(TakeoverState state, TakeoverPerson p, Dictionary<TakeoverField, FieldState> fields, Member? existing)
    {
        if (existing is not null) return "Beiträge bleiben, wie sie beim Mitglied schon eingestellt sind.";
        if (!Club.PaysFee(p.MemberType)) return $"{MemberTypes.PluralLabel(p.MemberType)} zahlen keinen Beitrag. Der nächste Beitragslauf schreibt nichts vor.";
        if (p.HouseholdPersonId is not null || p.HouseholdMemberId is not null)
            return "Kein eigener Beitrag: Der nächste Beitragslauf schreibt ihn dem Hauptmitglied des Haushalts vor.";
        var draft = new Member
        {
            Number = 1, Status = MemberStatus.Active, Type = p.MemberType, FeeCategory = Category(state, p).Key,
            BirthDate = TakeoverValues.StoredDate(fields[TakeoverField.BirthDate].Value), ExemptionProofUntil = p.ExemptionProofUntil,
        };
        if (!FeeRules.IsBillable(draft)) return "Der nächste Beitragslauf schreibt dieser Person nichts vor.";
        var effective = FeeRules.EffectiveCategory(draft, Today, Club);
        var fallback = effective.Key == draft.FeeCategory ? ""
            : $" Die Kategorie „{Category(state, p).Label}“ gilt nicht, weil {(Category(state, p).RequiresProof ? "ein gültiger Nachweis fehlt" : "das Alter nicht passt oder das Geburtsdatum fehlt")}.";
        return effective.Amount == 0 ? $"Der nächste Beitragslauf schreibt nichts vor (Kategorie „{effective.Label}“).{fallback}"
            : $"Der nächste Beitragslauf schreibt {AdmissionMails.Euro(effective.Amount)} vor (Kategorie „{effective.Label}“), auch wenn für dieses Jahr schon außerhalb der App bezahlt wurde.{fallback}";
    }

    private List<string> Problems(TakeoverState state, TakeoverPerson p, List<Suggestion> suggestions, List<TakeoverPerson> chosen)
    {
        var fields = state.Fields(p);
        var problems = new List<string>();
        foreach (var f in fields)
            if (f.Status == FieldStatus.Contradiction) problems.Add($"{TakeoverValues.Label(f.Field)}: widersprüchliche Angaben, bitte wählen.");
            else if (f.Value is null && f.Field is TakeoverField.FirstName or TakeoverField.LastName) problems.Add($"{TakeoverValues.Label(f.Field)} fehlt.");
        if (fields.Single(f => f.Field == TakeoverField.Phone).Value is { } phone && (phone.Length > 40 || !phone.All(c => char.IsAsciiDigit(c) || "+ /-().".Contains(c))))
            problems.Add("Die Telefonnummer ist ungültig.");
        if (TakeoverValues.StoredDate(fields.Single(f => f.Field == TakeoverField.EntryDate).Value) is { } entry
            && TakeoverValues.StoredDate(fields.Single(f => f.Field == TakeoverField.BirthDate).Value) is { } birth && entry < birth)
            problems.Add("Das Eintrittsdatum liegt vor dem Geburtsdatum.");
        if (state.InvitationsOf(p).Any(i => i is { CompletedAt: not null, ReviewedAt: null })) problems.Add("Die Person hat Angaben geschickt, die noch niemand geprüft hat.");
        if (p.ApplicationId is { } applicationId && state.Applications.ContainsKey(applicationId))
            problems.Add("Für diese Person läuft ein Antrag auf Mitgliedschaft. Er wird unter „Anträge“ entschieden.");
        foreach (var s in suggestions.Where(s => s.Strength == MatchStrength.Strong && (s.PersonId == p.Id || (s.Target == TakeoverTarget.Row && s.TargetId == p.Id))))
        {
            var name = s.Target switch
            {
                TakeoverTarget.Member => "dem Mitglied " + state.Members[s.TargetId].FullName,
                TakeoverTarget.Application => "dem Antrag von " + state.Applications[s.TargetId].FullName,
                _ => state.Label(state.Persons[s.PersonId == p.Id ? s.TargetId : s.PersonId]),
            };
            problems.Add($"Mögliche Dublette mit {name}: bitte zuerst entscheiden.");
        }

        if (p.MemberId is { } memberId)
        {
            problems.AddRange(state.Members.GetValueOrDefault(memberId)?.Status switch
            {
                MemberStatus.Active => [],
                MemberStatus.Left => ["Das verknüpfte Mitglied ist ausgetreten. Ein Wiedereintritt läuft über einen neuen Antrag."],
                MemberStatus.Applied => ["Das verknüpfte Mitglied ist ein alter, noch offener Antrag. Er wird unter „Mitglieder“ entschieden."],
                _ => new[] { "Das verknüpfte Mitglied gibt es nicht mehr. Bitte löse die Verknüpfung." },
            });
            return problems;
        }
        // The same body decides as for a change from supporting member to this type (UC-M-11).
        if (p.MemberType != MemberType.Supporting && MemberTypes.DecidedBy(Club, MemberType.Supporting, p.MemberType) is var body && resolution?.Body != body)
            problems.Add($"Die Art „{MemberTypes.Label(p.MemberType)}“ braucht einen angenommenen Beschluss über die Liste. Zuständig: {MemberTypes.BodyLabel(body)}.");
        if (Club.PaysFee(p.MemberType) && HeadType(state, p) is { } headType && !Club.PaysFee(headType))
            problems.Add($"Das Hauptmitglied des Haushalts ist {MemberTypes.Label(headType)} und zahlt keinen Beitrag. Bitte wähle eine andere Person, die zahlt.");
        if (p.HouseholdMemberId is { } headMember && (state.Members.GetValueOrDefault(headMember) is not { Status: MemberStatus.Active } m || m.HouseholdHeadId is not null))
            problems.Add("Das Hauptmitglied des Haushalts ist kein aktives Mitglied mehr.");
        if (p.HouseholdPersonId is { } headId)
        {
            var head = state.Persons.TryGetValue(headId, out var h) ? state.Root(h) : null;
            if (head is null || head == p) problems.Add("Das Hauptmitglied des Haushalts fehlt.");
            else if (head.HouseholdPersonId is not null || head.HouseholdMemberId is not null) problems.Add("Das Hauptmitglied gehört selbst zu einem anderen Haushalt.");
            else if (head.Status == TakeoverStatus.Done)
            {
                if (head.MemberId is not { } id || state.Members.GetValueOrDefault(id)?.Status != MemberStatus.Active) problems.Add("Das Hauptmitglied des Haushalts ist kein Mitglied.");
            }
            else if (!chosen.Contains(head)) problems.Add($"Das Hauptmitglied {state.Label(head)} muss vorher oder gleichzeitig übernommen werden.");
            // Otherwise the whole household waits for the head.
            else if (head.MemberId is not { } existingHead) { }
            else if (state.Members.GetValueOrDefault(existingHead) is { HouseholdHeadId: not null }) problems.Add("Das Hauptmitglied gehört selbst zu einem anderen Haushalt.");
        }
        return problems;
    }

    private List<string> Hints(TakeoverState state, TakeoverPerson p, Dictionary<TakeoverField, FieldState> fields, List<Suggestion> suggestions, Member? existing)
    {
        var hints = new List<string>();
        var missing = new[] { TakeoverField.Email, TakeoverField.BirthDate, TakeoverField.Address }.Where(f => fields[f].Value is null).Select(TakeoverValues.Label).ToList();
        if (missing.Count > 0) hints.Add($"Fehlt: {string.Join(", ", missing)}.");
        if (fields[TakeoverField.EntryDate].Value is null) hints.Add("Das Eintrittsdatum wird als „unbekannt“ gespeichert.");
        if (existing is null && state.InvitationsOf(p).All(i => i.CompletedAt is null)) hints.Add("Keine Zustimmung zu Statuten und Datenschutzinformation erfasst.");
        if (state.InvitationsOf(p).Any(i => i.IsOpen(clock.GetUtcNow()))) hints.Add("Der persönliche Link ist noch offen und wird mit der Übernahme ungültig.");
        if (suggestions.Any(s => s.Strength == MatchStrength.Weak && (s.PersonId == p.Id || s.TargetId == p.Id))) hints.Add("Es gibt jemanden mit ähnlichem Namen (siehe Dubletten).");
        if (existing is null && state.Persons.Values.Any(x => x.HouseholdPersonId is { } h && state.Persons.TryGetValue(h, out var head) && state.Root(head) == p)
            && Category(state, p).Key != ApplicationRules.FamilyCategory)
            hints.Add("Andere Personen im Haushalt hängen an diesem Hauptmitglied, aber die Kategorie ist nicht die Familienkategorie.");
        if (existing is null && Club.PaysFee(p.MemberType) && HeadIsMember(state, p) && Category(state, p).Key != ApplicationRules.FamilyCategory)
            hints.Add("Das Hauptmitglied des Haushalts hat nicht die Familienkategorie. Die Übernahme ändert dessen Beitrag nicht.");
        return hints;
    }
}
