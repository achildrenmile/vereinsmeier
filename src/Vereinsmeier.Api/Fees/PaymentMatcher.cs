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
        throw new NotImplementedException("TODO");
    }

    public static void Apply(MatchResult match)
    {
        match.Transaction.MatchedClaimId = match.Claim.Id;
        match.Claim.PaidAmount += match.Transaction.Amount;
        if (match.Claim.PaidAmount >= match.Claim.Amount)
            match.Claim.Status = ClaimStatus.Paid;
    }
}
