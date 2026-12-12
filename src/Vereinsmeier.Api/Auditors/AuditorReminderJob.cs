using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Auditors;

/// <summary>
/// Reminds the Präsidium once per term before it ends, early enough for the agenda of the general assembly. A person
/// who already has a following term is left out.
/// </summary>
public sealed class AuditorReminderJob(VereinsDb db, PraesidiumMail mail, AuditorDirectory directory, IOptions<ClubOptions> club, TimeProvider clock,
    ILogger<AuditorReminderJob> log) : IDailyMemberJob
{
    public const string Kind = "auditor-term-reminder";
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    public string Name => "auditor-term-reminder";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = directory.Today;
        var assemblies = await directory.AssembliesAsync(ct);
        var all = await db.AuditorTerms.Where(t => t.AnonymisedAt == null).OrderBy(t => t.StartsOn).ToListAsync(ct);
        var due = all.Where(t => t.ReminderSentAt is null && t.EndedOn is null && AuditorRules.InForce(t, today, assemblies)
            && AuditorRules.LastDay(t, assemblies).AddDays(-club.Value.Auditors.ReminderDays) <= today
            && !all.Any(x => x.PersonKey == t.PersonKey && x.StartsOn > t.StartsOn)).ToList();
        if (due.Count == 0) return 0;
        var recipients = await mail.AllAsync(ct);
        if (recipients.Count == 0)
        {
            log.LogWarning("Auditor term reminder: no member with a Präsidium function and an address");
            return 0;
        }
        var ids = due.Select(t => t.MemberId).ToList();
        var names = await db.Members.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.FullName, ct);
        foreach (var t in due)
        {
            var hint = AuditorService.ChangeHint(AuditorRules.ConsecutiveTerms(t, all, assemblies), club.Value.Auditors.ChangeHintAfterTerms, endsSoon: true);
            var body = $"Hallo,\n\ndie Funktionsperiode von {AuditorDirectory.Name(t, names)} als Rechnungsprüfer/in endet am "
                + $"{AuditorRules.LastDay(t, assemblies).ToString("dd.MM.yyyy", De)}.\n\n"
                + "Bitte setzt die Wahl der Rechnungsprüfer/innen rechtzeitig auf die Tagesordnung der nächsten Generalversammlung. "
                + "Das Vereinsgesetz verlangt mindestens zwei (§ 5 Abs. 5 VerG); eine Wiederwahl ist möglich, soweit die Statuten nichts anderes sagen.\n\n"
                + (hint is null ? "" : hint + "\n\n")
                + $"Übersicht:\n{mail.Link("/rechnungspruefer")}\n\nvereinsmeier";
            // No name in the subject: the mail log keeps it after the term was anonymised.
            foreach (var to in recipients)
                await mail.QueueAsync(to, "Erinnerung: Funktionsperiode der Rechnungsprüfung endet", body, Kind, t.Id, ct: ct);
            t.ReminderSentAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }
        return due.Count;
    }
}
