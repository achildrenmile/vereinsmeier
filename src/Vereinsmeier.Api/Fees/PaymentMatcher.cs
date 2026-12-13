using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Fees;

public enum MatchKind { Reference, AmountAndName }

public sealed record MatchResult(BankTransaction Transaction, FeeClaim Claim, MatchKind Kind);

/// <summary>
/// Matches incoming bank credits to open fee claims: first by payment reference in the remittance text,
/// then by exact outstanding amount plus member name in the counterparty name, only if unique.
/// Everything else stays for manual assignment. Credits that belong to a membership application, or that
/// carry the payment reference of one, are never matched to a claim; nor are credits that name a written-off claim.
/// </summary>
public static class PaymentMatcher
{
    public static List<MatchResult> Match(
        IEnumerable<BankTransaction> transactions,
        IReadOnlyCollection<FeeClaim> openClaims,
        IReadOnlyDictionary<Guid, Member> members,
        IReadOnlyCollection<string>? applicationReferences = null,
        IReadOnlyCollection<string>? writtenOffReferences = null)
    {
        var reserved = (applicationReferences ?? []).Concat(writtenOffReferences ?? []).Select(FeeRules.Normalize).Where(r => r != "").ToList();
        var results = new List<MatchResult>();
        var taken = new HashSet<Guid>();

        foreach (var tx in transactions.Where(t => t.Amount > 0 && t.MatchedClaimId is null && t.MatchedApplicationId is null && !t.Ignored))
        {
            var text = FeeRules.Normalize(tx.RemittanceInfo);
            if (reserved.Any(text.Contains)) continue;
            var byRef = openClaims.Where(c => !taken.Contains(c.Id) && text.Contains(FeeRules.Normalize(c.Reference))).ToList();
            if (byRef.Count == 1)
            {
                results.Add(new MatchResult(tx, byRef[0], MatchKind.Reference));
                taken.Add(byRef[0].Id);
                continue;
            }
            if (byRef.Count > 1) continue;

            var payer = FeeRules.Normalize(tx.CounterpartyName) + " " + FeeRules.Normalize(tx.RemittanceInfo);
            var byName = openClaims
                .Where(c => !taken.Contains(c.Id) && c.Outstanding == tx.Amount && members.TryGetValue(c.MemberId, out var m)
                    && payer.Contains(FeeRules.Normalize(m.LastName)) && m.LastName.Length > 1)
                .ToList();
            if (byName.Count == 1)
            {
                results.Add(new MatchResult(tx, byName[0], MatchKind.AmountAndName));
                taken.Add(byName[0].Id);
            }
        }
        return results;
    }

    public static void Apply(MatchResult match)
    {
        match.Transaction.MatchedClaimId = match.Claim.Id;
        match.Claim.PaidAmount += match.Transaction.Amount;
        if (match.Claim.PaidAmount >= match.Claim.Amount)
            match.Claim.Status = ClaimStatus.Paid;
    }
}
