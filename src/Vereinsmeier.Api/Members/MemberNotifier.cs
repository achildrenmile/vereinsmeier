using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

/// <summary>Mails of the member lifecycle: application notice, welcome mail, exemption proof warnings. Every mail is logged in SentMails.</summary>
public sealed class MemberNotifier(VereinsDb db, IMailSender mail, IOptions<ClubOptions> club, TimeProvider clock, ILogger<MemberNotifier> log)
{
    public const string ApplicationKind = "application-notice";
    public const string WelcomeKind = "welcome";
    public const string ProofWarningKind = "exemption-proof-warning";

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");
    private ClubOptions Club => club.Value;
    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    /// <summary>Notifies the Präsidium about a new application. Returns the number of mails sent.</summary>
    public async Task<int> ApplicationReceivedAsync(Member m, CancellationToken ct = default)
    {
        var recipients = Club.ApplicationNotificationEmails.Count > 0
            ? Club.ApplicationNotificationEmails
            : await db.Members.Where(x => x.Status == MemberStatus.Active && x.PraesidiumFunction != null && x.Email != "")
                .OrderBy(x => x.Number).Select(x => x.Email).ToListAsync(ct);
        var category = Club.FeeCategories.FirstOrDefault(c => c.Key == m.FeeCategory)?.Label ?? m.FeeCategory;
        var body = $"Hallo,\n\nes ist ein neuer Mitgliedsantrag eingegangen:\n\n"
            + $"Name: {m.FullName}\n"
            + (string.IsNullOrWhiteSpace(m.CallSign) ? "" : $"Rufzeichen: {m.CallSign}\n")
            + $"Beitragskategorie: {category}\n"
            + $"Antrag vom: {m.AppliedOn.ToString("dd.MM.yyyy", De)}\n\n"
            + "Über die Aufnahme entscheidet das Präsidium per Beschluss. Der Antrag ist unter „Mitglieder → Anträge“ zu finden.\n\n"
            + "vereinsmeier";
        var sent = 0;
        foreach (var to in recipients.Distinct(StringComparer.OrdinalIgnoreCase))
            if (await LoggedAsync(to, $"Neuer Mitgliedsantrag: {m.FullName}", body, ApplicationKind, m.Id, ct)) sent++;
        await db.SaveChangesAsync(ct);
        return sent;
    }

