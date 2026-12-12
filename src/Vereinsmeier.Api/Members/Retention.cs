using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

/// <summary>UC-M-07: when personal data and the personal parts of financial records may be anonymised.</summary>
public static class RetentionRules
{
    /// <summary>BAO § 132 requires seven years; a configured shorter period is ignored.</summary>
    public const int MinFinancialYears = 7;

    /// <summary>
    /// Date from which the personal data of a former member or rejected applicant is anonymised:
    /// the exit (or rejection) date plus the retention months. Null while the person is an applicant or member.
    /// AddMonths clamps to the month end (31 Aug + 6 months = 28/29 Feb).
    /// </summary>
    public static DateOnly? PersonalDataDueOn(MemberStatus status, DateOnly? exitDate, DateOnly? rejectedOn, int months)
    {
        DateOnly? from = status switch
        {
            MemberStatus.Left => exitDate,
            MemberStatus.Rejected => rejectedOn,
            _ => null,
        };
        return from?.AddMonths(Math.Max(0, months));
    }

    /// <summary>
    /// Financial records are kept for the configured years from the end of the calendar year they belong to
    /// (BAO § 132); the personal parts may be removed from 1 January of the year after.
    /// A booking of 15 Mar 2026 is kept until 31 Dec 2033 and anonymised from 1 Jan 2034.
    /// </summary>
    public static DateOnly FinancialDueOn(DateOnly recordDate, int years) =>
        new(recordDate.Year + Math.Max(MinFinancialYears, years) + 1, 1, 1);

    public static bool IsDue(DateOnly? dueOn, DateOnly today) => dueOn is { } d && today >= d;
}

public sealed record RetentionCandidate(Guid MemberId, int? Number, string Name, string Status, DateOnly? ReferenceDate,
    DateOnly DueOn, string Action, bool Due, int Records, string? BlockedBy);

public sealed record RetentionRunResult(int MembersAnonymised, int FinancialRecordsAnonymised, int Blocked);

/// <summary>
/// Anonymises former members after the retention period. Personal data (name, contact, address, birth date, call sign)
/// is removed from the member record, the mail log and the account link; fee claims, bookings and amounts stay.
/// The personal parts of bank lines and cash entries (payer name, IBAN, remittance text) stay for the BAO period
/// and are removed afterwards. The online application of the member is deleted with its mails and proof file; its
/// payments live on in the cash book. Every anonymisation writes an audit entry that names the fields but not their old values.
/// </summary>
public sealed class RetentionService(VereinsDb db, TimeProvider clock, IOptions<ClubOptions> club, ILogger<RetentionService> log, IFileStore? files = null)
{
    public const string AnonymisedName = "Anonymisiert";
    public const string AnonymisedBookingText = "Mitgliedsbeitrag (anonymisiert)";
    public const string AnonymisedCourseText = "Kursgebühr (anonymisiert)";
    public const string ActionPersonal = "personal";
    public const string ActionFinancial = "financial";

    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    /// <summary>What the daily job would anonymise today, plus what becomes due within <paramref name="aheadDays"/>.</summary>
    public async Task<List<RetentionCandidate>> PreviewAsync(int aheadDays = 0, CancellationToken ct = default)
    {
        var today = Today;
        var horizon = today.AddDays(Math.Max(0, aheadDays));
        var result = new List<RetentionCandidate>();

        foreach (var (m, reference, due) in await PersonalCandidatesAsync(horizon, ct))
            result.Add(new(m.Id, m.Number, m.FullName, m.Status.ToString(), reference, due, ActionPersonal, RetentionRules.IsDue(due, today),
                1, await BlockerAsync(m, ct)));

        foreach (var group in (await FinancialRecordsAsync(horizon, ct)).GroupBy(r => r.Member))
        {
            var m = group.Key;
            var due = group.Min(r => r.DueOn);
            result.Add(new(m.Id, m.Number, m.FullName, m.Status.ToString(), m.ExitDate, due, ActionFinancial, RetentionRules.IsDue(due, today),
                group.Count(r => r.DueOn <= horizon), null));
        }
        return result.OrderBy(r => r.DueOn).ThenBy(r => r.Number).ToList();
    }

