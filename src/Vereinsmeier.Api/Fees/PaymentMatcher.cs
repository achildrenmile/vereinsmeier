using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

public enum MatchKind { Reference, AmountAndName, RecordedPayment }

/// <param name="Payment">Only for <see cref="MatchKind.RecordedPayment"/>: the bank payment recorded by hand that this line confirms.</param>
public sealed record MatchResult(BankTransaction Transaction, FeeClaim Claim, MatchKind Kind, FeePayment? Payment = null);

/// <summary>Everything the matching looks at. Claims and members are all that exist, not only the open ones: a paid claim or a second member of the same name is a reason not to match.</summary>
public sealed class MatchContext
{
    public MatchContext(IEnumerable<FeeClaim> claims, IEnumerable<Member> members, IEnumerable<string>? applicationReferences = null, IEnumerable<FeePayment>? recorded = null)
    {
        Claims = claims.Select(c => (Text: FeeRules.Normalize(c.Reference), Claim: c)).ToList();
        People = members.Where(m => m.LastName.Length > 1).Select(m => (Household: m.HouseholdHeadId ?? m.Id, m.Id, Words: PaymentMatcher.Words(m.LastName))).Where(p => p.Words.Count > 0).ToList();
        Households = People.GroupBy(p => p.Household).ToDictionary(g => g.Key, g => g.Select(p => p.Id).Append(g.Key).ToHashSet());
        ApplicationReferences = (applicationReferences ?? []).Select(r => (Text: FeeRules.Normalize(r), Reference: r)).Where(r => r.Text != "").ToList();
        Recorded = (recorded ?? []).Where(p => p is { Kind: PaymentKind.Bank, BankTransactionId: null, VoidedAt: null }).ToList();
    }

    internal List<(string Text, FeeClaim Claim)> Claims { get; }
    internal List<(Guid Household, Guid Id, List<string> Words)> People { get; }
    internal Dictionary<Guid, HashSet<Guid>> Households { get; }
    internal List<(string Text, string Reference)> ApplicationReferences { get; }
    /// <summary>Bank payments recorded by hand that no bank line confirms yet.</summary>
    internal List<FeePayment> Recorded { get; }

    public static async Task<MatchContext> LoadAsync(VereinsDb db, CancellationToken ct = default) => new(
        await db.FeeClaims.ToListAsync(ct), await db.Members.AsNoTracking().ToListAsync(ct),
        await db.MembershipApplications.Where(a => a.Reference != null).Select(a => a.Reference!).ToListAsync(ct),
        await db.FeePayments.Where(p => p.Kind == PaymentKind.Bank && p.BankTransactionId == null && p.VoidedAt == null).ToListAsync(ct));
}

/// <summary>
/// Matches incoming bank credits to fee claims. A payment reference decides alone: if the text names a claim, the line goes
/// to that claim or waits for a person, and is never given to somebody else because of a name. Without a reference the exact
/// outstanding amount and the last name count, if only one household in the club has that name. A line that confirms a bank
/// payment recorded by hand is linked to it, so the money counts once. Everything else waits, with a reason.
/// </summary>
public static class PaymentMatcher
{
    /// <summary>A bank payment recorded by hand and its bank line are at most this far apart.</summary>
    public const int RecordedWithinDays = 31;

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    private sealed record Decision(MatchResult? Match, string? Reason);

    public static List<MatchResult> Match(IEnumerable<BankTransaction> transactions, MatchContext context)
    {
        var results = new List<MatchResult>();
        var taken = new HashSet<Guid>();
        var used = new HashSet<Guid>();
        foreach (var tx in transactions.Where(t => t.Amount > 0 && !t.IsAssigned()))
        {
            if (Decide(tx, context, taken, used).Match is not { } match) continue;
            results.Add(match);
            if (match.Payment is { } p) used.Add(p.Id); else taken.Add(match.Claim.Id);
        }
        return results;
    }

    /// <summary>Why a line waits for a person; null: nothing in it is known.</summary>
    public static string? Reason(BankTransaction tx, MatchContext context)
    {
        var d = Decide(tx, context, [], []);
        return d.Match is { } m ? $"Passt zum Beitrag {m.Claim.Reference}. Bitte prüfen und zuordnen." : d.Reason;
    }

