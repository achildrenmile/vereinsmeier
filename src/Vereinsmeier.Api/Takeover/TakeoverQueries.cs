using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Takeover;

/// <param name="Missing">Rows that were not in the latest file any more.</param>
public sealed record SourceDto(Guid Id, TakeoverSourceKind Kind, string Name, int Rows, int Missing, DateTimeOffset CreatedAt, DateTimeOffset? LastImportAt, string? LastImportBy);

public sealed record OptionDto(string Key, string Label);

/// <param name="DeletesAt">End of the period; null without staging data.</param>
/// <param name="DeletionSoon">The app warns from now on.</param>
public sealed record TakeoverOverview(List<SourceDto> Sources, int Open, int Members, int NotMembers, int Done, int StrongSuggestions, int WeakSuggestions,
    DateTimeOffset? DeletesAt, bool DeletionSoon, int RetentionDays, List<OptionDto> Fields, List<string> MemberTypes, List<OptionDto> FeeCategories, List<decimal> FeeAmounts);

/// <param name="Link">State of the personal link: null, "Sent", "Expired", "Guardian" (waits for the guardian), "ToReview" or "Reviewed".</param>
public sealed record PersonListItem(Guid Id, string Name, string? CallSign, TakeoverStatus Status, List<string> Sources, int Contradictions, List<string> Missing,
    bool HasDuplicates, bool GoneFromSource, string? Link, int? MemberNumber, bool HasApplication, string? LastPayment, bool HasNote);

public sealed record ValueDto(string Value, string Display, List<string> Sources, bool FromMember, bool Gone, bool IsNew, bool Chosen);

/// <param name="Value">Valid value as stored, to edit it.</param>
public sealed record FieldDto(TakeoverField Field, string Label, FieldStatus Status, string? Value, string? Display, bool LeftEmpty, string? ChosenBy, DateTimeOffset? ChosenAt,
    bool Locked, List<ValueDto> Values);

public sealed record EvidenceDto(string Label, string Display, string Source);

public sealed record MergedDto(Guid Id, string Name, List<string> Sources, DateTimeOffset MergedAt, string? Note);

public sealed record LinkDto(string State, string Email, DateTimeOffset SentAt, string SentBy, DateTimeOffset ExpiresAt, DateTimeOffset? CompletedAt, string? GuardianName, List<string> Declarations);

public sealed record ReferenceDto(Guid Id, string Name, string Detail);

public sealed record PersonDto(Guid Id, string Name, TakeoverStatus Status, string? Note, string? DecidedBy, DateTimeOffset? DecidedAt, List<FieldDto> Fields, List<EvidenceDto> Evidence,
    List<MergedDto> Merged, LinkDto? Link, ReferenceDto? Member, ReferenceDto? Application, MemberType MemberType, DateOnly? ExemptionProofUntil,
    Guid? HouseholdPersonId, Guid? HouseholdMemberId, bool IsHouseholdHead);

/// <summary>One side of a possible duplicate.</summary>
public sealed record SideDto(TakeoverTarget Target, Guid Id, string Name, List<string> Sources, List<FieldValueLabel> Values);

public sealed record FieldValueLabel(string Label, string Value);

public sealed record SuggestionDto(MatchStrength Strength, List<string> Reasons, bool Family, SideDto Left, SideDto Right);

public sealed record RejectedDto(Guid PersonId, string PersonName, TakeoverTarget Target, Guid TargetId, string TargetName);

public sealed record DuplicatesDto(List<SuggestionDto> Suggestions, List<RejectedDto> Rejected);

public sealed record TakenOverDto(Guid Id, int? Number, string Name, string Email, DateTimeOffset TakenOverAt, string? TakenOverBy, DateOnly? EntryDate, string? Resolution, LoginState Login);

/// <summary>Read side of the takeover for the Präsidium.</summary>
public sealed class TakeoverQueries(VereinsDb db, IOptions<ClubOptions> options, LoginInvitations logins, TimeProvider clock)
{
    private ClubOptions Club => options.Value;

    private async Task<TakeoverState> StateAsync(CancellationToken ct)
    {
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        return await TakeoverState.LoadAsync(db, Club, ct);
    }