    /// <summary>Daily job: anonymises everything that is due and not blocked.</summary>
    public async Task<RetentionRunResult> RunAsync(CancellationToken ct = default)
    {
        var today = Today;
        int members = 0, blocked = 0, records = 0;
        foreach (var (m, _, _) in await PersonalCandidatesAsync(today, ct))
        {
            if (await BlockerAsync(m, ct) is { } reason)
            {
                log.LogInformation("Retention: member {Id} not anonymised: {Reason}", m.Id, reason);
                blocked++;
                continue;
            }
            await AnonymiseMemberAsync(m, ct);
            members++;
        }

        foreach (var r in await FinancialRecordsAsync(today, ct))
        {
            AuditRedaction.Mark(r.Entity);
            switch (r.Entity)
            {
                case BankTransaction t:
                    t.CounterpartyName = null;
                    t.CounterpartyIban = null;
                    t.RemittanceInfo = null;
                    break;
                case Cash.CashEntry e:
                    e.Counterparty = null;
                    e.Text = e.ApplicationId is null ? AnonymisedBookingText : AnonymisedCourseText;
                    break;
            }
            records++;
        }
        await db.SaveChangesAsync(ct);
        return new(members, records, blocked);
    }

    private async Task AnonymiseMemberAsync(Member m, CancellationToken ct)
    {
        var oldEmail = m.Email;
        var proofs = new List<string>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        AuditRedaction.Mark(m);
        m.FirstName = AnonymisedName;
        m.LastName = "";
        m.Email = "";
        m.Phone = null;
        m.CallSign = null;
        m.BirthDate = null;
        m.Street = null;
        m.PostalCode = null;
        m.City = null;
        m.PraesidiumFunction = null;
        m.HouseholdHeadId = null;
        m.ExemptionProofUntil = null;
        m.AnonymisedAt = clock.GetUtcNow();

        foreach (var link in await db.AccountLinks.Where(l => l.MemberId == m.Id).ToListAsync(ct))
        {
            AuditRedaction.Mark(link);
            db.AccountLinks.Remove(link);
        }
        foreach (var a in await db.MembershipApplications.Include(a => a.Household).Include(a => a.Declarations).AsSplitQuery()
            .Where(a => a.MemberId == m.Id).ToListAsync(ct))
        {
            await db.SentMails.Where(s => s.RelatedId == a.Id).ExecuteDeleteAsync(ct);
            await db.OutboxMails.Where(o => o.RelatedId == a.Id).ExecuteDeleteAsync(ct);
            if (a.ProofStorageKey is not null) proofs.Add(a.ProofStorageKey);
            AuditRedaction.Mark(a);
            db.MembershipApplications.Remove(a);
        }
        // Household members outlive the applicant's record and the other way round: only this person's entry goes.
        db.ApplicationPersons.RemoveRange(await db.ApplicationPersons.Where(p => p.MemberId == m.Id).ToListAsync(ct));
        foreach (var d in await db.Declarations.Where(d => d.MemberId == m.Id).ToListAsync(ct))
        {
            AuditRedaction.Mark(d);
            db.Declarations.Remove(d);
        }
        foreach (var i in await db.OnboardingItems.Where(i => i.MemberId == m.Id).ToListAsync(ct))
        {
            AuditRedaction.Mark(i);
            db.OnboardingItems.Remove(i);
        }
        if (oldEmail != "")
        {
            // A household may share one address: then only the mails about this person lose the recipient.
            var shared = await db.Members.AnyAsync(o => o.Id != m.Id && o.Email == oldEmail, ct);
            var related = await db.FeeClaims.Where(c => c.MemberId == m.Id).Select(c => c.Id)
                .Concat(db.Loans.Where(l => l.MemberId == m.Id).Select(l => l.Id)).ToListAsync(ct);
            related.Add(m.Id);
            await db.SentMails.Where(s => s.To == oldEmail && (!shared || (s.RelatedId != null && related.Contains(s.RelatedId.Value))))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.To, ""), ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (files is not null)
            foreach (var key in proofs) await files.DeleteAsync(key, ct);
    }

    private async Task<List<(Member Member, DateOnly? Reference, DateOnly DueOn)>> PersonalCandidatesAsync(DateOnly horizon, CancellationToken ct)
    {
        var months = club.Value.PersonalDataRetentionMonths;
        var people = await db.Members
            .Where(m => m.AnonymisedAt == null && (m.Status == MemberStatus.Left || m.Status == MemberStatus.Rejected))
            .ToListAsync(ct);
        var resolutionIds = people.Where(m => m.Status == MemberStatus.Rejected && m.ExitResolutionId != null).Select(m => m.ExitResolutionId!.Value).ToList();
        var decided = await db.Resolutions.Where(r => resolutionIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Date, ct);

        var result = new List<(Member, DateOnly?, DateOnly)>();
        foreach (var m in people)
        {
            // A rejected application counts from the rejection resolution; without one from the application date.
            DateOnly? rejectedOn = m.ExitResolutionId is { } rid && decided.TryGetValue(rid, out var d) ? d : m.AppliedOn;
            var reference = m.Status == MemberStatus.Left ? m.ExitDate : rejectedOn;
            if (RetentionRules.PersonalDataDueOn(m.Status, m.ExitDate, rejectedOn, months) is { } due && due <= horizon)
                result.Add((m, reference, due));
        }
        return result;
    }

