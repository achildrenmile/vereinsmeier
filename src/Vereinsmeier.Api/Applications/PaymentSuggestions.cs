using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

/// <param name="Difference">Amount of the credit minus the open amount; negative: too little was paid.</param>
public sealed record PaymentSuggestion(Guid TransactionId, DateOnly BookingDate, decimal Amount, string? CounterpartyName, string? RemittanceInfo,
    bool ByReference, decimal Difference);

/// <summary>
/// What is still expected on the bank account for an application: unpaid parts, and parts that were recorded as
/// paid by bank before the statement was imported ("unlinked"). The latter are linked later, never paid twice.
/// </summary>
/// <param name="UnlinkedMembership">Recorded bank payment of the membership fee without an imported bank line.</param>
public sealed record PaymentState(decimal OpenMembership, decimal OpenCourse, FeePayment? UnlinkedMembership, decimal UnlinkedCourse)
{
    public decimal ExpectedMembership => OpenMembership + (UnlinkedMembership?.Amount ?? 0);
    public decimal ExpectedCourse => OpenCourse + UnlinkedCourse;
    public decimal Expected => ExpectedMembership + ExpectedCourse;
}

/// <summary>Suggests imported credits for applications (UC-M-02). It only reads: a person confirms every payment.</summary>
public sealed class PaymentSuggestions(VereinsDb db, TimeProvider clock)
{
    public async Task<List<PaymentSuggestion>> ForAsync(MembershipApplication a, CancellationToken ct = default)
    {
        var state = (await StatesAsync([a], ct))[a.Id];
        return Match(a, state, await CreditsAsync(ct));
    }

    /// <summary>Number of suggested credits per application; applications without one are left out.</summary>
    public async Task<Dictionary<Guid, int>> CountSuggestionsAsync(CancellationToken ct = default)
    {
        var credits = await CreditsAsync(ct);
        if (credits.Count == 0) return [];
        var applications = await db.MembershipApplications.AsNoTracking().Where(a => a.Status == ApplicationStatus.Accepted
            || (a.Status == ApplicationStatus.Completed
                && ((a.CourseFee > 0 && !db.CashEntries.Any(e => e.ApplicationId == a.Id))
                    || db.FeePayments.Any(p => p.Kind == PaymentKind.Bank && p.BankTransactionId == null
                        && db.FeeClaims.Any(c => c.Id == p.ClaimId && c.MemberId == a.MemberId && c.Year == a.FeeYear))))).ToListAsync(ct);
        var states = await StatesAsync(applications, ct);
        return applications.Select(a => (a.Id, Count: Match(a, states[a.Id], credits).Count)).Where(x => x.Count > 0).ToDictionary(x => x.Id, x => x.Count);
    }

    public async Task<Dictionary<Guid, PaymentState>> StatesAsync(IReadOnlyCollection<MembershipApplication> applications, CancellationToken ct = default)
    {
        var completed = applications.Where(a => a is { Status: ApplicationStatus.Completed, MemberId: not null }).ToList();
        var ids = completed.Select(a => a.Id).ToList();
        var memberIds = completed.Select(a => a.MemberId!.Value).ToList();
        var claims = await db.FeeClaims.Where(c => memberIds.Contains(c.MemberId)).ToListAsync(ct);
        var claimIds = claims.Select(c => c.Id).ToList();
        var payments = await db.FeePayments.Where(p => claimIds.Contains(p.ClaimId)).ToListAsync(ct);
        var credits = await db.BankTransactions.Where(t => t.MatchedApplicationId != null && ids.Contains(t.MatchedApplicationId.Value)).ToListAsync(ct);
        var courseLines = (await db.CashEntries.Where(e => e.ApplicationId != null && ids.Contains(e.ApplicationId.Value))
            .Select(e => e.ApplicationId!.Value).ToListAsync(ct)).ToHashSet();

        return applications.ToDictionary(a => a.Id, a =>
        {
            if (a.Status == ApplicationStatus.Accepted) return new PaymentState(a.MembershipFee, a.CourseFee, null, 0);
            if (a.Status != ApplicationStatus.Completed) return new PaymentState(0, 0, null, 0);
            var claim = claims.FirstOrDefault(c => c.MemberId == a.MemberId && c.Year == a.FeeYear);
            var recorded = payments.Where(p => p.ClaimId == claim?.Id).ToList();
            var open = a.CourseName is not null && a.CourseFeePaidOn is null ? a.CourseFee : 0;
            decimal unlinkedCourse = 0;
            if (a.CourseFeePaidOn is not null && !courseLines.Contains(a.Id))
            {
                // Without a cash book line (no main bank account, closed year) the bank line itself shows that the course part arrived:
                // it is what the linked credits hold beyond the membership fee.
                var linked = credits.Where(t => t.MatchedApplicationId == a.Id).ToList();
                var membership = (claim?.PaidAmount ?? 0) - recorded.Sum(p => p.Amount)
                    + recorded.Where(p => linked.Any(t => t.Id == p.BankTransactionId)).Sum(p => p.Amount);
                if (linked.Sum(t => t.Amount) - membership <= 0) unlinkedCourse = a.CourseFee;
            }
            return new PaymentState(0, open, recorded.FirstOrDefault(p => p is { Kind: PaymentKind.Bank, BankTransactionId: null }), unlinkedCourse);
        });
    }

    private Task<List<BankTransaction>> CreditsAsync(CancellationToken ct) =>
        db.BankTransactions.AsNoTracking().Where(BankCredits.Unassigned).OrderBy(t => t.BookingDate).ToListAsync(ct);

    /// <summary>By reference, or by an expected amount plus the last name; the latter only from the day of the application on.</summary>
    private List<PaymentSuggestion> Match(MembershipApplication a, PaymentState state, IEnumerable<BankTransaction> credits)
    {
        if (state.Expected == 0) return [];
        var reference = FeeRules.Normalize(a.Reference);
        var lastName = FeeRules.Normalize(a.LastName);
        var submitted = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(a.SubmittedAt, clock.LocalTimeZone).DateTime);
        decimal[] amounts = [state.Expected, state.ExpectedMembership, state.ExpectedCourse];
        var result = new List<PaymentSuggestion>();
        foreach (var t in credits)
        {
            var text = FeeRules.Normalize(t.RemittanceInfo);
            var byReference = reference != "" && text.Contains(reference);
            var byName = amounts.Contains(t.Amount) && lastName.Length > 1 && t.BookingDate >= submitted
                && (FeeRules.Normalize(t.CounterpartyName).Contains(lastName) || text.Contains(lastName));
            if (byReference || byName)
                result.Add(new(t.Id, t.BookingDate, t.Amount, t.CounterpartyName, t.RemittanceInfo, byReference, t.Amount - state.Expected));
        }
        return result.OrderByDescending(s => s.ByReference).ThenBy(s => s.BookingDate).ToList();
    }
}
