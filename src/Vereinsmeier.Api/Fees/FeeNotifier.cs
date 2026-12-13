using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

public sealed record NotifyResult(int Sent, int Failed, int WithoutEmail);

/// <summary>Sends fee notices, reminders and loan reminders. Every mail is logged in SentMails.</summary>
public sealed class FeeNotifier(VereinsDb db, IMailSender mail, IOptions<ClubOptions> club, TimeProvider clock, ILogger<FeeNotifier> log)
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");
    private DateOnly Today => ClubTime.Today(clock);

    /// <summary>Notices for all open claims of the year that have not been sent yet.</summary>
    public async Task<NotifyResult> SendNoticesAsync(int year, CancellationToken ct = default)
    {
        var claims = await db.FeeClaims.Where(c => c.Year == year && c.Status == ClaimStatus.Open && c.NotifiedOn == null).ToListAsync(ct);
        int sent = 0, failed = 0, noMail = 0;
        foreach (var c in claims)
        {
            var ok = await SendAsync(c, null, ct);
            if (ok is null) noMail++; else if (ok.Value) { sent++; (c.NotifiedOn, c.UnreachedReportedAt) = (Today, null); } else failed++;
        }
        await db.SaveChangesAsync(ct);
        return new(sent, failed, noMail);
    }

    /// <summary>Daily run: reminders that reached a new level and reminders for overdue loans (at most weekly).</summary>
    public async Task<NotifyResult> DailyAsync(CancellationToken ct = default)
    {
        int sent = 0, failed = 0, noMail = 0;
        var open = await db.FeeClaims.Where(c => c.Status == ClaimStatus.Open && c.NotifiedOn != null).ToListAsync(ct);
        foreach (var action in Dunning.Due(open, Today, club.Value, await Dunning.SkipAsync(db, Today, ct)))
        {
            var ok = await SendAsync(action.Claim, action.Level, ct);
            if (ok is null) noMail++;
            else if (ok.Value) { sent++; Dunning.Record(db, action, Today, byLetter: false, clock.GetUtcNow(), "system"); }
            else failed++;
        }

        var today = Today;
        var loans = await db.Loans.Where(l => l.ReturnedOn == null && l.DueOn < today && (l.LastReminderOn == null || l.LastReminderOn <= today.AddDays(-7)))
            .ToListAsync(ct);
        foreach (var loan in loans)
        {
            var member = await db.Members.FindAsync([loan.MemberId], ct);
            var item = await db.InventoryItems.FindAsync([loan.ItemId], ct);
            if (member is null || item is null || string.IsNullOrWhiteSpace(member.Email)) { noMail++; continue; }
            var t = club.Value.MailTemplates;
            var values = new Dictionary<string, string>
            {
                ["verein"] = club.Value.Name, ["vorname"] = member.FirstName, ["nachname"] = member.LastName,
                ["gegenstand"] = item.Name, ["inventarnummer"] = item.Label,
                ["ausgeliehen"] = loan.LentOn.ToString("dd.MM.yyyy", De), ["rueckgabe"] = loan.DueOn.ToString("dd.MM.yyyy", De),
            };
            var ok = await LoggedAsync(member.Email, MailTemplate.Render(t.LoanReminderSubject, values), MailTemplate.Render(t.LoanReminderBody, values),
                null, "loan-reminder", loan.Id, ct);
            if (ok) { sent++; loan.LastReminderOn = today; } else failed++;
        }
        await db.SaveChangesAsync(ct);
        return new(sent, failed, noMail);
    }

    private async Task<bool?> SendAsync(FeeClaim c, DunningLevelOption? level, CancellationToken ct)
    {
        var member = await db.Members.FindAsync([c.MemberId], ct);
        if (member is null || string.IsNullOrWhiteSpace(member.Email)) return null;
        var pdf = FeeNoticePdf.Render(club.Value, member, c, Today, level);
        var t = club.Value.MailTemplates;
        var values = new Dictionary<string, string>
        {
            ["verein"] = club.Value.Name, ["vorname"] = member.FirstName, ["nachname"] = member.LastName,
            ["jahr"] = c.Year.ToString(CultureInfo.InvariantCulture), ["betrag"] = c.Outstanding.ToString("0.00", De),
            ["faellig"] = c.DueDate.ToString("dd.MM.yyyy", De), ["iban"] = FeeNoticePdf.FormatIban(club.Value.Iban),
            ["verwendungszweck"] = c.Reference, ["stufe"] = level?.Label ?? "",
        };
        var subject = MailTemplate.Render(level is null ? t.FeeNoticeSubject : t.DunningSubject, values);
        var body = MailTemplate.Render(level is null ? t.FeeNoticeBody : string.IsNullOrWhiteSpace(level.Text) ? t.DunningBody : level.Text, values);
        var file = level is null ? $"Beitrag-{c.Year}-{c.Reference}.pdf" : $"Erinnerung-{c.Year}-{c.Reference}.pdf";
        return await LoggedAsync(member.Email, subject, body, (file, pdf), level is null ? "fee-notice" : $"dunning-{level.Level}", c.Id, ct);
    }

    private async Task<bool> LoggedAsync(string to, string subject, string body, (string Name, byte[] Pdf)? attachment, string kind, Guid related, CancellationToken ct)
    {
        var entry = new SentMail { At = clock.GetUtcNow(), To = to, Subject = subject, Kind = kind, RelatedId = related };
        try
        {
            await mail.SendAsync(to, subject, body,
                attachment is { } a ? [(a.Name, a.Pdf, "application/pdf")] : null, ct: ct);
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

/// <summary>Runs the daily reminder job once per day after 08:00 club time.</summary>
public sealed class DailyJobWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<DailyJobWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateOnly? lastRun = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var local = ClubTime.Now(clock);
            var today = DateOnly.FromDateTime(local.DateTime);
            if (local.Hour >= 8 && lastRun != today)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var r = await scope.ServiceProvider.GetRequiredService<FeeNotifier>().DailyAsync(stoppingToken);
                    log.LogInformation("Daily job: {Sent} mails sent, {Failed} failed, {NoMail} without email", r.Sent, r.Failed, r.WithoutEmail);
                    lastRun = today;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Daily job failed");
                }
            }
            await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
        }
    }
}
