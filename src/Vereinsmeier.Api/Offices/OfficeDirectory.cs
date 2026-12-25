using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Offices;

/// <param name="Last">Last general assembly the app knows of; null: none.</param>
/// <param name="Due">Latest day for the next one; null: the last one is not known.</param>
/// <param name="Planned">Next one that is planned in the app.</param>
public sealed record AssemblyDto(DateOnly? Last, DateOnly? Due, DateOnly? Planned);

public sealed record AgendaSuggestion(string Text, string Reason);

public sealed record CurrentOffice(string Function, string Name);

/// <summary>
/// Reads the office terms and keeps <see cref="Member.PraesidiumFunction"/> in step with them: quorum, invitations, votes
/// and notices all read that column, so there is one source for "who belongs to the Präsidium today" (ADR 0012).
/// </summary>
public sealed class OfficeDirectory(VereinsDb db, AuditorDirectory auditors, IOptions<ClubOptions> club, TimeProvider clock)
{
    public DateOnly Today => ClubTime.Today(clock);

    private OfficeOptions Options => club.Value.Offices;

    public int Seats(string function) => Options.Functions.FirstOrDefault(f => OfficeFunctions.Same(f.Name, function))?.Seats ?? 1;

    private int Order(string function) => Order(function, Options);

    private static int Order(string function, OfficeOptions options) => options.Functions.FindIndex(f => OfficeFunctions.Same(f.Name, function)) is var i and >= 0 ? i : int.MaxValue;

    /// <summary>
    /// Sets the current function of everyone with a term. Members whose function was entered before there were terms keep
    /// it until a term is recorded. The caller holds the lock and saves.
    /// </summary>
    /// <param name="alsoMember">A member whose last term was just removed.</param>
    public async Task<int> SyncAsync(Guid? alsoMember = null, CancellationToken ct = default)
    {
        var today = Today;
        var terms = (await db.OfficeTerms.ToListAsync(ct)).Where(t => !t.EndedWhenRecorded && db.Entry(t).State != EntityState.Deleted).ToLookup(t => t.MemberId);
        var ids = terms.Select(g => g.Key).ToList();
        if (alsoMember is { } also) ids.Add(also);
        var changed = 0;
        foreach (var m in await db.Members.Where(m => ids.Contains(m.Id) && m.AnonymisedAt == null).ToListAsync(ct))
        {
            var current = OfficeFunctions.Join(terms[m.Id].Where(t => OfficeRules.HoldsOn(t, today)).Select(t => t.Function).Distinct().OrderBy(Order));
            if (current == m.PraesidiumFunction) continue;
            m.PraesidiumFunction = current;
            changed++;
        }
        return changed;
    }

    /// <summary>
    /// Members on the given day (<see cref="Membership.On"/>) with a function on it, with <see cref="Member.PraesidiumFunction"/> as of that day. Calculated from the
    /// terms, so it is right from midnight on and does not wait for the sync. The members are copies: changing them saves nothing.
    /// </summary>
    public static async Task<List<Member>> PraesidiumAsync(VereinsDb db, OfficeOptions options, DateOnly day, CancellationToken ct = default)
    {
        var terms = (await db.OfficeTerms.AsNoTracking().Where(t => !t.EndedWhenRecorded).ToListAsync(ct)).ToLookup(t => t.MemberId);
        var ids = terms.Select(g => g.Key).ToList();
        var members = await db.Members.AsNoTracking().Where(Membership.On(day)).Where(m => m.PraesidiumFunction != null || ids.Contains(m.Id))
            .OrderBy(m => m.Number).ToListAsync(ct);
        foreach (var m in members.Where(m => terms.Contains(m.Id)))
            m.PraesidiumFunction = OfficeFunctions.Join(terms[m.Id].Where(t => OfficeRules.HoldsOn(t, day)).Select(t => t.Function).Distinct().OrderBy(f => Order(f, options)));
        return members.Where(m => !string.IsNullOrWhiteSpace(m.PraesidiumFunction)).ToList();
    }

    public Task<List<Member>> PraesidiumAsync(CancellationToken ct = default) => PraesidiumAsync(db, Options, Today, ct);

    /// <summary>Active members with a function, ordered as in the settings. What every member may see.</summary>
    public async Task<List<CurrentOffice>> CurrentAsync(CancellationToken ct = default) =>
        (await PraesidiumAsync(ct)).SelectMany(m => OfficeFunctions.Split(m.PraesidiumFunction).Select(f => new CurrentOffice(f, m.FullName)))
        .OrderBy(o => Order(o.Function)).ToList();

    /// <summary>
    /// Function of each person at a meeting, so old minutes do not change with a later election. A general assembly counts
    /// as it was at its start, before its own elections. Without recorded terms the current entry is the only one known.
    /// </summary>
    public Task<Dictionary<Guid, string?>> AtMeetingAsync(Meeting m, IReadOnlyCollection<Member> present, CancellationToken ct = default) => AtMeetingAsync(db, m, present, Options, ct);