    /// <summary>Open debts and unreturned items must be settled before the person can be anonymised.</summary>
    private async Task<string?> BlockerAsync(Member m, CancellationToken ct)
    {
        if (await db.FeeClaims.AnyAsync(c => c.MemberId == m.Id && c.Status == ClaimStatus.Open && c.Amount > c.PaidAmount, ct))
            return "Offene Beitragsforderung";
        if (await db.Loans.AnyAsync(l => l.MemberId == m.Id && l.ReturnedOn == null, ct))
            return "Nicht zurückgegebener Gegenstand";
        return null;
    }

    private sealed record FinancialRecord(Member Member, object Entity, DateOnly DueOn);

    /// <summary>Bank lines and cash entries of anonymised members that still carry personal data and whose BAO period ends by the horizon.</summary>
    private async Task<List<FinancialRecord>> FinancialRecordsAsync(DateOnly horizon, CancellationToken ct)
    {
        var years = club.Value.FinancialRetentionYears;
        var members = await db.Members.Where(m => m.AnonymisedAt != null).ToDictionaryAsync(m => m.Id, ct);
        if (members.Count == 0) return [];
        var ids = members.Keys.ToList();
        var claims = await db.FeeClaims.Where(c => ids.Contains(c.MemberId)).Select(c => new { c.Id, c.MemberId }).ToDictionaryAsync(c => c.Id, c => c.MemberId, ct);
        var claimIds = claims.Keys.ToList();

        var txs = await db.BankTransactions
            .Where(t => t.MatchedClaimId != null && claimIds.Contains(t.MatchedClaimId.Value)
                && (t.CounterpartyName != null || t.CounterpartyIban != null || t.RemittanceInfo != null))
            .ToListAsync(ct);
        var entries = await db.CashEntries
            .Where(e => e.FeeClaimId != null && claimIds.Contains(e.FeeClaimId.Value) && (e.Counterparty != null || e.Text != AnonymisedBookingText))
            .ToListAsync(ct);

        var result = new List<FinancialRecord>();
        foreach (var t in txs)
            if (RetentionRules.FinancialDueOn(t.BookingDate, years) is var due && due <= horizon)
                result.Add(new(members[claims[t.MatchedClaimId!.Value]], t, due));
        foreach (var e in entries)
            if (RetentionRules.FinancialDueOn(e.Date, years) is var due && due <= horizon)
                result.Add(new(members[claims[e.FeeClaimId!.Value]], e, due));

        // Payments of an application: the application is deleted when its member is anonymised, so a line that points to
        // a missing application belongs to such a member. Who it was is not known any more.
        var unknown = new Member { Id = Guid.Empty, FirstName = AnonymisedName, Status = MemberStatus.Left };
        foreach (var t in await db.BankTransactions
            .Where(t => t.MatchedApplicationId != null && !db.MembershipApplications.Any(a => a.Id == t.MatchedApplicationId)
                && (t.CounterpartyName != null || t.CounterpartyIban != null || t.RemittanceInfo != null)).ToListAsync(ct))
            if (RetentionRules.FinancialDueOn(t.BookingDate, years) is var due && due <= horizon)
                result.Add(new(unknown, t, due));
        foreach (var e in await db.CashEntries
            .Where(e => e.ApplicationId != null && !db.MembershipApplications.Any(a => a.Id == e.ApplicationId)
                && (e.Counterparty != null || e.Text != AnonymisedCourseText)).ToListAsync(ct))
            if (RetentionRules.FinancialDueOn(e.Date, years) is var due && due <= horizon)
                result.Add(new(unknown, e, due));
        return result;
    }
}

/// <summary>Runs the retention job once per day after 03:00 Vienna time (worker role).</summary>
public sealed class RetentionWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<RetentionWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var vienna = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");
        DateOnly? lastRun = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var local = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), vienna);
            var today = DateOnly.FromDateTime(local.DateTime);
            if (local.Hour >= 3 && lastRun != today)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var r = await scope.ServiceProvider.GetRequiredService<RetentionService>().RunAsync(stoppingToken);
                    log.LogInformation("Retention job: {Members} members and {Records} financial records anonymised, {Blocked} blocked",
                        r.MembersAnonymised, r.FinancialRecordsAnonymised, r.Blocked);
                    lastRun = today;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Retention job failed");
                }
            }
            await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
        }
    }
}
