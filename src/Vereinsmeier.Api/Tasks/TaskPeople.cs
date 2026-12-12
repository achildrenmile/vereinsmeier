using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Tasks;

public sealed record TaskPersonDto(Guid Id, string Name, string? Function);

/// <param name="WithoutLogin">Names of Präsidium members who cannot be chosen, because no login is linked to them.</param>
public sealed record TaskPeopleDto(List<TaskPersonDto> People, List<string> WithoutLogin);

/// <summary>
/// Who can be responsible: active members with a confirmed account link, because the app knows a login only through it.
/// </summary>
public sealed class TaskPeople(VereinsDb db)
{
    private IQueryable<Guid?> Linked => db.AccountLinks.Where(l => l.Status == LinkStatus.Confirmed).Select(l => l.MemberId);

    private static bool InPraesidium(Member m) => !string.IsNullOrWhiteSpace(m.PraesidiumFunction);

    public async Task<TaskPeopleDto> ListAsync(CancellationToken ct = default)
    {
        var linked = (await Linked.ToListAsync(ct)).ToHashSet();
        var active = await db.Members.AsNoTracking().Where(m => m.Status == MemberStatus.Active && m.AnonymisedAt == null)
            .OrderBy(m => m.LastName).ThenBy(m => m.FirstName).ToListAsync(ct);
        return new(active.Where(m => linked.Contains(m.Id)).OrderByDescending(InPraesidium).Select(m => new TaskPersonDto(m.Id, m.FullName, m.PraesidiumFunction)).ToList(),
            active.Where(m => InPraesidium(m) && !linked.Contains(m.Id)).Select(m => m.FullName).ToList());
    }

    /// <summary>The member a login is linked to; null without a confirmed link. Never matched by address.</summary>
    public async Task<Guid?> MemberIdAsync(ClaimsPrincipal user, CancellationToken ct = default) =>
        AccountIdentity.From(user) is { } who
            ? await db.AccountLinks.Where(l => l.Subject == who.Subject && l.Status == LinkStatus.Confirmed).Select(l => l.MemberId).FirstOrDefaultAsync(ct) : null;

    /// <summary>The member, if a task can be given to them.</summary>
    public async Task<Member> RequireAsync(Guid? id, CancellationToken ct = default)
    {
        if (id is not { } memberId) throw new DomainException("Bitte wähle, wer verantwortlich ist.");
        var m = await db.Members.AsNoTracking().FirstOrDefaultAsync(x => x.Id == memberId, ct);
        if (m is not { Status: MemberStatus.Active, AnonymisedAt: null }) throw new DomainException("Verantwortlich kann nur ein aktives Mitglied sein.");
        if (!await Linked.ContainsAsync(memberId, ct))
            throw new DomainException("Verantwortlich kann nur sein, wer einen verknüpften Zugang zur App hat. Andere Personen kannst du in der Notiz nennen.");
        return m;
    }

    public static bool HasFunction(Member m) => InPraesidium(m);

    /// <summary>Members and logins needed to judge the given tasks.</summary>
    public async Task<TaskPeopleLookup> LookupAsync(IEnumerable<ClubTask> tasks, CancellationToken ct = default)
    {
        var ids = tasks.SelectMany(t => new[] { t.ResponsibleId, t.ClosedByMemberId }).OfType<Guid>().Distinct().ToList();
        var members = await db.Members.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var linked = await Linked.Where(id => id != null && ids.Contains(id.Value)).ToListAsync(ct);
        return new(members, linked.OfType<Guid>().ToHashSet());
    }
}

public sealed record TaskPeopleLookup(IReadOnlyDictionary<Guid, Member> Members, IReadOnlySet<Guid> Linked)
{
    public Member? Responsible(ClubTask t) => t.ResponsibleId is { } id ? Members.GetValueOrDefault(id) : null;

    /// <summary>Why an open task needs another person ("neu zuweisen"); null: the responsible person can still do it.</summary>
    public string? Unavailable(ClubTask t)
    {
        if (Responsible(t) is not { } m) return "Es ist niemand verantwortlich.";
        if (m.Status != MemberStatus.Active || m.AnonymisedAt is not null) return "Die verantwortliche Person ist nicht mehr im Verein.";
        if (t.AsPraesidium && !TaskPeople.HasFunction(m)) return "Die verantwortliche Person ist nicht mehr im Präsidium.";
        return Linked.Contains(m.Id) ? null : "Die verantwortliche Person hat keinen Zugang zur App mehr.";
    }
}
