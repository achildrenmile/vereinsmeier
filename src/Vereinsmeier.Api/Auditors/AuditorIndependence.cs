using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Auditors;

/// <summary>
/// What the app can know about the independence of an auditor. Refused: a current Präsidium function, the configured
/// Kassier addresses and, if the identity provider can be asked, a Präsidium or Kassier role. Warned: traces of such
/// work in a fiscal year to be audited. Everything else has to be checked by a person (ADR 0009).
/// </summary>
public sealed class AuditorIndependence(VereinsDb db, IOptions<ClubOptions> club, ILoginAccounts accounts, ILogger<AuditorIndependence> log)
{
    private static readonly string[] ConflictingRoles = [Roles.Praesident, Roles.Vizepraesident, Roles.Kassier];

    /// <returns>Reason to refuse (null: none found) and whether the roles of the login account could be read.</returns>
    public async Task<(string? Refusal, bool RolesChecked)> CheckNowAsync(Member? member, string? email, CancellationToken ct = default)
    {
        if (member is not null && FunctionConflict(member) is { } conflict) return (conflict, false);
        if (member is not null && await FutureOfficeAsync(db, member, ct) is { } future) return (future, false);
        var address = (member?.Email ?? email ?? "").Trim().ToLowerInvariant();
        if (address != "" && club.Value.KassierEmails.Any(k => string.Equals(k.Trim(), address, StringComparison.OrdinalIgnoreCase)))
            return ("Die E-Mail-Adresse ist als Adresse des Kassiers eingetragen. Rechnungsprüfer/innen müssen unabhängig sein.", false);
        if (member is null && address != "" && await PraesidiumAddressAsync(db, address, ct))
            return ("Die E-Mail-Adresse gehört zu einem Präsidiumsmitglied. Rechnungsprüfer/innen dürfen nicht dem Präsidium angehören.", false);

        if (!accounts.Available) return (null, false);
        // A member is identified by the confirmed link only: the address may be shared within a household.
        var subject = member is null ? null
            : await db.AccountLinks.Where(l => l.MemberId == member.Id && l.Status == LinkStatus.Confirmed).Select(l => l.Subject).FirstOrDefaultAsync(ct);
        if (member is not null && subject is null) return (null, false);
        try
        {
            var roles = await accounts.RolesAsync(subject, address, ct);
            if (roles is null) return (null, false);
            return roles.Any(ConflictingRoles.Contains)
                ? ("Der Zugang dieser Person hat eine Präsidiums- oder Kassier-Rolle. Rechnungsprüfer/innen müssen unabhängig sein.", true)
                : (null, true);
        }
        catch (LoginServiceException ex)
        {
            log.LogWarning("Roles of an auditor could not be read: {Error}", ex.Message);
            return (null, false);
        }
    }

    /// <summary>Elected to the Präsidium, but the term has not started yet.</summary>
    private static async Task<string?> FutureOfficeAsync(VereinsDb db, Member m, CancellationToken ct) =>
        await db.OfficeTerms.Where(t => t.MemberId == m.Id && t.EndedOn == null).OrderBy(t => t.StartsOn).FirstOrDefaultAsync(ct) is { } t
            ? $"{m.FullName} ist für die Funktion „{t.Function}“ im Präsidium bestellt (ab {ClubTime.Text(t.StartsOn)}). Rechnungsprüfer/innen dürfen nicht dem Präsidium angehören."
            : null;

    /// <param name="address">Lower case.</param>
    public static Task<bool> PraesidiumAddressAsync(VereinsDb db, string address, CancellationToken ct = default) =>
        db.Members.AnyAsync(m => m.Status == MemberStatus.Active && m.PraesidiumFunction != null && m.PraesidiumFunction != "" && m.Email.ToLower() == address, ct);

    public static string? FunctionConflict(Member m) => m.Status == MemberStatus.Active && !string.IsNullOrWhiteSpace(m.PraesidiumFunction)
        ? $"{m.FullName} hat die Funktion „{m.PraesidiumFunction}“ im Präsidium. Rechnungsprüfer/innen dürfen nicht dem Präsidium angehören."
        : null;

    /// <summary>Traces of a Präsidium function or of bookkeeping by the member in the fiscal years to be audited.</summary>
    public async Task<List<string>> TracesAsync(Member member, int firstYear, int lastYear, CancellationToken ct = default)
    {
        var from = new DateOnly(firstYear, 1, 1);
        var to = new DateOnly(lastYear, 12, 31);
        var start = ClubTime.StartOfDay(from);
        var end = ClubTime.StartOfDay(to.AddDays(1));
        var result = new List<string>();
        var id = member.Id;

        var functions = (await FunctionsAsync(id, start, end, ct))
            .SelectMany(f => f.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Union(await db.OfficeTerms.Where(t => t.MemberId == id && t.StartsOn <= to && (t.EndedOn == null || t.EndedOn > from)).Select(t => t.Function).ToListAsync(ct)).ToList();
        if (functions.Count > 0) result.Add($"{member.FullName} hatte in diesem Zeitraum die Funktion „{string.Join("“, „", functions)}“.");

        var praesidium = await db.Meetings.AnyAsync(m => m.Body == ResolutionBody.Praesidium && m.StartsAt >= start && m.StartsAt < end && m.PresentMemberIds.Contains(id), ct)
            || await db.CircularResolutions.AnyAsync(c => c.StartedAt >= start && c.StartedAt < end && c.PraesidiumMemberIds.Contains(id), ct);
        if (praesidium) result.Add($"{member.FullName} hat in diesem Zeitraum an Sitzungen oder Umlaufbeschlüssen des Präsidiums teilgenommen.");

        var users = await db.AccountLinks.Where(l => l.MemberId == id && l.Status == LinkStatus.Confirmed).Select(l => l.Username).ToListAsync(ct);
        if (users.Count > 0 && await db.CashEntries.AnyAsync(e => e.Date >= from && e.Date <= to && (users.Contains(e.CreatedBy) || users.Contains(e.ApprovedBy!) || users.Contains(e.CategoryChangedBy!) || users.Contains(e.VoidedBy!)
            || db.ExpenseApprovals.Any(a => a.EntryId == e.Id && users.Contains(a.By))), ct))
            result.Add($"{member.FullName} hat in diesem Zeitraum Buchungen im Kassabuch erfasst oder freigegeben.");
        return result;
    }

    /// <summary>Functions held within the period, from the audit log. Changes made outside the app are not in it.</summary>
    private async Task<List<string>> FunctionsAsync(Guid memberId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var entries = await db.AuditEntries.AsNoTracking()
            .Where(a => a.Entity == nameof(Member) && a.EntityId == memberId && a.At < end && a.Changes.Contains("\"PraesidiumFunction\"")).OrderBy(a => a.Id).ToListAsync(ct);
        var held = new List<string>();
        string? current = null;
        foreach (var e in entries)
        {
            using var doc = JsonDocument.Parse(e.Changes);
            if (!doc.RootElement.TryGetProperty(nameof(Member.PraesidiumFunction), out var change) || change.GetArrayLength() != 2) continue;
            if (e.At >= start && (change[0].GetString() ?? current) is { Length: > 0 } before && before != AuditRedaction.Placeholder) held.Add(before);
            current = change[1].GetString();
        }
        if (current is { Length: > 0 }) held.Add(current);
        return held.Distinct().ToList();
    }
}
