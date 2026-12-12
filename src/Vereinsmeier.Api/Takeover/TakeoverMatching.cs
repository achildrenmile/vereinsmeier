using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Takeover;

public enum MatchStrength { Strong, Weak }

/// <param name="Target">Row: another staged person with that id; else the existing member or open application.</param>
/// <param name="Family">Email or phone are shared, but the names or birth dates differ: possibly a family.</param>
public sealed record Suggestion(Guid PersonId, TakeoverTarget Target, Guid TargetId, MatchStrength Strength, IReadOnlyList<string> Reasons, bool Family);

/// <summary>UC-T-02: suggests which records may be the same person. It only suggests; merging is always done by a person.</summary>
public static class TakeoverMatching
{
    /// <summary>What can be compared about one person, from every source.</summary>
    private sealed class Profile
    {
        public required Guid Id { get; init; }
        public required TakeoverTarget Target { get; init; }
        /// <summary>Staged person: the member it was linked to.</summary>
        public Guid? LinkedTo { get; init; }
        public HashSet<string> Emails { get; } = [];
        public HashSet<string> Phones { get; } = [];
        public HashSet<string> CallSigns { get; } = [];
        public HashSet<string> BirthDates { get; } = [];
        public HashSet<string> FirstNames { get; } = [];
        /// <summary>Words of every name variant: first plus last name, or the display name.</summary>
        public List<List<string>> Names { get; } = [];

        public void Add(string? firstName, string? lastName, string? displayName, string? email, string? phone, string? callSign, string? birthDate, string? username = null)
        {
            if (!string.IsNullOrWhiteSpace(email)) Emails.Add(TakeoverValues.Key(TakeoverField.Email, email));
            if (TakeoverValues.Phone(phone) is { } p) Phones.Add(p);
            if (TakeoverValues.CallSign(callSign) is { } c) CallSigns.Add(c);
            foreach (var found in TakeoverValues.CallSignsIn(username).Concat(TakeoverValues.CallSignsIn(displayName))) CallSigns.Add(found);
            if (birthDate is not null) BirthDates.Add(birthDate);
            var first = TakeoverValues.NameWords(firstName);
            if (first.Count > 0) FirstNames.Add(string.Join(' ', first));
            foreach (var name in new[] { $"{firstName} {lastName}", displayName })
                if (TakeoverValues.NameWords(name) is { Count: > 0 } words) Names.Add(words);
        }
    }

    public static List<Suggestion> Find(TakeoverState state)
    {
        var profiles = new List<Profile>();
        foreach (var root in state.Roots)
        {
            var p = new Profile { Id = root.Id, Target = TakeoverTarget.Row, LinkedTo = root.MemberId };
            foreach (var row in state.RowsOf(root))
            {
                var d = state.Data(row);
                p.Add(d.GetValueOrDefault(TakeoverField.FirstName), d.GetValueOrDefault(TakeoverField.LastName), d.GetValueOrDefault(TakeoverField.DisplayName),
                    d.GetValueOrDefault(TakeoverField.Email), d.GetValueOrDefault(TakeoverField.Phone), d.GetValueOrDefault(TakeoverField.CallSign),
                    d.GetValueOrDefault(TakeoverField.BirthDate), d.GetValueOrDefault(TakeoverField.Username));
            }
            // Values typed in by the Präsidium count as well.
            var chosen = state.Fields(root).ToDictionary(f => f.Field, f => f.Value);
            p.Add(chosen[TakeoverField.FirstName], chosen[TakeoverField.LastName], null, chosen[TakeoverField.Email], chosen[TakeoverField.Phone],
                chosen[TakeoverField.CallSign], chosen[TakeoverField.BirthDate]);
            profiles.Add(p);
        }
        var staged = profiles.Count;
        foreach (var m in state.Members.Values)
        {
            var p = new Profile { Id = m.Id, Target = TakeoverTarget.Member };
            p.Add(m.FirstName, m.LastName, null, m.Email, m.Phone, m.CallSign, m.BirthDate?.ToString("yyyy-MM-dd"));
            profiles.Add(p);
        }
        foreach (var a in state.Applications.Values)
        {
            var p = new Profile { Id = a.Id, Target = TakeoverTarget.Application };
            p.Add(a.FirstName, a.LastName, null, a.Email, a.Phone, a.CallSign, a.BirthDate.ToString("yyyy-MM-dd"));
            profiles.Add(p);
        }

        var rejected = Rejected(state);
        var result = new List<Suggestion>();
        foreach (var (i, j) in Candidates(profiles, staged))
        {
            var (a, b) = (profiles[i], profiles[j]);
            if (rejected.Contains((a.Id, b.Target, b.Id)) || (b.Target == TakeoverTarget.Row && rejected.Contains((b.Id, a.Target, a.Id)))) continue;
            var person = state.Persons[a.Id];
            if (b.Target == TakeoverTarget.Member && person.MemberId is not null) continue;
            if (b.Target == TakeoverTarget.Application && (person.ApplicationId is not null || person.MemberId is not null)) continue;
            if (Compare(a, b, person, b.Target == TakeoverTarget.Row ? state.Persons[b.Id] : null) is { } s) result.Add(s);
        }
        return result.OrderBy(s => s.Strength).ThenByDescending(s => s.Reasons.Count).ThenBy(s => s.PersonId).ThenBy(s => s.TargetId).ToList();
    }