    public async Task<TakeoverOverview> OverviewAsync(CancellationToken ct = default)
    {
        var state = await StateAsync(ct);
        var rows = state.Rows.ToLookup(r => r.SourceId);
        var suggestions = TakeoverMatching.Find(state);
        var deletesAt = TakeoverCleanup.DeletesAt(state.Sources.Values, Club.Takeover);
        var roots = state.Roots.ToList();
        return new(
            state.Sources.Values.OrderBy(s => s.Kind).ThenBy(s => s.CreatedAt).Select(s =>
                new SourceDto(s.Id, s.Kind, s.Name, rows[s.Id].Count(), rows[s.Id].Count(r => r.MissingSince is not null), s.CreatedAt, s.LastImportAt, s.LastImportBy)).ToList(),
            roots.Count(p => p.Status == TakeoverStatus.Open), roots.Count(p => p.Status == TakeoverStatus.Member), roots.Count(p => p.Status == TakeoverStatus.NotMember),
            state.Persons.Values.Count(p => p.Status == TakeoverStatus.Done && p.MergedIntoId is null),
            suggestions.Count(s => s.Strength == MatchStrength.Strong), suggestions.Count(s => s.Strength == MatchStrength.Weak),
            deletesAt, deletesAt is { } d && d.AddDays(-Math.Max(1, Club.Takeover.WarningDays)) <= clock.GetUtcNow(), Math.Max(1, Club.Takeover.RetentionDays),
            Enum.GetValues<TakeoverField>().Select(f => new OptionDto(f.ToString(), TakeoverValues.Label(f))).ToList(),
            Enum.GetNames<MemberType>().ToList(),
            Club.FeeCategories.Select(c => new OptionDto(c.Key, $"{c.Label}, {AdmissionMails.Euro(c.Amount)}")).ToList(),
            Club.FeeCategories.Select(c => c.Amount).Where(a => a > 0).Distinct().Order().ToList());
    }

