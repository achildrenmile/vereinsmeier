using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Offices;

/// <summary>Functions that start or end on a day a person recorded in advance. Nothing ends because a planned end passed.</summary>
public sealed class OfficeSync(VereinsDb db, OfficeDirectory directory)
{
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OfficeService.LockAsync(db, ct);
        var changed = await directory.SyncAsync(ct: ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return changed;
    }
}

/// <summary>
/// Worker role: runs the sync at startup and right after every midnight, club time. It is a worker of its own, so it comes before
/// the daily jobs in the morning and none of them can stop it. After an error it tries again a minute later.
/// </summary>
public sealed class OfficeSyncWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<OfficeSyncWorker> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateOnly? lastRun = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var today = ClubTime.Today(clock);
            if (lastRun != today)
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var changed = await scope.ServiceProvider.GetRequiredService<OfficeSync>().RunAsync(stoppingToken);
                    if (changed > 0) log.LogInformation("Functions in the Präsidium: {Count} members changed with the date", changed);
                    lastRun = today;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Updating the functions in the Präsidium failed");
                }
            await Task.Delay(Interval, stoppingToken);
        }
    }
}

/// <summary>Deletes place of birth, birth date and address of reports that stay open for a long time.</summary>
public sealed class ReportDetailDeletionJob(VereinsDb db, OfficeDirectory directory, IOptions<ClubOptions> club) : IDailyMemberJob
{
    public string Name => "authority-report-details";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OfficeService.LockAsync(db, ct);
        var due = (await db.AuthorityReports.Where(r => r.DetailsSavedAt != null).ToListAsync(ct))
            .Where(r => AuthorityDeadlines.DetailsDeletedOn(r, club.Value.Offices.ReportDetailMonths) <= directory.Today).ToList();
        foreach (var r in due) r.ForgetDetails();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return due.Count;
    }
}

/// <summary>
/// Reminds the Präsidium in time for the agenda: terms about to end, co-options that need a confirmation and the general
/// assembly itself. Once per term and per due date; once a year while no general assembly is known.
/// </summary>
public sealed class OfficeReminderJob(VereinsDb db, PraesidiumMail mail, OfficeDirectory directory, OfficeService offices, IOptions<ClubOptions> club, TimeProvider clock,
    ILogger<OfficeReminderJob> log) : IDailyMemberJob
{
    public const string TermKind = "office-term-reminder";
    public const string AssemblyKind = "general-assembly-reminder";
    /// <summary>A kind of its own, so it never stands in for the reminder of a due date that becomes known later.</summary>
    public const string UnknownAssemblyKind = "general-assembly-unknown-reminder";

    public string Name => "office-reminder";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Two workers at the same time: the second one waits and then sees what was sent.
        await OfficeService.LockAsync(db, ct);
        var today = directory.Today;
        var until = today.AddDays(club.Value.Offices.ReminderDays);
        var assembly = await directory.AssemblyAsync(ct);
        var toElect = await directory.ToElectAsync(until, ct);

        var running = (await db.OfficeTerms.Where(t => t.EndedOn == null).OrderBy(t => t.StartsOn).ToListAsync(ct)).Where(t => OfficeRules.HoldsOn(t, today)).ToList();
        var ending = running.Where(t => t.ReminderSentAt is null && t.PlannedEnd <= until && toElect.Any(x => OfficeFunctions.Same(x.Function, t.Function))).ToList();
        // In time means: a general assembly is planned or due within the reminder period.
        var assemblyNear = assembly.Planned is not null || assembly.Due <= until;
        var unconfirmed = running.Where(t => t is { Appointment: OfficeAppointment.Coopted, ConfirmedOn: null, ConfirmationReminderSentAt: null } && assemblyNear).ToList();
        var assemblyText = offices.AssemblyWarning(assembly, today);
        var (assemblyKind, assemblySubject, since) = assembly.Due is { } due
            ? (AssemblyKind, "Erinnerung: Generalversammlung einberufen", ClubTime.StartOfDay(due.AddDays(-club.Value.Offices.ReminderDays)))
            : (UnknownAssemblyKind, "Erinnerung: Letzte Generalversammlung nicht bekannt", ClubTime.StartOfDay(today.AddYears(-1).AddDays(1)));
        if (assemblyText is not null && await db.SentMails.AnyAsync(m => m.Kind == assemblyKind && m.At >= since, ct)) assemblyText = null;
        if (ending.Count + unconfirmed.Count == 0 && assemblyText is null) return 0;

        var recipients = await mail.AllAsync(ct);
        if (recipients.Count == 0)
        {
            log.LogWarning("Office reminder: no member with a Präsidium function and an address");
            return 0;
        }
        var link = $"Übersicht:\n{mail.Link("/funktionen")}\n\nvereinsmeier";
        // Only the function, never the person: mails leave the app and stay in mailboxes.
        foreach (var t in ending)
        {
            var state = t.PlannedEnd < today ? "ist abgelaufen seit" : "endet am";
            await SendAsync("Erinnerung: Funktionsperiode im Präsidium endet",
                $"Hallo,\n\neine Funktionsperiode als {t.Function} {state} {ClubTime.Text(t.PlannedEnd)}.\n\n"
                + "Bitte setzt die Wahl rechtzeitig auf die Tagesordnung der nächsten Generalversammlung. Die Funktion endet nicht von selbst: "
                + "Wiederwahl, Nachfolge oder Ende trägt eine Person ein.\n\n" + link, TermKind, t.Id);
            t.ReminderSentAt = clock.GetUtcNow();
        }
        foreach (var t in unconfirmed)
        {
            await SendAsync("Erinnerung: Kooptierung braucht eine Bestätigung",
                $"Hallo,\n\ndas Präsidium hat am {ClubTime.Text(t.AppointedOn)} jemanden als {t.Function} kooptiert. Die Bestätigung durch die Generalversammlung ist offen.\n\n"
                + "Bitte setzt sie auf die Tagesordnung der nächsten Generalversammlung.\n\n" + link, TermKind, t.Id);
            t.ConfirmationReminderSentAt = clock.GetUtcNow();
        }
        if (assemblyText is not null)
            await SendAsync(assemblySubject, $"Hallo,\n\n{assemblyText}\n\nSitzungen:\n{mail.Link("/sitzungen")}\n\n" + link, assemblyKind, ClubSettings.SingletonId);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ending.Count + unconfirmed.Count + (assemblyText is null ? 0 : 1);

        async Task SendAsync(string subject, string body, string kind, Guid related)
        {
            foreach (var to in recipients) await mail.QueueAsync(to, subject, body, kind, related, ct: ct);
        }
    }
}