    /// <summary>Pairs that share at least one exact feature; comparing everybody with everybody is not necessary.</summary>
    private static HashSet<(int, int)> Candidates(List<Profile> profiles, int staged)
    {
        var index = new Dictionary<string, List<int>>();
        for (var i = 0; i < profiles.Count; i++)
        {
            var p = profiles[i];
            foreach (var key in p.Emails.Select(x => "e:" + x).Concat(p.Phones.Select(x => "p:" + x)).Concat(p.CallSigns.Select(x => "c:" + x))
                .Concat(p.Names.SelectMany(n => n).Where(w => w.Length > 1).Select(w => "n:" + w))
                .Concat(p.LinkedTo is { } member ? ["m:" + member] : []).Distinct())
                (index.TryGetValue(key, out var list) ? list : index[key] = []).Add(i);
        }
        var pairs = new HashSet<(int, int)>();
        foreach (var list in index.Values)
            for (var x = 0; x < list.Count && list[x] < staged; x++)
                for (var y = x + 1; y < list.Count; y++)
                    pairs.Add((list[x], list[y]));
        return pairs;
    }

    private static Suggestion? Compare(Profile a, Profile b, TakeoverPerson person, TakeoverPerson? other)
    {
        var strong = new List<string>();
        if (a.Emails.Overlaps(b.Emails)) strong.Add("gleiche E-Mail-Adresse");
        if (a.Phones.Overlaps(b.Phones)) strong.Add("gleiche Telefonnummer");
        var contactOnly = strong.Count > 0;
        if (a.CallSigns.Overlaps(b.CallSigns)) { strong.Add("gleiches Rufzeichen"); contactOnly = false; }
        if (person.MemberId is not null && person.MemberId == other?.MemberId) { strong.Add("mit demselben Mitglied verknüpft"); contactOnly = false; }

        var sameBirthDate = a.BirthDates.Overlaps(b.BirthDates);
        var otherBirthDate = !sameBirthDate && a.BirthDates.Count > 0 && b.BirthDates.Count > 0;
        var similar = a.Names.Any(x => b.Names.Any(y => SimilarNames(x, y)));
        if (strong.Count > 0)
        {
            var otherFirstName = a.FirstNames.Count > 0 && b.FirstNames.Count > 0 && !similar;
            if (similar) strong.Add("ähnlicher Name");
            if (sameBirthDate) strong.Add("gleiches Geburtsdatum");
            return new(a.Id, b.Target, b.Id, MatchStrength.Strong, strong, contactOnly && (otherFirstName || otherBirthDate));
        }
        if (!similar) return null;
        var weak = new List<string> { "ähnlicher Name" };
        if (sameBirthDate) weak.Add("gleiches Geburtsdatum");
        if (otherBirthDate) weak.Add("aber anderes Geburtsdatum");
        return new(a.Id, b.Target, b.Id, MatchStrength.Weak, weak, false);
    }

    /// <summary>
    /// Every word of the shorter name fits one of the longer name: equal, one typing error, or an initial ("Anna M.").
    /// A single word is not enough, so a first name alone matches nobody.
    /// </summary>
    public static bool SimilarNames(IReadOnlyList<string> x, IReadOnlyList<string> y)
    {
        var (shorter, longer) = x.Count <= y.Count ? (x, y) : (y, x);
        if (shorter.Count < 2) return false;
        var rest = longer.ToList();
        var exact = 0;
        foreach (var word in shorter.OrderByDescending(w => w.Length))
        {
            var match = rest.FirstOrDefault(w => w == word) ?? rest.FirstOrDefault(w => Close(w, word));
            if (match is null) return false;
            if (match == word && word.Length > 1) exact++;
            rest.Remove(match);
        }
        return exact > 0;
    }

    private static bool Close(string a, string b)
    {
        if (a.Length == 1 || b.Length == 1) return a[0] == b[0];
        if (Math.Min(a.Length, b.Length) < 4) return false;
        return Distance(a, b) <= (Math.Min(a.Length, b.Length) >= 8 ? 2 : 1);
    }

    /// <summary>Levenshtein distance; more than 2 is reported as 3.</summary>
    private static int Distance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 2) return 3;
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var next = Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = row[j];
                row[j] = next;
            }
        }
        return Math.Min(row[^1], 3);
    }

    /// <summary>Rejected pairs between the current groups: one rejected pair of rows separates both groups.</summary>
    private static HashSet<(Guid, TakeoverTarget, Guid)> Rejected(TakeoverState state)
    {
        var rows = state.Rows.ToDictionary(r => r.Id, r => state.Root(state.Persons[r.PersonId]).Id);
        var result = new HashSet<(Guid, TakeoverTarget, Guid)>();
        foreach (var r in state.Rejections)
        {
            var left = rows[r.RowId];
            if (r.Target != TakeoverTarget.Row) result.Add((left, r.Target, r.TargetId));
            else if (rows.TryGetValue(r.TargetId, out var right))
            {
                result.Add((left, TakeoverTarget.Row, right));
                result.Add((right, TakeoverTarget.Row, left));
            }
        }
        return result;
    }
}
