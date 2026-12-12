using Microsoft.EntityFrameworkCore;
using MimeKit;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.CircularMails;

/// <param name="Address">In lower case.</param>
/// <param name="Members">Everybody reached by this one mail, ordered by member number.</param>
public sealed record AudienceMail(string Address, List<Member> Members);

public sealed record UnreachableMember(Member Member, string Reason);

/// <param name="Unreachable">Members without a usable address, for another way.</param>
/// <param name="LeftOut">Members who switched this kind of mail off or gave no consent.</param>
public sealed record AudienceResult(List<AudienceMail> Mails, List<UnreachableMember> Unreachable, int LeftOut)
{
    public int Persons => Mails.Sum(m => m.Members.Count);
}

/// <summary>Who receives a circular mail. The same rules apply to the preview, the sending and once more right before each delivery.</summary>
public static class CircularMailAudience
{
    public const string NoAddress = "keine E-Mail-Adresse";
    public const string InvalidAddress = "E-Mail-Adresse ungültig";

    /// <summary>Active members only: applicants, staged persons and former members are never loaded.</summary>
    public static Task<List<Member>> ActiveAsync(VereinsDb db, CancellationToken ct) =>
        db.Members.AsNoTracking().Where(m => m.Status == MemberStatus.Active && m.AnonymisedAt == null).OrderBy(m => m.Number).ThenBy(m => m.LastName).ToListAsync(ct);

    /// <summary>The functions each member holds on the given day, calculated from the terms of office (ADR 0012).</summary>
    public static async Task<Dictionary<Guid, string[]>> CurrentFunctionsAsync(VereinsDb db, OfficeOptions offices, DateOnly today, CancellationToken ct) =>
        (await OfficeDirectory.PraesidiumAsync(db, offices, today, ct)).ToDictionary(m => m.Id, m => OfficeFunctions.Split(m.PraesidiumFunction));

    /// <summary>Course bookings come from the applications of members.</summary>
    public static async Task<List<(Guid MemberId, string Course)>> CoursesAsync(VereinsDb db, CancellationToken ct) =>
        (await db.MembershipApplications.AsNoTracking().Where(a => a.MemberId != null && a.CourseName != null)
            .Select(a => new { a.MemberId, a.CourseName }).ToListAsync(ct)).Select(a => (a.MemberId!.Value, a.CourseName!)).ToList();

    /// <summary>Members whose latest advertising declaration is not withdrawn.</summary>
    public static async Task<HashSet<Guid>> ConsentsAsync(VereinsDb db, CancellationToken ct) =>
        (await db.Declarations.AsNoTracking().Where(d => d.Kind == DeclarationKind.Advertising && d.MemberId != null).ToListAsync(ct))
        .GroupBy(d => d.MemberId!.Value)
        .Where(g => g.OrderByDescending(d => d.GivenAt).ThenByDescending(d => d.RevokedAt).First().RevokedAt is null)
        .Select(g => g.Key).ToHashSet();

    public static async Task<AudienceResult> ResolveAsync(VereinsDb db, CircularMail c, OfficeOptions offices, DateOnly today, CancellationToken ct)
    {
        var active = await ActiveAsync(db, ct);
        HashSet<Guid> chosen = c.Audience switch
        {
            CircularAudience.AllActive => active.Select(m => m.Id).ToHashSet(),
            CircularAudience.MemberTypes => active.Where(m => c.MemberTypes.Contains(m.Type)).Select(m => m.Id).ToHashSet(),
            CircularAudience.Course => (await CoursesAsync(db, ct)).Where(x => x.Course == c.CourseName).Select(x => x.MemberId).ToHashSet(),
            CircularAudience.Functions => (await CurrentFunctionsAsync(db, offices, today, ct)).Where(f => f.Value.Intersect(c.Functions, StringComparer.OrdinalIgnoreCase).Any()).Select(f => f.Key).ToHashSet(),
            _ => [],
        };
        chosen.UnionWith(c.AddedMemberIds);
        chosen.ExceptWith(c.RemovedMemberIds);
        return Resolve(c.Kind, active, chosen, c.Kind == CircularMailKind.Advertising ? await ConsentsAsync(db, ct) : []);
    }

    /// <summary>
    /// One mail per address. Somebody without an own address is reached through the paying member of the household, unless
    /// that member does not want such mails. Advertising needs the consent of the person and of everybody who owns the
    /// address, because all of them would read it.
    /// </summary>
    public static AudienceResult Resolve(CircularMailKind kind, IReadOnlyList<Member> active, IReadOnlySet<Guid> chosen, IReadOnlySet<Guid> consents)
    {
        var byId = active.ToDictionary(m => m.Id);
        var owners = active.Where(m => Own(m) != "").ToLookup(Own);
        var mails = new Dictionary<string, AudienceMail>();
        var unreachable = new List<UnreachableMember>();
        var leftOut = 0;
        foreach (var m in active.Where(m => chosen.Contains(m.Id)))
        {
            var payer = Own(m) == "" && m.HouseholdHeadId is { } head ? byId.GetValueOrDefault(head) : null;
            var address = payer is null ? Own(m) : Own(payer);
            var wanted = kind == CircularMailKind.Advertising
                ? consents.Contains(m.Id) && owners[address].All(o => consents.Contains(o.Id))
                : m.InformationMailsOffAt is null && payer?.InformationMailsOffAt is null;
            if (!wanted) leftOut++;
            else if (address == "") unreachable.Add(new(m, NoAddress));
            else if (!IsValid(address)) unreachable.Add(new(m, InvalidAddress));
            else if (mails.TryGetValue(address, out var mail)) mail.Members.Add(m);
            else mails[address] = new(address, [m]);
        }
        return new(mails.Values.ToList(), unreachable, leftOut);
    }

    public static string Own(Member m) => m.Email.Trim().ToLowerInvariant();

    /// <summary>A plain address: no display name, no list, no line break.</summary>
    private static bool IsValid(string address) =>
        MailboxAddress.TryParse(address, out var parsed) && parsed.Address == address && address.IndexOf('@') > 0 && !address.EndsWith('@') && !address.Any(char.IsControl);
}
