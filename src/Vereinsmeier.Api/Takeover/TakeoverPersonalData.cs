using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Takeover;

/// <summary>
/// What the staging area holds about one person, for a data subject request (UC-P-03). The rows come from lists that mix up
/// people, so only what is certain counts as the person's own; the rest is named for whoever handles the request.
/// </summary>
/// <param name="Own">Ids of the staged persons: linked to the member by a person, or with the address and the name.</param>
/// <param name="Linked">Those of <paramref name="Own"/> that are linked to the member; they go with the member record.</param>
/// <param name="Others">Same address, another name.</param>
/// <param name="Unclear">Same name without the address, or records of another name merged with the person.</param>
/// <param name="DeletesOn">Day on which the whole staging area is emptied.</param>
public sealed record StagedData(List<Guid> Own, List<Guid> Linked, List<object> Export, List<object> GuardianIn, List<string> Others, List<string> Unclear, bool HasNote, DateOnly? DeletesOn)
{
    public static readonly StagedData None = new([], [], [], [], [], [], false, null);
}

public static class TakeoverPersonalData
{
    /// <param name="addresses">In lower case.</param>
    public static async Task<StagedData> FindAsync(VereinsDb db, IReadOnlyCollection<string> addresses, IReadOnlyCollection<string> names, Guid? memberId, TakeoverOptions options, CancellationToken ct)
    {
        if (!await db.TakeoverPersons.AnyAsync(ct)) return StagedData.None;
        var state = await TakeoverState.LoadAsync(db, new(), ct);
        var known = names.Select(Words).Where(w => w is not null).ToList();
        bool Known(string? words) => words is not null && known.Contains(words);

        var groups = state.Roots.Select(root =>
        {
            var rows = state.RowsOf(root);
            var chosen = state.Fields(root).Where(f => f is { Choice: not null, Value: not null }).ToDictionary(f => f.Field, f => f.Value!);
            var emails = rows.Select(r => state.Data(r).GetValueOrDefault(TakeoverField.Email)).Append(chosen.GetValueOrDefault(TakeoverField.Email));
            var called = rows.Select(r => Name(state.Data(r))).Append(Name(chosen)).Where(n => n is not null).ToList();
            return (Root: root, Rows: rows, Chosen: chosen, Linked: memberId is not null && root.MemberId == memberId,
                Address: emails.Any(e => e is not null && addresses.Contains(e.ToLowerInvariant())), Named: called.Count > 0, Match: called.Any(Known));
        }).ToList();
        // An account or a contact without a real name belongs to the person, unless somebody else uses the address too.
        var shared = groups.Any(g => g is { Address: true, Linked: false, Named: true, Match: false })
            || (await db.Members.Where(m => m.AnonymisedAt == null && m.Id != memberId && addresses.Contains(m.Email.ToLower())).Select(m => new { m.FirstName, m.LastName }).ToListAsync(ct))
                .Any(m => !Known(Words($"{m.FirstName} {m.LastName}")));
        var own = groups.Where(g => g.Linked || (g.Address && (g.Match || (!g.Named && !shared)))).ToList();
        var others = groups.Except(own).Where(g => g.Address).Select(g => $"{state.Label(g.Root)} in der Übernahme").ToList();
        var unclear = groups.Except(own).Where(g => !g.Address && g.Match).Select(g => $"{state.Label(g.Root)} in der Übernahme: gleicher Name, aber ohne diese E-Mail-Adresse").ToList();

        var export = new List<object>();
        foreach (var g in own)
        {
            var foreign = g.Rows.Where(r => Name(state.Data(r)) is { } n && !Known(n)).ToList();
            unclear.AddRange(foreign.Select(r => $"{Shown(state.Data(r))} in der Übernahme: mit dieser Person zusammengeführt, aber anderer Name").Distinct());
            var rows = g.Rows.Except(foreign).ToList();
            bool Has(IEnumerable<TakeoverRow> list, TakeoverField f, string value) =>
                list.Any(r => TakeoverValues.Get(state.Data(r), f) is { } v && TakeoverValues.Key(f, v) == TakeoverValues.Key(f, value));
            export.Add(new
            {
                Status = g.Root.Status.ToString(),
                records = rows.Select(r => new { source = Source(state.Sources[r.SourceId].Kind), r.ImportedAt, values = state.Data(r).ToDictionary(d => d.Key.ToString(), d => d.Value) }),
                // A value taken from a record of another name stays out as well.
                chosenValues = g.Chosen.Where(c => Has(rows, c.Key, c.Value) || !Has(foreign, c.Key, c.Value)).ToDictionary(c => c.Key.ToString(), c => c.Value),
                links = state.InvitationsOf(g.Root).Select(i => new
                {
                    to = addresses.Contains(i.Email.ToLowerInvariant()) ? i.Email : "andere Adresse", i.SentAt, i.ExpiresAt, i.RevokedAt, i.SubmittedAt, i.CompletedAt, i.GuardianName, i.GuardianEmail,
                    unconfirmedValues = i.Answers is null ? null : TakeoverValues.Read(i.Answers).ToDictionary(a => a.Key.ToString(), a => a.Value),
                    declarations = JsonSerializer.Deserialize<List<GivenDeclaration>>(i.Declarations, TakeoverValues.Json)!
                        .Select(d => new { Kind = d.Kind.ToString(), d.Text, d.TextVersion, d.PrivacyInformationNumber, d.GivenAt }),
                }),
            });
        }
        var guardian = state.Invitations.Where(i => i.GuardianEmail is { } e && addresses.Contains(e.ToLowerInvariant())).ToList();
        others.AddRange(guardian.Where(i => !Known(Words(i.GuardianName))).Select(i => $"{i.GuardianName} als erziehungsberechtigte Person in der Übernahme"));
        return new(own.Select(g => g.Root.Id).ToList(), own.Where(g => g.Linked).Select(g => g.Root.Id).ToList(), export,
            guardian.Where(i => Known(Words(i.GuardianName))).Select(i => (object)new { name = i.GuardianName, email = i.GuardianEmail, askedAt = i.SubmittedAt, confirmedAt = i.CompletedAt }).ToList(),
            others.Distinct().ToList(), unclear.Distinct().ToList(), own.Any(g => state.Group(g.Root).Any(p => p.Note is not null)),
            TakeoverCleanup.DeletesAt(state.Sources.Values, options) is { } at ? ClubTime.Date(at) : null);
    }

