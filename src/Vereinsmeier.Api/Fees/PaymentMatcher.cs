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
        var applications = NormalizedReferences(applicationReferences);
        var writtenOff = NormalizedReferences(writtenOffReferences);
        var candidates = openClaims
            .Where(c => c.Status == ClaimStatus.Open && !string.IsNullOrWhiteSpace(c.Reference))
            .Select(c => (Claim: c, Reference: FeeRules.Normalize(c.Reference)))
            .Where(c => c.Reference.Length > 0)
            .ToList();
        var matchedClaims = new HashSet<Guid>();
        var results = new List<MatchResult>();

        foreach (var tx in transactions)
        {
            // Only unassigned credits; debits and ignored lines are never fees.
            if (tx.Amount <= 0 || tx.Ignored || tx.IsAssigned()) continue;
            var text = FeeRules.Normalize(tx.RemittanceInfo);
            if (applications.Any(text.Contains) || writtenOff.Any(text.Contains)) continue;

            var available = candidates.Where(c => !matchedClaims.Contains(c.Claim.Id)).ToList();
            var byReference = available.Where(c => text.Contains(c.Reference)).ToList();
            FeeClaim? claim = null;
            MatchKind kind;
            if (byReference.Count > 0)
            {
                // Several references in one text: a person decides how to split the credit.
                if (byReference.Count > 1) continue;
                claim = byReference[0].Claim;
                kind = MatchKind.Reference;
            }
            else
            {
                var name = NameWords(tx.CounterpartyName);
                var byAmountAndName = available
                    .Where(c => c.Claim.Outstanding == tx.Amount
                        && members.TryGetValue(c.Claim.MemberId, out var m) && NameMatches(m, name))
                    .ToList();
                if (byAmountAndName.Count != 1) continue;
                claim = byAmountAndName[0].Claim;
                kind = MatchKind.AmountAndName;
            }

            matchedClaims.Add(claim.Id);
            results.Add(new MatchResult(tx, claim, kind));
        }
        return results;
    }

    private static List<string> NormalizedReferences(IReadOnlyCollection<string>? references) =>
        (references ?? []).Select(FeeRules.Normalize).Where(r => r.Length > 0).Distinct().ToList();

    private static HashSet<string> NameWords(string? name) =>
        (name ?? "").Split([' ', ',', '.', '-', '/', '&'], StringSplitOptions.RemoveEmptyEntries)
            .Select(FeeRules.Normalize).Where(w => w.Length > 0).ToHashSet();

    /// <summary>Last name and, if known, first name of the member appear as words in the counterparty name, in any order.</summary>
    private static bool NameMatches(Member member, HashSet<string> counterparty)
    {
        var required = NameWords(member.LastName);
        if (required.Count == 0) return false;
        required.UnionWith(NameWords(member.FirstName));
        return required.IsSubsetOf(counterparty);
    }

    public static void Apply(MatchResult match)
    {
        match.Transaction.MatchedClaimId = match.Claim.Id;
        match.Claim.PaidAmount += match.Transaction.Amount;
        if (match.Claim.PaidAmount >= match.Claim.Amount)
            match.Claim.Status = ClaimStatus.Paid;
    }
}