    /// <summary>Welcome mail to the new member after admission.</summary>
    public async Task<bool> WelcomeAsync(Member m, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(m.Email)) return false;
        var type = m.Type == MemberType.Ordinary ? "ordentliches Mitglied" : "Fördermitglied";
        var body = $"Liebe/r {m.FirstName},\n\n"
            + $"herzlich willkommen bei {Club.Name}! Das Präsidium hat deinen Antrag angenommen. "
            + $"Du bist ab {m.EntryDate?.ToString("dd.MM.yyyy", De)} {type} mit der Mitgliedsnummer {m.Number}.\n\n"
            + "Die Vorschreibung für den Mitgliedsbeitrag bekommst du mit einer eigenen Nachricht.\n\n"
            + $"Wir freuen uns auf dich!\nDas Präsidium von {Club.Name}";
        var ok = await LoggedAsync(m.Email, $"Willkommen bei {Club.Name}", body, WelcomeKind, m.Id, ct);
        await db.SaveChangesAsync(ct);
        return ok;
    }

    /// <summary>
    /// Daily: warns the Kassier about exemption proofs that expire within the warning period.
    /// One warning per member and proof date; a renewed proof is warned again before it expires.
    /// </summary>
    public async Task<int> ExemptionProofWarningsAsync(CancellationToken ct = default)
    {
        var today = Today;
        var candidates = await db.Members.Where(m => m.Status == MemberStatus.Active && m.ExemptionProofUntil != null).ToListAsync(ct);
        var due = candidates.Where(m => MemberLifecycleRules.ProofWarningDue(m, today, Club)).ToList();
        if (due.Count == 0) return 0;

        var recipients = Club.KassierEmails.Count > 0
            ? Club.KassierEmails
            : (await db.Members.Where(x => x.Status == MemberStatus.Active && x.PraesidiumFunction != null && x.Email != "").ToListAsync(ct))
                .Where(x => string.Equals(x.PraesidiumFunction!.Trim(), "Kassier", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Email).ToList();
        if (recipients.Count == 0)
        {
            log.LogWarning("Exemption proof warnings: no Kassier address configured");
            return 0;
        }

        var sent = 0;
        foreach (var m in due)
        {
            // Already warned in the current window? The window moves with a renewed proof date.
            var windowStart = new DateTimeOffset(MemberLifecycleRules.WarningWindowStart(m.ExemptionProofUntil!.Value, Club).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            if (await db.SentMails.AnyAsync(s => s.Kind == ProofWarningKind && s.RelatedId == m.Id && s.Error == null && s.At >= windowStart, ct))
                continue;
            var until = m.ExemptionProofUntil!.Value.ToString("dd.MM.yyyy", De);
            var category = Club.FeeCategories.First(c => c.Key == m.FeeCategory);
            var body = $"Hallo,\n\nder Nachweis für die Beitragskategorie „{category.Label}“ von {m.FullName}"
                + (m.Number is null ? "" : $" (Mitgliedsnummer {m.Number})")
                + $" gilt nur noch bis {until}.\n\n"
                + $"Liegt bis zum nächsten Beitragslauf kein neuer Nachweis vor, wird der normale Beitrag ({FallbackLabel(category)}) vorgeschrieben.\n\n"
                + "vereinsmeier";
            foreach (var to in recipients.Distinct(StringComparer.OrdinalIgnoreCase))
                if (await LoggedAsync(to, $"Nachweis läuft ab: {m.FullName} ({until})", body, ProofWarningKind, m.Id, ct)) sent++;
        }
        await db.SaveChangesAsync(ct);
        return sent;
    }

    private string FallbackLabel(FeeCategoryOption c) =>
        Club.FeeCategories.FirstOrDefault(x => x.Key == c.FallbackKey) is { } f ? $"{f.Label}, {f.Amount.ToString("0.00", De)} €" : c.FallbackKey;

    private async Task<bool> LoggedAsync(string to, string subject, string body, string kind, Guid related, CancellationToken ct)
    {
        var entry = new SentMail { At = clock.GetUtcNow(), To = to, Subject = subject, Kind = kind, RelatedId = related };
        try
        {
            await mail.SendAsync(to, subject, body, ct: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Mail failed ({Kind})", kind);
            entry.Error = ex.Message;
        }
        db.SentMails.Add(entry);
        return entry.Error is null;
    }
}

/// <summary>Runs the daily member job (exemption proof warnings) once per day after 08:00 Vienna time.</summary>
public sealed class MemberDailyJobWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<MemberDailyJobWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var vienna = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");
        DateOnly? lastRun = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var local = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), vienna);
            var today = DateOnly.FromDateTime(local.DateTime);
            if (local.Hour >= 8 && lastRun != today)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var sent = await scope.ServiceProvider.GetRequiredService<MemberNotifier>().ExemptionProofWarningsAsync(stoppingToken);
                    log.LogInformation("Member daily job: {Sent} exemption proof warnings sent", sent);
                    await RunJobsAsync(stoppingToken);
                    lastRun = today;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Member daily job failed");
                }
            }
            await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
        }
    }

    /// <summary>One failing job is logged and does not stop the others; it runs again the next day.</summary>
    private async Task RunJobsAsync(CancellationToken ct)
    {
        int count;
        await using (var scope = scopes.CreateAsyncScope())
            count = scope.ServiceProvider.GetServices<Applications.IDailyMemberJob>().Count();
        for (var i = 0; i < count; i++)
        {
            await using var scope = scopes.CreateAsyncScope();
            var job = scope.ServiceProvider.GetServices<Applications.IDailyMemberJob>().ElementAt(i);
            try
            {
                log.LogInformation("Daily job {Job}: {Count} processed", job.Name, await job.RunAsync(ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Daily job {Job} failed", job.Name);
            }
        }
    }
}
