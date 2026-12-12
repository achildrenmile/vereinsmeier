using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Takeover;

/// <summary>A value chosen by a person; empty: "leave this field empty".</summary>
/// <param name="Seen">Keys of the values that were known then. A value that comes later is shown as a new contradiction.</param>
public sealed record FieldChoice(string Value, DateTimeOffset At, string By, List<string> Seen);

public enum FieldStatus { Missing, Single, Chosen, Contradiction }

/// <param name="RowMissing">The row is not in the latest file of its source any more.</param>
/// <param name="IsNew">Appeared after the choice and differs from it.</param>
public sealed record FieldValue(string Value, string Key, string Source, TakeoverSourceKind? Kind, bool RowMissing, bool IsNew);

/// <param name="Value">The valid value; null: none, or still to be decided.</param>
public sealed record FieldState(TakeoverField Field, FieldStatus Status, string? Value, FieldChoice? Choice, IReadOnlyList<FieldValue> Values);

/// <summary>A declaration given through the personal link.</summary>
/// <param name="PrivacyInformationNumber">The published privacy information that was shown (UC-P-05); null: none.</param>
public sealed record GivenDeclaration(DeclarationKind Kind, string Text, string TextVersion, DateTimeOffset GivenAt, int? PrivacyInformationNumber = null);

/// <summary>
/// The whole staging area in memory (a few thousand rows at most). Merged persons form a group under one root; everything
/// about a person is computed from the group, so undoing a merge restores the earlier state.
/// </summary>
public sealed class TakeoverState
{
    public const string MemberSource = "Mitgliederdaten in der App";
    public const string CompletionSource = "Angaben der Person";

    public ClubOptions Club { get; private init; } = new();
    public Dictionary<Guid, TakeoverSource> Sources { get; private init; } = [];
    public Dictionary<Guid, TakeoverPerson> Persons { get; private init; } = [];
    public List<TakeoverRow> Rows { get; private init; } = [];
    public List<TakeoverRejection> Rejections { get; private init; } = [];
    public List<TakeoverInvitation> Invitations { get; private init; } = [];
    /// <summary>Members who may be the same person as somebody staged; not anonymised, not rejected.</summary>
    public Dictionary<Guid, Member> Members { get; private init; } = [];
    /// <summary>Applications that are not finished yet.</summary>
    public Dictionary<Guid, MembershipApplication> Applications { get; private init; } = [];

    private readonly Dictionary<Guid, Dictionary<TakeoverField, string>> data = [];
    private ILookup<Guid, TakeoverPerson>? children;
    private ILookup<Guid, TakeoverRow>? rowsByPerson;

    public static async Task<TakeoverState> LoadAsync(VereinsDb db, ClubOptions club, CancellationToken ct) => new()
    {
        Club = club,
        Sources = await db.TakeoverSources.ToDictionaryAsync(s => s.Id, ct),
        Persons = await db.TakeoverPersons.ToDictionaryAsync(p => p.Id, ct),
        Rows = await db.TakeoverRows.ToListAsync(ct),
        Rejections = await db.TakeoverRejections.ToListAsync(ct),
        Invitations = await db.TakeoverInvitations.ToListAsync(ct),
        Members = await db.Members.Where(m => m.AnonymisedAt == null && m.Status != MemberStatus.Rejected).ToDictionaryAsync(m => m.Id, ct),
        Applications = await db.MembershipApplications.AsNoTracking()
            .Where(a => a.Status == ApplicationStatus.Applied || a.Status == ApplicationStatus.Accepted).ToDictionaryAsync(a => a.Id, ct),
    };

    /// <summary>Call after changing <see cref="TakeoverPerson.MergedIntoId"/>.</summary>
    public void GroupsChanged() => children = null;

    public TakeoverPerson Root(TakeoverPerson p)
    {
        while (p.MergedIntoId is { } id && Persons.TryGetValue(id, out var next)) p = next;
        return p;
    }

    /// <summary>The person itself if it is nobody's duplicate. Throws for merged, finished or unknown persons.</summary>
    public TakeoverPerson RequireRoot(Guid id)
    {
        var p = Persons.GetValueOrDefault(id) ?? throw new DomainException("Person nicht gefunden.");
        if (p.Status == TakeoverStatus.Done) throw new DomainException("Diese Person ist bereits abgeschlossen.");
        return p.MergedIntoId is null ? p : throw new DomainException("Diese Person wurde zusammengeführt. Bitte lade die Seite neu.");
    }

    /// <summary>Everybody who still needs work, one entry per group.</summary>
    public IEnumerable<TakeoverPerson> Roots => Persons.Values.Where(p => p.MergedIntoId is null && p.Status != TakeoverStatus.Done);

    /// <summary>The root first, then everything merged into it, directly or indirectly.</summary>
    public List<TakeoverPerson> Group(TakeoverPerson root)
    {
        children ??= Persons.Values.Where(p => p.MergedIntoId is not null).ToLookup(p => p.MergedIntoId!.Value);
        var result = new List<TakeoverPerson> { root };
        for (var i = 0; i < result.Count; i++) result.AddRange(children[result[i].Id].OrderBy(p => p.MergedAt));
        return result;
    }

    public List<TakeoverRow> RowsOf(TakeoverPerson root)
    {
        rowsByPerson ??= Rows.ToLookup(r => r.PersonId);
        return Group(root).SelectMany(p => rowsByPerson[p.Id]).OrderBy(r => Sources[r.SourceId].Kind).ThenBy(r => Sources[r.SourceId].CreatedAt).ThenBy(r => r.Id).ToList();
    }

    public Dictionary<TakeoverField, string> Data(TakeoverRow row) =>
        data.TryGetValue(row.Id, out var d) ? d : data[row.Id] = TakeoverValues.Read(row.Data);

