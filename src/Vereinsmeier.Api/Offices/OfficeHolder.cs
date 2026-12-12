using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Offices;

/// <summary>
/// The member a signed-in account acts for and the functions from the terms of one day. The login role opens the pages;
/// it does not make anybody Präsident (ADR 0012).
/// </summary>
/// <param name="MemberId">Null without a confirmed link to an active member.</param>
/// <param name="Functions">Login roles that belong to the functions held on that day, see <see cref="OfficeFunctionOption.Role"/>.</param>
/// <param name="Notice">What is missing and what to do about it; null if the person holds a function.</param>
public sealed record OfficeHolder(Guid? MemberId, IReadOnlyCollection<string> Functions, string? Notice)
{
    public static async Task<OfficeHolder> FindAsync(VereinsDb db, OfficeOptions options, string? account, DateOnly day, CancellationToken ct = default)
    {
        var link = string.IsNullOrEmpty(account) ? null : await db.AccountLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Subject == account, ct);
        if (link is { Status: LinkStatus.Pending })
            return new(null, [], "Die Verknüpfung deines Zugangs mit deinem Mitgliedseintrag ist angefragt, aber noch nicht bestätigt. Das geht unter „Zugänge & DSGVO“.");
        if (link is not { Status: LinkStatus.Confirmed, MemberId: { } id } || !await db.Members.AnyAsync(m => m.Id == id && m.Status == MemberStatus.Active, ct))
            return new(null, [], "Dein Zugang ist nicht mit einem aktiven Mitgliedseintrag verknüpft. Öffne „Mein Bereich“ und klick auf „Verknüpfung anfragen“. "
                + "Bestätigt wird die Anfrage unter „Zugänge & DSGVO“.");
        var held = (await db.OfficeTerms.AsNoTracking().Where(t => t.MemberId == id && !t.EndedWhenRecorded).ToListAsync(ct))
            .Where(t => OfficeRules.HoldsOn(t, day)).Select(t => t.Function).ToList();
        if (held.Count == 0)
            return new(id, [], "Zu deinem Mitgliedseintrag ist keine laufende Funktionsperiode eingetragen. Das geht unter „Funktionen & Meldungen“.");
        return new(id, options.Functions.Where(f => f.Role is not null && held.Any(h => OfficeFunctions.Same(h, f.Name))).Select(f => f.Role!).ToList(), null);
    }
}
