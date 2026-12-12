using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

/// <summary>
/// UC-M-02 without payment: one reminder to the applicant, later the acceptance lapses and nothing is charged.
/// Only a credit with the payment reference keeps the application open until somebody confirms it. A credit that matches
/// by name and amount is reported once, from the day of the reminder on, and does not stop the lapse.
/// </summary>
public sealed class ApplicationPaymentJob(VereinsDb db, IOptions<ClubOptions> club, TimeProvider clock, PaymentSuggestions suggestions,
    AdmissionMails mails, ILogger<ApplicationPaymentJob> log) : IDailyMemberJob
{
    public string Name => "application-payments";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var ids = await Unpaid().OrderBy(a => a.PaymentMailSentAt).Select(a => a.Id).ToListAsync(ct);
        var processed = 0;
        foreach (var id in ids)
        {
            try
            {
                if (await ProcessAsync(id, ct)) processed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Payment check of application {Id} failed", id);
            }
            // Own unit of work per application: no leftovers after a failure and no stale head of the audit chain.
            db.ChangeTracker.Clear();
        }
        return processed;
    }

    private IQueryable<MembershipApplication> Unpaid() => db.MembershipApplications
        .Where(a => a.Status == ApplicationStatus.Accepted && a.PaymentMailSentAt != null && a.MembershipFeePaidOn == null);

    private async Task<bool> ProcessAsync(Guid id, CancellationToken ct)
    {
        var o = club.Value.Application;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await MemberNumbers.LockAsync(db, ct);
        // Read under the lock: the payment may have been confirmed in the meantime.
        if (await Unpaid().SingleOrDefaultAsync(a => a.Id == id, ct) is not { } a) return false;
        var sentOn = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(a.PaymentMailSentAt!.Value, clock.LocalTimeZone).DateTime);
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

        var lastDay = sentOn.AddDays(o.PaymentLapseDays - 1);
        if (today < sentOn.AddDays(o.PaymentReminderDays) && today <= lastDay) return false;

        var credits = await suggestions.ForAsync(a, ct);
        var byReference = credits.Count(c => c.ByReference);
        // Same name and amount only: possibly somebody else's money, so it is reported but holds nothing back.
        var unreported = credits.Count > byReference && !await ReportedAsync(a, AdmissionMails.PossiblePaymentKind, ct) ? credits.Count - byReference : 0;

        if (today > lastDay)
        {
            if (byReference == 0)
            {
                a.Status = ApplicationStatus.Lapsed;
                a.ClosedAt = clock.GetUtcNow();
                await mails.LapsedAsync(a, unreported, ct);
            }
            else
            {
                if (await ReportedAsync(a, AdmissionMails.PaymentWaitingKind, ct)) return false;
                await mails.PaymentWaitingAsync(a, byReference, ct);
            }
        }
        else
        {
            if (a.PaymentReminderSentAt is not null && unreported == 0) return false;
            if (a.PaymentReminderSentAt is null)
            {
                a.PaymentReminderSentAt = clock.GetUtcNow();
                await mails.PaymentReminderAsync(a, lastDay, ct);
            }
            if (unreported > 0) await mails.PossiblePaymentAsync(a, unreported, lastDay, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private Task<bool> ReportedAsync(MembershipApplication a, string kind, CancellationToken ct) =>
        db.SentMails.AnyAsync(m => m.RelatedId == a.Id && m.Kind == kind, ct);
}