    public List<TakeoverInvitation> InvitationsOf(TakeoverPerson root)
    {
        var ids = Group(root).Select(p => p.Id).ToHashSet();
        return Invitations.Where(i => ids.Contains(i.PersonId)).OrderBy(i => i.SentAt).ToList();
    }

    public Member? MemberOf(TakeoverPerson root) => root.MemberId is { } id ? Members.GetValueOrDefault(id) : null;

    public static Dictionary<TakeoverField, FieldChoice> Choices(TakeoverPerson p) =>
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<TakeoverField, FieldChoice>>(p.Choices, TakeoverValues.Json) ?? [];

    public static void SetChoices(TakeoverPerson p, Dictionary<TakeoverField, FieldChoice> choices) =>
        p.Choices = System.Text.Json.JsonSerializer.Serialize(choices.OrderBy(c => c.Key).ToDictionary(c => c.Key, c => c.Value), TakeoverValues.Json);

    public List<FieldState> Fields(TakeoverPerson root)
    {
        var rows = RowsOf(root);
        return TakeoverValues.Decided.Select(f => Field(root, rows, f)).ToList();
    }

    public FieldState Field(TakeoverPerson root, TakeoverField field) => Field(root, RowsOf(root), field);

    private FieldState Field(TakeoverPerson root, List<TakeoverRow> rows, TakeoverField field)
    {
        var values = rows.Select(r => (Row: r, Value: TakeoverValues.Get(Data(r), field))).Where(x => x.Value is not null)
            .Select(x => new FieldValue(x.Value!, TakeoverValues.Key(field, x.Value!), Sources[x.Row.SourceId].Name, Sources[x.Row.SourceId].Kind, x.Row.MissingSince is not null, false)).ToList();

        if (MemberOf(root) is { } member && MemberValue(member, field) is { } current)
        {
            values.Insert(0, new(current, TakeoverValues.Key(field, current), MemberSource, null, false, false));
            // Entry date and fee category of an existing member are not changed by a takeover.
            if (field is TakeoverField.EntryDate or TakeoverField.FeeCategory) return new(field, FieldStatus.Single, current, null, values);
        }

        var keys = values.Select(v => v.Key).Distinct().ToList();
        var distinct = keys.Where(k => !keys.Any(o => TakeoverValues.IsPartOf(field, k, o))).ToList();

        var (choice, differing) = ChoiceOf(root, field);
        if (choice is not null)
        {
            var chosen = TakeoverValues.Key(field, choice.Value);
            values = values.Select(v => v with { IsNew = v.Key != chosen && !choice.Seen.Contains(v.Key) && !TakeoverValues.IsPartOf(field, v.Key, chosen) }).ToList();
            return new(field, values.Any(v => v.IsNew) ? FieldStatus.Contradiction : FieldStatus.Chosen, choice.Value == "" ? null : choice.Value, choice, values);
        }
        if (differing) return new(field, FieldStatus.Contradiction, null, null, values);
        return distinct.Count switch
        {
            0 => new(field, FieldStatus.Missing, null, null, values),
            1 => new(field, FieldStatus.Single, values.First(v => v.Key == distinct[0]).Value, null, values),
            _ => new(field, FieldStatus.Contradiction, null, null, values),
        };
    }

    /// <summary>
    /// The choice of the group. One made on the root after the last merge counts. Otherwise the choices of the merged
    /// persons count as long as they agree; if not, somebody has to choose again.
    /// </summary>
    private (FieldChoice? Choice, bool Differing) ChoiceOf(TakeoverPerson root, TakeoverField field)
    {
        var group = Group(root);
        var own = Choices(root).GetValueOrDefault(field);
        if (group.Count == 1) return (own, false);
        var lastMerge = group.Skip(1).Max(p => p.MergedAt);
        if (own is not null && own.At >= lastMerge) return (own, false);
        var all = group.Select(p => Choices(p).GetValueOrDefault(field)).OfType<FieldChoice>().ToList();
        if (all.Count == 0) return (null, false);
        if (all.Select(c => TakeoverValues.Key(field, c.Value)).Distinct().Count() > 1) return (null, true);
        return (all[0] with { Seen = all.SelectMany(c => c.Seen).Distinct().ToList() }, false);
    }

    private static string? MemberValue(Member m, TakeoverField field)
    {
        var v = field switch
        {
            TakeoverField.FirstName => m.FirstName, TakeoverField.LastName => m.LastName, TakeoverField.Email => m.Email, TakeoverField.Phone => m.Phone,
            TakeoverField.CallSign => m.CallSign, TakeoverField.BirthDate => m.BirthDate?.ToString("yyyy-MM-dd"),
            TakeoverField.Address => TakeoverValues.Address(m.Street, m.PostalCode, m.City), TakeoverField.EntryDate => m.EntryDate?.ToString("yyyy-MM-dd"),
            TakeoverField.FeeCategory => m.FeeCategory, _ => null,
        };
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    /// <summary>Name for lists: the valid name, else whatever the sources offer.</summary>
    public string Label(TakeoverPerson root)
    {
        var rows = RowsOf(root);
        var name = $"{Any(TakeoverField.FirstName)} {Any(TakeoverField.LastName)}".Trim();
        foreach (var f in new[] { TakeoverField.DisplayName, TakeoverField.Email, TakeoverField.Username, TakeoverField.CallSign, TakeoverField.Phone })
            if (name == "") name = First(f) ?? "";
        return name == "" ? "Ohne Namen" : name;

        string? First(TakeoverField f) => rows.Select(r => Data(r).GetValueOrDefault(f)).FirstOrDefault(v => v is not null);
        string? Any(TakeoverField f) => Field(root, rows, f).Value ?? First(f);
    }
}