    public static async Task<Dictionary<Guid, string?>> AtMeetingAsync(VereinsDb db, Meeting m, IReadOnlyCollection<Member> present, OfficeOptions options, CancellationToken ct = default)
    {
        var day = ClubTime.Date(m.StartsAt);
        var ids = present.Select(p => p.Id).ToList();
        var terms = (await db.OfficeTerms.AsNoTracking().Where(t => ids.Contains(t.MemberId)).ToListAsync(ct)).ToLookup(t => t.MemberId);
        return present.ToDictionary(p => p.Id, p => terms[p.Id].Any(t => !t.EndedWhenRecorded)
            ? OfficeFunctions.Join(terms[p.Id].Where(t => m.Body == ResolutionBody.GeneralAssembly ? OfficeRules.HeldBefore(t, day) : OfficeRules.HoldsOn(t, day))
                .Select(t => t.Function).Distinct().OrderBy(f => Order(f, options)))
            : p.PraesidiumFunction);
    }

    public async Task<AssemblyDto> AssemblyAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        // An election is proof of a general assembly, also one from before the app.
        var held = (await auditors.AssembliesAsync(ct))
            .Concat(await db.OfficeTerms.Where(t => t.Appointment == OfficeAppointment.Elected).Select(t => t.AppointedOn).ToListAsync(ct))
            .Concat(await db.AuditorTerms.Where(t => t.Appointment == AuditorAppointment.Elected).Select(t => t.AppointedOn).ToListAsync(ct)).ToList();
        var last = held.Count == 0 ? (DateOnly?)null : held.Max();
        var planned = await db.Meetings.Where(m => m.Body == ResolutionBody.GeneralAssembly && m.StartsAt > now).OrderBy(m => m.StartsAt).Select(m => (DateTimeOffset?)m.StartsAt).FirstOrDefaultAsync(ct);
        return new(last, last?.AddYears(Options.AssemblyYears), planned is { } p ? ClubTime.Date(p) : null);
    }

    /// <summary>Active members whose function was entered before there were terms.</summary>
    public async Task<List<Member>> UnrecordedAsync(CancellationToken ct = default) =>
        await db.Members.AsNoTracking().Where(m => m.Status == MemberStatus.Active && m.PraesidiumFunction != null && m.PraesidiumFunction != ""
            && !db.OfficeTerms.Any(t => t.MemberId == m.Id && !t.EndedWhenRecorded)).OrderBy(m => m.Number).ToListAsync(ct);

    /// <summary>Functions to be elected until the day, with the number of persons. Nothing while the current holders are not recorded yet.</summary>
    public async Task<List<(string Function, int Persons)>> ToElectAsync(DateOnly until, CancellationToken ct = default)
    {
        var today = Today;
        var terms = await db.OfficeTerms.AsNoTracking().Where(t => !t.EndedWhenRecorded).ToListAsync(ct);
        var complete = (await UnrecordedAsync(ct)).Count == 0;
        return Options.Functions.Select(f => (f.Name, Terms: terms.Where(t => OfficeFunctions.Same(t.Function, f.Name)).ToList(), f.Seats))
            .Where(x => complete || x.Terms.Count > 0)
            .Select(x => (x.Name, OfficeRules.ToElect(x.Terms, x.Seats, today, until))).Where(x => x.Item2 > 0).ToList();
    }

    /// <summary>Agenda items for a general assembly on the given day. A person decides which of them to take over.</summary>
    public async Task<List<AgendaSuggestion>> AgendaAsync(DateOnly? on, CancellationToken ct = default)
    {
        OfficeRules.RequirePlausible(Today, on);
        var day = on is { } d && d > Today ? d : Today;
        var result = new List<AgendaSuggestion>();
        var open = await db.OfficeTerms.AsNoTracking().Where(t => t.Appointment == OfficeAppointment.Coopted && t.ConfirmedOn == null && t.EndedOn == null && t.AppointedOn <= day)
            .OrderBy(t => t.AppointedOn).ToListAsync(ct);
        var ids = open.Select(t => t.MemberId).ToList();
        var names = await db.Members.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.FullName, ct);
        result.AddRange(open.Select(t => new AgendaSuggestion($"Bestätigung der Kooptierung von {names.GetValueOrDefault(t.MemberId)} als {t.Function}",
            $"vom Präsidium am {ClubTime.Text(t.AppointedOn)} kooptiert")));
        result.AddRange((await ToElectAsync(day.AddDays(Options.ReminderDays), ct)).Select(x => new AgendaSuggestion(
            $"Wahl: {x.Function}" + (x.Persons > 1 ? $" ({x.Persons} Personen)" : ""), "Funktionsperiode endet, Rücktritt erklärt oder Funktion nicht besetzt")));
        return result;
    }
}
