using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

/// <summary>
/// Reminds the contact person (without one the Präsidium) that the yearly review is due: once, then at most every
/// <see cref="PrivacySettings.ReviewReminderMonths"/> month(s) until a review is completed. The mail names no person.
/// </summary>
public sealed class ReviewReminderJob(VereinsDb db, PrivacySettingsService settings, PraesidiumMail mail, TimeProvider clock, ILogger<ReviewReminderJob> log) : IDailyMemberJob
{
    public const string Kind = "privacy-review-reminder";

    public string Name => "privacy-review-reminder";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Two workers at the same time: the second one waits and then sees the mail of the first.
        await PrivacyReviewService.LockAsync(db, ct);
        var last = await PrivacyReviewService.LastCompletedOnAsync(db, ct);
        if (ReviewRules.State(last, today) == ReviewState.Current) return 0;

        // Reminders before the last completion belong to an earlier cycle.
        var since = last is { } l ? ClubTime.StartOfDay(l) : DateTimeOffset.MinValue;
        var lastMail = (await db.SentMails.Where(m => m.Kind == Kind && m.At >= since).OrderByDescending(m => m.At).Select(m => (DateTimeOffset?)m.At).FirstOrDefaultAsync(ct));
        var months = (await PrivacySettingsService.LoadAsync(db, ct)).ReviewReminderMonths;
        if (!ReviewRules.ReminderDue(lastMail is { } at ? ClubTime.Date(at) : null, months, today)) return 0;

        var recipients = await settings.RecipientsAsync(ct);
        if (recipients.Count == 0)
        {
            log.LogWarning("The yearly data protection review is due, but there is nobody to remind");
            return 0;
        }
        var when = last is { } d ? $"Die letzte Jahresprüfung war am {ClubTime.Text(d)}, sie ist seit {ClubTime.Text(ReviewRules.ValidUntil(d))} überfällig." : "Es wurde noch keine Jahresprüfung gemacht.";
        var body = $"Hallo,\n\ndie jährliche Prüfung des Datenschutzes ist fällig. {when}\n\n"
            + "Die Prüfung besteht aus einer Checkliste (Verzeichnis, Dienstleister, Benutzerkonten, Löschungen, Anfragen, Datenschutzinformation, Test der Wiederherstellung) "
            + "und einer kurzen Einschätzung, ob eine Datenschutzbeauftragte oder ein Datenschutzbeauftragter oder eine Folgenabschätzung nötig ist.\n\n"
            + $"Zur Prüfung:\n{mail.Link("/datenschutz/pruefung")}\n\nvereinsmeier";
        foreach (var to in recipients) await mail.QueueAsync(to, "Erinnerung: Jahresprüfung Datenschutz", body, Kind, PrivacySettings.SingletonId, ct: ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return 1;
    }
}
