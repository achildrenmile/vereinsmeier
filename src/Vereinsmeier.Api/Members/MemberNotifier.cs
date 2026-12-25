using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

/// <summary>Mails of the member lifecycle: welcome mail, exemption proof warnings. Every mail is logged in SentMails.</summary>
public sealed class MemberNotifier(VereinsDb db, IMailSender mail, IOptions<ClubOptions> club, TimeProvider clock, ILogger<MemberNotifier> log)
{
    public const string WelcomeKind = "welcome";
    public const string ProofWarningKind = "exemption-proof-warning";

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");
    private ClubOptions Club => club.Value;
    private DateOnly Today => ClubTime.Today(clock);

    /// <summary>Welcome mail to the new member after admission.</summary>
    public async Task<bool> WelcomeAsync(Member m, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(m.Email)) return false;
        var body = $"Liebe/r {m.FirstName},\n\n"
            + $"herzlich willkommen bei {Club.Name}! Das Präsidium hat deinen Antrag angenommen. "
            + $"Du bist ab {m.EntryDate?.ToString("dd.MM.yyyy", De)} {MemberTypes.Label(m.Type)} mit der Mitgliedsnummer {m.Number}.\n\n"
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
            : (await Offices.OfficeDirectory.PraesidiumAsync(db, Club.Offices, Today, ct)).Where(x => x.Email != "")
                .Where(x => Offices.OfficeFunctions.Has(x.PraesidiumFunction, "Kassier"))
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
            var windowStart = ClubTime.StartOfDay(MemberLifecycleRules.WarningWindowStart(m.ExemptionProofUntil!.Value, Club));
            if (await db.SentMails.AnyAsync(s => s.Kind == ProofWarningKind && s.RelatedId == m.Id && s.Error == null && s.At >= windowStart, ct))
                continue;
            var until = m.ExemptionProofUntil!.Value.ToString("dd.MM.yyyy", De);
            var category = Club.FeeCategories.First(c => c.Key == m.FeeCategory);
            var body = $"Hallo,\n\nder Nachweis für die Beitragskategorie „{category.Label}“ von {m.FullName}"
                + (m.Number is null ? "" : $" (Mitgliedsnummer {m.Number})")
                + $" gilt nur noch bis {until}.\n\n"
                + $"Liegt bis zum nächsten Beitragslauf kein neuer Nachweis vor, wird der normale Beitrag ({FallbackLabel(category)}) vorgeschrieben. "
                + "Einen neuen Nachweis trägt das Präsidium beim Mitglied unter „Beitragskategorie“ ein.\n\n"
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
            log.LogWarning("Mail failed ({Kind}): {Error}", kind, LogText.Describe(ex));
            entry.Error = ex.Message;
        }
        db.SentMails.Add(entry);
        return entry.Error is null;
    }
}

/// <summary>
/// Worker role: completes the voluntary exits whose date has come, at startup and right after every midnight, club time (UC-M-05).
/// After an error it tries again a minute later.
/// </summary>
public sealed class ExitWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ExitWorker> log) : BackgroundService
{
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
                    var count = await scope.ServiceProvider.GetRequiredService<MemberService>().CompleteExitsAsync(stoppingToken);
                    if (count > 0) log.LogInformation("Exits that took effect: {Count}", count);
                    lastRun = today;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Completing the exits failed");
                }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}

/// <summary>
/// Which daily jobs are still open. Each one runs once a day from <see cref="FirstHour"/> on; one that failed runs again after
/// <see cref="RetryAfter"/> on the same day, the others do not.
/// </summary>
public sealed class DailyRuns
{
    public const int FirstHour = 8;
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);
    private readonly Dictionary<int, (DateOnly Day, DateTimeOffset? Retry)> runs = [];

    /// <param name="now">Club time.</param>
    public bool IsDue(int job, DateTimeOffset now) => now.Hour >= FirstHour
        && (!runs.TryGetValue(job, out var last) || last.Day != DateOnly.FromDateTime(now.DateTime) || last.Retry <= now);

    public void Finished(int job, DateTimeOffset now, bool ok) => runs[job] = (DateOnly.FromDateTime(now.DateTime), ok ? null : now + RetryAfter);
}

/// <summary>Runs the daily jobs once per day after 08:00 club time: the exemption proof warnings and every <see cref="Applications.IDailyMemberJob"/>.</summary>
public sealed class MemberDailyJobWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<MemberDailyJobWorker> log) : BackgroundService
{
    private readonly DailyRuns runs = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunDueAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "The daily jobs could not be started");
            }
            await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
        }
    }

    /// <summary>One failing job is logged and does not stop the others.</summary>
    public async Task RunDueAsync(CancellationToken ct)
    {
        int count;
        await using (var scope = scopes.CreateAsyncScope())
            count = scope.ServiceProvider.GetServices<Applications.IDailyMemberJob>().Count();
        // -1: the exemption proof warnings.
        for (var i = -1; i < count; i++)
        {
            var now = ClubTime.Now(clock);
            if (!runs.IsDue(i, now)) continue;
            var name = "exemption-proof-warnings";
            var ok = false;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var job = i < 0 ? null : scope.ServiceProvider.GetServices<Applications.IDailyMemberJob>().ElementAt(i);
                name = job?.Name ?? name;
                var processed = job is null ? await scope.ServiceProvider.GetRequiredService<MemberNotifier>().ExemptionProofWarningsAsync(ct) : await job.RunAsync(ct);
                log.LogInformation("Daily job {Job}: {Count} processed", name, processed);
                ok = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogError(ex, "Daily job {Job} failed", name);
            }
            runs.Finished(i, now, ok);
        }
    }
}