    /// <summary>
    /// Empties staged persons like a finished takeover does: hashed row keys stay, so that the next import of the same list
    /// does not bring the person back. Call under <see cref="TakeoverModel.LockAsync"/>; saves.
    /// </summary>
    public static async Task EraseAsync(VereinsDb db, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        var state = await TakeoverState.LoadAsync(db, new(), ct);
        foreach (var root in state.Roots.Where(p => ids.Contains(p.Id)).ToList()) await TakeoverCleanup.FinishAsync(db, state, root, null, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Part of the anonymisation of a member: no staged record may lead back to the person. Call under the lock; saves.</summary>
    public static async Task AnonymiseAsync(VereinsDb db, Guid memberId, CancellationToken ct)
    {
        await EraseAsync(db, await db.TakeoverPersons.Where(p => p.MemberId == memberId && p.Status != TakeoverStatus.Done).Select(p => p.Id).ToListAsync(ct), ct);
        foreach (var p in await db.TakeoverPersons.Where(p => p.MemberId == memberId).ToListAsync(ct)) p.MemberId = null;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>First and last name, or a shown name of at least two words. A nickname or login is no name.</summary>
    private static string? Name(IReadOnlyDictionary<TakeoverField, string> data)
    {
        var full = data.ContainsKey(TakeoverField.LastName) ? $"{data.GetValueOrDefault(TakeoverField.FirstName)} {data[TakeoverField.LastName]}" : data.GetValueOrDefault(TakeoverField.DisplayName);
        return TakeoverValues.NameWords(full).Count > 1 ? Words(full) : null;
    }

    private static string Shown(IReadOnlyDictionary<TakeoverField, string> d) =>
        d.ContainsKey(TakeoverField.LastName) ? $"{d.GetValueOrDefault(TakeoverField.FirstName)} {d[TakeoverField.LastName]}".Trim() : d.GetValueOrDefault(TakeoverField.DisplayName) ?? "";

    /// <summary>The order of the words does not count: banks write the last name first.</summary>
    private static string? Words(string? name) => TakeoverValues.NameWords(name) is { Count: > 0 } w ? string.Join(' ', w.Order(StringComparer.Ordinal)) : null;

    private static string Source(TakeoverSourceKind kind) => kind switch
    {
        TakeoverSourceKind.MemberList => "Mitgliederliste",
        TakeoverSourceKind.WebsiteAccounts => "Konten der Website",
        TakeoverSourceKind.MailContacts => "E-Mail-Kontakte",
        TakeoverSourceKind.ChatGroup => "Chatgruppe",
        TakeoverSourceKind.BankStatement => "Kontoauszug",
        TakeoverSourceKind.ApplicationForms => "Antragsformulare",
        _ => "Eigene Angaben über den persönlichen Link",
    };
}
