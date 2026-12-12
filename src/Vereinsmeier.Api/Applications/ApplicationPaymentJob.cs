using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

/// <summary>
/// UC-M-02 without payment: one reminder to the applicant, later the acceptance lapses and nothing is charged.
/// If a matching credit waits for confirmation, the application stays open and the deciders are told once.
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

        if (today >= sentOn.AddDays(o.PaymentLapseDays))
        {
            var waiting = (await suggestions.ForAsync(a, ct)).Count;
            if (waiting == 0)
            {
                a.Status = ApplicationStatus.Lapsed;
                await mails.LapsedAsync(a, ct);
            }
            else
            {
                if (await db.SentMails.AnyAsync(m => m.RelatedId == a.Id && m.Kind == AdmissionMails.PaymentWaitingKind, ct)) return false;
                await mails.PaymentWaitingAsync(a, waiting, ct);
            }
        }
        else if (a.PaymentReminderSentAt is null && today >= sentOn.AddDays(o.PaymentReminderDays))
        {
            a.PaymentReminderSentAt = clock.GetUtcNow();
            await mails.PaymentReminderAsync(a, sentOn.AddDays(o.PaymentLapseDays - 1), ct);
        }
        else
        {
            return false;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