    private static Decision Decide(BankTransaction tx, MatchContext context, HashSet<Guid> taken, HashSet<Guid> used)
    {
        static Decision Wait(string? reason) => new(null, reason);

        var text = FeeRules.Normalize(tx.RemittanceInfo);
        if (context.ApplicationReferences.FirstOrDefault(r => text.Contains(r.Text)) is { Reference: { } application })
            return Wait($"Die Zahlung gehört laut Text zum Antrag {application}. Bestätige sie dort.");

        var named = context.Claims.Where(c => c.Text != "" && text.Contains(c.Text)).ToList();
        // "MV-2027-0001" is also the beginning of "MV-2027-00012".
        named.RemoveAll(c => named.Any(o => o.Text.Length > c.Text.Length && o.Text.Contains(c.Text)));
        if (named.Count > 1) return Wait($"Im Text stehen mehrere Beiträge: {string.Join(", ", named.Select(c => c.Claim.Reference))}.");
        if (named.Count == 1)
        {
            var claim = named[0].Claim;
            var recorded = context.Recorded.Where(p => p.ClaimId == claim.Id && !used.Contains(p.Id)).ToList();
            var same = recorded.Where(p => p.Amount == tx.Amount && Math.Abs(p.PaymentDate.DayNumber - tx.BookingDate.DayNumber) <= RecordedWithinDays).ToList();
            if (same.Count == 1) return new(new(tx, claim, MatchKind.RecordedPayment, same[0]), null);
            if (recorded.Count > 0) return Wait($"Zum Beitrag {claim.Reference} ist schon eine Überweisung von Hand erfasst ({Describe(recorded[0])}). Ist es dieselbe Zahlung, wähle sie unter „Bereits erfasste Überweisung“.");
            if (claim.Status == ClaimStatus.Paid) return Wait($"Der Beitrag {claim.Reference} ist schon bezahlt. Vielleicht wurde doppelt überwiesen.");
            if (claim.Status == ClaimStatus.Cancelled) return Wait($"Der Beitrag {claim.Reference} wurde abgeschrieben.");
            if (taken.Contains(claim.Id)) return Wait($"Für den Beitrag {claim.Reference} ist schon eine andere Zahlung da.");
            if (tx.Amount > claim.Outstanding) return Wait($"Beim Beitrag {claim.Reference} sind nur {Euro(claim.Outstanding)} offen.");
            return new(new(tx, claim, MatchKind.Reference), null);
        }

        var payer = Words(tx.CounterpartyName);
        var purpose = Words(tx.RemittanceInfo);
        var households = context.People.Where(p => Contains(payer, p.Words) || Contains(purpose, p.Words)).Select(p => p.Household).Distinct().ToList();
        if (households.Count > 1) return Wait("Der Name passt zu mehreren Mitgliedern.");
        if (households.Count == 0)
            return Wait(context.Recorded.Any(p => p.Amount == tx.Amount && !used.Contains(p.Id)) ? "Eine Überweisung mit diesem Betrag ist schon von Hand erfasst. Ist es dieselbe Zahlung, wähle sie unter „Bereits erfasste Überweisung“." : null);

        var people = context.Households[households[0]];
        var claims = context.Claims.Select(c => c.Claim).Where(c => people.Contains(c.MemberId)).ToList();
        if (context.Recorded.FirstOrDefault(p => !used.Contains(p.Id) && claims.Any(c => c.Id == p.ClaimId)) is { } waiting)
            return Wait($"Für dieses Mitglied ist schon eine Überweisung von Hand erfasst ({Describe(waiting)}). Ist es dieselbe Zahlung, wähle sie unter „Bereits erfasste Überweisung“.");
        var fitting = claims.Where(c => c.Status == ClaimStatus.Open && !taken.Contains(c.Id) && c.Outstanding == tx.Amount).ToList();
        return fitting.Count switch
        {
            1 => new(new(tx, fitting[0], MatchKind.AmountAndName), null),
            0 => Wait("Der Name passt zu einem Mitglied, aber kein offener Beitrag hat genau diesen Betrag."),
            _ => Wait("Zu diesem Namen gibt es mehrere offene Beiträge mit diesem Betrag."),
        };
    }

    public static void Apply(MatchResult match)
    {
        match.Transaction.MatchedClaimId = match.Claim.Id;
        if (match.Payment is { } recorded)
        {
            // The amount was counted when the payment was recorded.
            recorded.BankTransactionId = match.Transaction.Id;
            return;
        }
        match.Claim.PaidAmount += match.Transaction.Amount;
        if (match.Claim.PaidAmount >= match.Claim.Amount)
            match.Claim.Status = ClaimStatus.Paid;
    }

    private static string Euro(decimal amount) => amount.ToString("0.00", De) + " €";
    private static string Describe(FeePayment p) => $"{ClubTime.Text(p.PaymentDate)}, {Euro(p.Amount)}";

    /// <summary>Upper case words without accents. A double name with a hyphen is one word, so "Huber" is not found in "Huber-Maier".</summary>
    internal static List<string> Words(string? s)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        void End()
        {
            var w = word.ToString().Trim('-');
            if (w != "") words.Add(w);
            word.Clear();
        }
        foreach (var ch in (s ?? "").Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark || ch is '\'' or '’') continue;
            if (ch == 'ß') word.Append("SS");
            else if (char.IsLetterOrDigit(ch)) word.Append(char.ToUpperInvariant(ch));
            else if (ch == '-') word.Append('-');
            else End();
        }
        End();
        return words;
    }

    private static bool Contains(List<string> text, List<string> name)
    {
        for (var i = 0; i + name.Count <= text.Count; i++)
            if (text.Skip(i).Take(name.Count).SequenceEqual(name)) return true;
        return false;
    }
}
