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
        var reserved = new List<string>();
        foreach (var source in new[] { applicationReferences, writtenOffReferences })
            foreach (var reference in source ?? [])
            {
                var normalized = FeeRules.Normalize(reference);
                if (normalized.Length > 0)
                    reserved.Add(normalized);
            }

        var taken = new HashSet<Guid>();
        var matches = new List<MatchResult>();
        foreach (var tx in transactions)
        {
            if (tx.Amount <= 0m || tx.MatchedClaimId is not null || tx.MatchedApplicationId is not null || tx.Ignored)
                continue;
            var remittance = FeeRules.Normalize(tx.RemittanceInfo);
            if (reserved.Any(r => remittance.Contains(r)))
                continue; // belongs to an application or names a written-off claim
            var byReference = openClaims
                .Where(c => !taken.Contains(c.Id))
                .Select(c => (Claim: c, Reference: FeeRules.Normalize(c.Reference)))
                .Where(x => x.Reference.Length > 0 && remittance.Contains(x.Reference))
                .ToList();
            if (byReference.Count > 1)
                continue; // more than one claim carries the reference: ambiguous, manual assignment
            if (byReference.Count == 1)
            {
                taken.Add(byReference[0].Claim.Id);
                matches.Add(new MatchResult(tx, byReference[0].Claim, MatchKind.Reference));
                continue;
            }
            var payer = FeeRules.Normalize(tx.CounterpartyName) + " " + remittance;
            var byName = openClaims
                .Where(c => !taken.Contains(c.Id) && c.Outstanding == tx.Amount
                    && members.TryGetValue(c.MemberId, out var member) && member is not null
                    && FeeRules.Normalize(member.LastName) is { Length: > 1 } lastName
                    && payer.Contains(lastName))
                .ToList();
            if (byName.Count == 1)
            {
                taken.Add(byName[0].Id);
                matches.Add(new MatchResult(tx, byName[0], MatchKind.AmountAndName));
            }
        }
        return matches;
    }

    public static void Apply(MatchResult match)
    {
        match.Transaction.MatchedClaimId = match.Claim.Id;
        match.Claim.PaidAmount += match.Transaction.Amount;
        if (match.Claim.PaidAmount >= match.Claim.Amount)
            match.Claim.Status = ClaimStatus.Paid;
    }
}