    public async Task<List<PersonListItem>> PersonsAsync(CancellationToken ct = default)
    {
        var state = await StateAsync(ct);
        var duplicates = TakeoverMatching.Find(state).Where(s => s.Strength == MatchStrength.Strong)
            .SelectMany(s => s.Target == TakeoverTarget.Row ? new[] { s.PersonId, s.TargetId } : [s.PersonId]).ToHashSet();
        return state.Roots.Select(p =>
        {
            var rows = state.RowsOf(p);
            var fields = state.Fields(p);
            return new PersonListItem(p.Id, state.Label(p), fields.Single(f => f.Field == TakeoverField.CallSign).Value, p.Status, SourceNames(state, rows),
                fields.Count(f => f.Status == FieldStatus.Contradiction),
                fields.Where(f => f.Status == FieldStatus.Missing && f.Field is not (TakeoverField.CallSign or TakeoverField.FeeCategory)).Select(f => TakeoverValues.Label(f.Field)).ToList(),
                duplicates.Contains(p.Id), rows.Any(r => r.MissingSince is not null), Link(state, p)?.State, state.MemberOf(p)?.Number, p.ApplicationId is not null,
                LastPayment(state, rows), state.Group(p).Any(x => x.Note is not null));
        }).OrderBy(p => p.Name, StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("de-AT"), true)).ToList();
    }

    private static List<string> SourceNames(TakeoverState state, IEnumerable<TakeoverRow> rows) => rows.Select(r => state.Sources[r.SourceId].Name).Distinct().ToList();

    private string? LastPayment(TakeoverState state, List<TakeoverRow> rows)
    {
        var last = rows.Select(state.Data).Where(d => d.ContainsKey(TakeoverField.LastPaymentOn)).MaxBy(d => d[TakeoverField.LastPaymentOn], StringComparer.Ordinal);
        if (last is null) return null;
        var amount = last.TryGetValue(TakeoverField.LastPaymentAmount, out var a) ? ", " + TakeoverValues.Display(TakeoverField.LastPaymentAmount, a, Club) : "";
        return TakeoverValues.Display(TakeoverField.LastPaymentOn, last[TakeoverField.LastPaymentOn], Club) + amount;
    }

    private LinkDto? Link(TakeoverState state, TakeoverPerson p)
    {
        var i = state.InvitationsOf(p).LastOrDefault(i => i.RevokedAt is null || i.CompletedAt is not null);
        if (i is null) return null;
        var current = i.CompletedAt is not null ? (i.ReviewedAt is null ? "ToReview" : "Reviewed") : i.ExpiresAt <= clock.GetUtcNow() ? "Expired" : i.SubmittedAt is not null ? "Guardian" : "Sent";
        var declarations = System.Text.Json.JsonSerializer.Deserialize<List<GivenDeclaration>>(i.Declarations, TakeoverValues.Json)!;
        return new(current, i.Email, i.SentAt, i.SentBy, i.ExpiresAt, i.CompletedAt, i.GuardianName, declarations.Select(d => d.Text).ToList());
    }

    public async Task<PersonDto?> PersonAsync(Guid id, CancellationToken ct = default)
    {
        var state = await StateAsync(ct);
        if (state.Persons.GetValueOrDefault(id) is not { Status: not TakeoverStatus.Done } found) return null;
        var p = state.Root(found);
        var rows = state.RowsOf(p);
        var member = state.MemberOf(p);
        var application = p.ApplicationId is { } a ? state.Applications.GetValueOrDefault(a) : null;
        return new(p.Id, state.Label(p), p.Status, p.Note, p.DecidedBy, p.DecidedAt,
            state.Fields(p).Select(f => Field(f, member)).ToList(),
            rows.SelectMany(r => TakeoverValues.Evidence.Where(e => state.Data(r).ContainsKey(e))
                .Select(e => new EvidenceDto(TakeoverValues.Label(e), TakeoverValues.Display(e, state.Data(r)[e], Club), state.Sources[r.SourceId].Name))).ToList(),
            state.Group(p).Skip(1).Select(x => new MergedDto(x.Id, state.Label(x), SourceNames(state, state.RowsOf(x)), x.MergedAt ?? default, x.Note)).ToList(),
            Link(state, p),
            p.MemberId is null ? null : member is null ? new(p.MemberId.Value, "Mitglied", "nicht mehr vorhanden") : Reference(member),
            p.ApplicationId is null ? null : application is null ? new(p.ApplicationId.Value, "Antrag", "inzwischen abgeschlossen") : new(application.Id, application.FullName, "offener Antrag"),
            p.MemberType, p.ExemptionProofUntil,
            p.HouseholdPersonId is { } h && state.Persons.GetValueOrDefault(h) is { } head ? state.Root(head).Id : null, p.HouseholdMemberId,
            state.Persons.Values.Any(x => x.HouseholdPersonId is { } o && state.Persons.TryGetValue(o, out var y) && state.Root(y) == p));
    }

    private static ReferenceDto Reference(Member m) => new(m.Id, m.FullName,
        $"{(m.Number is null ? "ohne Nummer" : $"Nr. {m.Number}")}, {m.Status switch { MemberStatus.Active => "aktiv", MemberStatus.Left => "ausgetreten", _ => "Antrag" }}");

    private FieldDto Field(FieldState f, Member? member)
    {
        var chosen = f.Choice is null ? null : TakeoverValues.Key(f.Field, f.Choice.Value);
        var locked = member is not null && (f.Field == TakeoverField.FeeCategory || (f.Field == TakeoverField.EntryDate && member.EntryDate is not null));
        return new(f.Field, TakeoverValues.Label(f.Field), f.Status, f.Value, f.Value is null ? null : TakeoverValues.Display(f.Field, f.Value, Club), f.Choice?.Value == "",
            f.Choice?.By, f.Choice?.At, locked,
            f.Values.GroupBy(v => v.Key).Select(g => new ValueDto(g.First().Value, TakeoverValues.Display(f.Field, g.First().Value, Club), g.Select(v => v.Source).Distinct().ToList(),
                g.Any(v => v.Source == TakeoverState.MemberSource), g.All(v => v.RowMissing), g.Any(v => v.IsNew), g.Key == chosen)).ToList());
    }

    public async Task<DuplicatesDto> DuplicatesAsync(CancellationToken ct = default)
    {
        var state = await StateAsync(ct);
        var sides = new Dictionary<(TakeoverTarget, Guid), SideDto>();
        SideDto Side(TakeoverTarget target, Guid id) => sides.TryGetValue((target, id), out var s) ? s : sides[(target, id)] = target switch
        {
            TakeoverTarget.Row => Staged(state, state.Persons[id]),
            TakeoverTarget.Member => Existing(target, id, state.Members[id].FullName, Reference(state.Members[id]).Detail, state.Members[id].Email, state.Members[id].Phone,
                state.Members[id].CallSign, state.Members[id].BirthDate, state.Members[id].Street, state.Members[id].PostalCode, state.Members[id].City),
            _ => Existing(target, id, state.Applications[id].FullName, "offener Antrag", state.Applications[id].Email, state.Applications[id].Phone,
                state.Applications[id].CallSign, state.Applications[id].BirthDate, state.Applications[id].Street, state.Applications[id].PostalCode, state.Applications[id].City),
        };
        var suggestions = TakeoverMatching.Find(state)
            .Select(s => new SuggestionDto(s.Strength, s.Reasons.ToList(), s.Family, Side(TakeoverTarget.Row, s.PersonId), Side(s.Target, s.TargetId))).ToList();

        var rows = state.Rows.ToDictionary(r => r.Id);
        var rejected = new Dictionary<(Guid, TakeoverTarget, Guid), RejectedDto>();
        foreach (var r in state.Rejections)
        {
            var left = state.Root(state.Persons[rows[r.RowId].PersonId]);
            if (left.Status == TakeoverStatus.Done) continue;
            var (id, name) = r.Target switch
            {
                TakeoverTarget.Member => (r.TargetId, state.Members.GetValueOrDefault(r.TargetId)?.FullName),
                TakeoverTarget.Application => (r.TargetId, state.Applications.GetValueOrDefault(r.TargetId)?.FullName),
                _ => rows.TryGetValue(r.TargetId, out var row) && state.Root(state.Persons[row.PersonId]) is { Status: not TakeoverStatus.Done } other ? (other.Id, state.Label(other)) : (Guid.Empty, null),
            };
            if (name is null || id == left.Id) continue;
            if (r.Target == TakeoverTarget.Row && rejected.ContainsKey((id, r.Target, left.Id))) continue;
            rejected[(left.Id, r.Target, id)] = new(left.Id, state.Label(left), r.Target, id, name);
        }
        return new(suggestions, rejected.Values.OrderBy(r => r.PersonName).ToList());
    }

    private SideDto Staged(TakeoverState state, TakeoverPerson p)
    {
        var rows = state.RowsOf(p);
        var values = new List<FieldValueLabel>();
        foreach (var f in TakeoverValues.Decided.Where(f => f is not (TakeoverField.FirstName or TakeoverField.LastName or TakeoverField.FeeCategory or TakeoverField.EntryDate)).Append(TakeoverField.DisplayName).Append(TakeoverField.Username))
            foreach (var v in rows.Select(r => TakeoverValues.Get(state.Data(r), f)).OfType<string>().DistinctBy(v => TakeoverValues.Key(f, v)))
                values.Add(new(TakeoverValues.Label(f), TakeoverValues.Display(f, v, Club)));
        return new(TakeoverTarget.Row, p.Id, state.Label(p), SourceNames(state, rows), values);
    }

    private SideDto Existing(TakeoverTarget target, Guid id, string name, string detail, string? email, string? phone, string? callSign, DateOnly? birthDate, string? street, string? postalCode, string? city)
    {
        var values = new List<FieldValueLabel>();
        void Add(TakeoverField f, string? v)
        {
            if (!string.IsNullOrWhiteSpace(v)) values.Add(new(TakeoverValues.Label(f), TakeoverValues.Display(f, v, Club)));
        }
        Add(TakeoverField.Email, email);
        Add(TakeoverField.Phone, phone);
        Add(TakeoverField.CallSign, callSign);
        Add(TakeoverField.BirthDate, birthDate?.ToString("yyyy-MM-dd"));
        Add(TakeoverField.Address, TakeoverValues.Address(street, postalCode, city));
        return new(target, id, name, [detail], values);
    }

    /// <summary>Members created by a takeover. Inviting them to the login is a separate step by a person.</summary>
    public async Task<List<TakenOverDto>> TakenOverAsync(CancellationToken ct = default)
    {
        var members = await db.Members.AsNoTracking().Where(m => m.TakenOverAt != null && m.Status == MemberStatus.Active)
            .OrderByDescending(m => m.TakenOverAt).ThenBy(m => m.Number).ToListAsync(ct);
        var states = await logins.StatesAsync(members.Select(m => m.Id).ToList(), ct);
        var ids = members.Select(m => m.TakeoverResolutionId).OfType<Guid>().Distinct().ToList();
        var resolutions = await db.Resolutions.AsNoTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        return members.Select(m => new TakenOverDto(m.Id, m.Number, m.FullName, m.Email, m.TakenOverAt!.Value, m.TakenOverBy, m.EntryDate,
            m.TakeoverResolutionId is { } r && resolutions.TryGetValue(r, out var found) ? found.Label : null, states[m.Id])).ToList();
    }
}
