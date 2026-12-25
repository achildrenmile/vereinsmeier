using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Api.Governance;

/// <summary>
/// Name and function of a person in closed minutes, as of closing. Meetings closed before this was stored have no such
/// rows and keep reading the member record. The values are redacted in the audit log, which can never be cleaned.
/// </summary>
public sealed class MeetingPerson : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MeetingId { get; set; }
    public Guid MemberId { get; set; }
    [AuditRedacted] public string Name { get; set; } = "";
    /// <summary>Function in the Präsidium; null without one.</summary>
    [AuditRedacted] public string? Function { get; set; }
}

/// <param name="Type">Member type at the start of the meeting.</param>
public sealed record MinutesPerson(Guid Id, int? Number, string Name, string? Function, MemberType Type);

/// <summary>The people named in the minutes: everybody present and the members with a conflict of interest.</summary>
public static class MinutesPeople
{
    /// <summary>
    /// Stores the people as part of closing; the caller saves. The caller also holds <see cref="TakeoverModel.LockAsync"/>, as every
    /// anonymisation does: otherwise one that runs at the same time would miss the new rows.
    /// </summary>
    /// <param name="offices">Order of the functions; null: the defaults.</param>
    /// <remarks>
    /// The function kept is the one held on the day of the meeting (<see cref="OfficeDirectory.AtMeetingAsync(VereinsDb, Meeting, IReadOnlyCollection{Member}, OfficeOptions, CancellationToken)"/>),
    /// not <see cref="Member.PraesidiumFunction"/>, which follows the terms as of today and may have changed since the meeting.
    /// </remarks>
    public static async Task KeepAsync(VereinsDb db, Meeting m, CancellationToken ct, OfficeOptions? offices = null)
    {
        var conflicted = await db.Resolutions.AsNoTracking().Where(r => r.MeetingId == m.Id).Select(r => r.ConflictedMemberIds).ToListAsync(ct);
        var ids = m.PresentMemberIds.Concat(conflicted.SelectMany(c => c)).Distinct().ToList();
        var people = await db.Members.AsNoTracking().Where(x => ids.Contains(x.Id)).OrderBy(x => x.Number).ToListAsync(ct);
        var functions = await OfficeDirectory.AtMeetingAsync(db, m, people, offices ?? new OfficeOptions(), ct);
        db.MeetingPersons.AddRange(people.Select(x => new MeetingPerson { MeetingId = m.Id, MemberId = x.Id, Name = x.FullName, Function = functions[x.Id] }));
    }

    /// <summary>
    /// Before the name of a member is corrected: meetings closed before names were stored show the member record, so they get a row with
    /// the name and function they show until now. The caller saves and holds the lock as for <see cref="KeepAsync"/>.
    /// </summary>
    public static async Task KeepNameAsync(VereinsDb db, Member member, string name, OfficeOptions offices, CancellationToken ct)
    {
        var id = member.Id;
        var meetings = await db.Meetings.AsNoTracking().Where(m => m.ClosedAt != null && !db.MeetingPersons.Any(p => p.MeetingId == m.Id && p.MemberId == id)
            && (m.PresentMemberIds.Contains(id) || db.Resolutions.Any(r => r.MeetingId == m.Id && r.ConflictedMemberIds.Contains(id)))).ToListAsync(ct);
        foreach (var m in meetings)
            db.MeetingPersons.Add(new MeetingPerson { MeetingId = m.Id, MemberId = id, Name = name, Function = (await OfficeDirectory.AtMeetingAsync(db, m, [member], offices, ct))[id] });
    }

    /// <summary>What closed minutes keep, by member; empty for an open meeting and for one closed before the names were stored.</summary>
    public static Task<Dictionary<Guid, MeetingPerson>> KeptAsync(VereinsDb db, Guid meetingId, CancellationToken ct) =>
        db.MeetingPersons.AsNoTracking().Where(p => p.MeetingId == meetingId).ToDictionaryAsync(p => p.MemberId, ct);

    public static async Task<List<MinutesPerson>> PresentAsync(VereinsDb db, Meeting m, IReadOnlyDictionary<Guid, MeetingPerson> kept, CancellationToken ct, OfficeOptions? offices = null)
    {
        var present = await db.Members.AsNoTracking().Where(x => m.PresentMemberIds.Contains(x.Id)).OrderBy(x => x.Number).ToListAsync(ct);
        var types = await GovernanceService.TypesAtAsync(db, m, present, ct);
        // Open meeting: the function on the day of the meeting, so the minutes do not change with a later election.
        var functions = await OfficeDirectory.AtMeetingAsync(db, m, present.Where(x => !kept.ContainsKey(x.Id)).ToList(), offices ?? new OfficeOptions(), ct);
        return present.Select(x => kept.TryGetValue(x.Id, out var k)
            ? new MinutesPerson(x.Id, x.Number, k.Name, k.Function, types[x.Id])
            : new MinutesPerson(x.Id, x.Number, x.FullName, functions[x.Id], types[x.Id])).ToList();
    }

    /// <summary>Part of the anonymisation of a member, in the same save. The minutes then name nobody, as they do when they read the member record.</summary>
    public static async Task AnonymiseAsync(VereinsDb db, Guid memberId, CancellationToken ct)
    {
        foreach (var p in await db.MeetingPersons.Where(p => p.MemberId == memberId).ToListAsync(ct))
        {
            AuditRedaction.Mark(p);
            p.Name = RetentionService.AnonymisedName;
            p.Function = null;
        }
    }
}