/// <summary>Reminds of open reports 14 days after the event and 7 days before the deadline. After the deadline the dashboard warns every day.</summary>
public sealed class AuthorityReportReminderJob(VereinsDb db, PraesidiumMail mail, OfficeDirectory directory, TimeProvider clock, ILogger<AuthorityReportReminderJob> log) : IDailyMemberJob
{
    public const string Kind = "authority-report-reminder";

    public string Name => "authority-report-reminder";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = directory.Today;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // A report closed at the same moment must not be reminded of.
        await OfficeService.LockAsync(db, ct);
        var due = (await db.AuthorityReports.Where(r => r.Status == AuthorityReportStatus.Open).OrderBy(r => r.DueOn).ToListAsync(ct))
            .Where(r => AuthorityDeadlines.FirstReminderDue(r, today) || AuthorityDeadlines.SecondReminderDue(r, today)).ToList();
        if (due.Count == 0) return 0;
        var recipients = await mail.AllAsync(ct);
        if (recipients.Count == 0)
        {
            log.LogWarning("Authority report reminder: no member with a Präsidium function and an address");
            return 0;
        }
        foreach (var r in due)
        {
            var second = AuthorityDeadlines.SecondReminderDue(r, today);
            var body = $"Hallo,\n\neine Meldung an die Vereinsbehörde ist noch offen: {AuthorityReportService.Title(r)}{(r.Function is null ? "" : $" ({r.Function})")}.\n\n"
                + (r.DueOn is { } d ? (d < today ? $"Die Frist von vier Wochen ist am {ClubTime.Text(d)} abgelaufen.\n\n" : $"Die Frist endet am {ClubTime.Text(d)} (vier Wochen, § 14 VerG).\n\n")
                    : r.Kind == AuthorityReportKind.Departure ? "Diese Meldung ist freiwillig und hat keine Frist. " + AuthorityReportService.DepartureHint + "\n\n"
                    : AuthorityReportService.StatutesWarning + "\n\n")
                + "vereinsmeier meldet nichts selbst. Bitte meldet es der Behörde und tragt Datum und Weg ein.\n\n"
                + $"Meldungen:\n{mail.Link("/funktionen/meldungen")}\n\nvereinsmeier";
            foreach (var to in recipients) await mail.QueueAsync(to, "Erinnerung: Meldung an die Vereinsbehörde offen", body, Kind, r.Id, ct: ct);
            // Both dates passed (recorded late): one mail is enough.
            r.FirstReminderSentAt ??= clock.GetUtcNow();
            if (second) r.SecondReminderSentAt = clock.GetUtcNow();
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return due.Count;
    }
}
