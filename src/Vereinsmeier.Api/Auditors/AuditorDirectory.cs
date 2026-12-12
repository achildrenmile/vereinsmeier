using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Auditors;

/// <summary>What an auditor account may see. Without a matching term nothing (<see cref="Refusal"/> says why).</summary>
/// <param name="MaxYear">Last readable fiscal year; earlier years are readable as well.</param>
/// <param name="Ranges">Fiscal years the account audits and may write findings and the report for.</param>
public sealed record AuditorAccess(int? MaxYear, IReadOnlyList<(int First, int Last)> Ranges, string? Refusal)
{
    public static AuditorAccess Refused(string why) => new(null, [], why);

    public bool CanRead(int year) => MaxYear is { } max && year <= max;
    public bool CanAudit(int year) => Ranges.Any(r => r.First <= year && year <= r.Last);
}

/// <summary>Reads auditor terms: who audits a year, and which account belongs to which term.</summary>
public sealed class AuditorDirectory(VereinsDb db, TimeProvider clock)
{
    private static readonly TimeZoneInfo Vienna = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");

    public const string NoTerm = "Für deinen Zugang ist keine Funktionsperiode als Rechnungsprüfer/in erfasst, deshalb siehst du keine Finanzdaten. "
        + "Bitte wende dich an das Präsidium. Wenn du Mitglied bist, muss dein Zugang außerdem unter „Mein Bereich“ mit deinem Mitgliedseintrag verknüpft sein.";

    public DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    /// <summary>Days on which a general assembly was held, from the meetings and from the resolutions in the register.</summary>
    public async Task<List<DateOnly>> AssembliesAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var meetings = await db.Meetings.AsNoTracking().Where(m => m.Body == ResolutionBody.GeneralAssembly && m.StartsAt <= now).ToListAsync(ct);
        var resolved = await db.Resolutions.AsNoTracking().Where(r => r.Body == ResolutionBody.GeneralAssembly).Select(r => r.Date).Distinct().ToListAsync(ct);
        return meetings.Where(m => m.ClosedAt is not null || m.PresentMemberIds.Count > 0)
            .Select(m => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(m.StartsAt, Vienna).DateTime)).Concat(resolved).Distinct().Order().ToList();
    }

    /// <summary>Names of the auditors whose term covers the fiscal year.</summary>
    public async Task<List<string>> NamesAsync(int year, CancellationToken ct = default)
    {
        var assemblies = await AssembliesAsync(ct);
        var terms = (await db.AuditorTerms.AsNoTracking().OrderBy(t => t.StartsOn).ToListAsync(ct)).Where(t => AuditorRules.Covers(t, year, assemblies)).ToList();
        var ids = terms.Select(t => t.MemberId).ToList();
        var members = await db.Members.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.FullName, ct);
        return terms.DistinctBy(t => t.PersonKey).Select(t => Name(t, members)).Order(StringComparer.CurrentCulture).ToList();
    }

    public static string Name(AuditorTerm t, IReadOnlyDictionary<Guid, string> members) =>
        (t.MemberId is { } id ? members.GetValueOrDefault(id) : t.Name)?.Trim() is { Length: > 0 } name ? name : RetentionService.AnonymisedName;

    /// <summary>
    /// Matches the account to its terms. A member is found through the account link the Präsidium confirmed, never by
    /// address; an external person through the login address, which the identity provider must report as verified.
    /// </summary>
    public async Task<AuditorAccess> AccessAsync(ClaimsPrincipal user, CancellationToken ct = default)
    {
        var subject = user.FindFirst("sub")?.Value;
        var email = user.FindFirst("email")?.Value.Trim().ToLowerInvariant();
        // Stricter than AccountIdentity: without the claim the address counts as not verified.
        var verified = string.Equals(user.FindFirst("email_verified")?.Value, "true", StringComparison.OrdinalIgnoreCase);

        Member? member = null;
        if (!string.IsNullOrEmpty(subject)
            && await db.AccountLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Subject == subject && l.Status == LinkStatus.Confirmed, ct) is { MemberId: { } memberId })
            member = await db.Members.AsNoTracking().FirstOrDefaultAsync(m => m.Id == memberId && m.AnonymisedAt == null, ct);
        if (member is not null && AuditorIndependence.FunctionConflict(member) is not null)
            return AuditorAccess.Refused("Dein Mitgliedseintrag hat eine Funktion im Präsidium. Rechnungsprüfer/innen müssen unabhängig sein; bitte wende dich an das Präsidium.");

        var today = Today;
        var id = member?.Id;
        var address = verified && !string.IsNullOrEmpty(email) ? email : null;
        var terms = await db.AuditorTerms.AsNoTracking()
            .Where(t => t.AnonymisedAt == null && ((id != null && t.MemberId == id) || (address != null && t.MemberId == null && t.Email == address))).ToListAsync(ct);
        if (terms.Count == 0)
        {
            var unverified = address is null && !string.IsNullOrEmpty(email) && await db.AuditorTerms.AnyAsync(t => t.MemberId == null && t.Email == email, ct);
            return AuditorAccess.Refused(unverified
                ? "Die E-Mail-Adresse deines Zugangs ist noch nicht bestätigt. Bitte bestätige sie und melde dich neu an."
                : NoTerm);
        }
        if (terms.Any(t => t.MemberId is null) && await AuditorIndependence.PraesidiumAddressAsync(db, address!, ct))
            return AuditorAccess.Refused("Die E-Mail-Adresse deines Zugangs gehört zu einem Präsidiumsmitglied. Rechnungsprüfer/innen müssen unabhängig sein; bitte wende dich an das Präsidium.");
        terms = terms.Where(t => t.StartsOn <= today).ToList();
        if (terms.Count == 0) return AuditorAccess.Refused("Deine Funktionsperiode als Rechnungsprüfer/in hat noch nicht begonnen.");
        var assemblies = await AssembliesAsync(ct);
        var ranges = terms.Select(t => (First: t.FirstFiscalYear, Last: AuditorRules.LastYear(t, assemblies))).Where(r => r.First <= r.Last).ToList();
        return ranges.Count == 0
            ? AuditorAccess.Refused("Deine Funktionsperiode als Rechnungsprüfer/in wurde beendet, bevor ein Rechnungsjahr zu prüfen war.")
            : new(ranges.Max(r => r.Last), ranges, null);
    }
}
