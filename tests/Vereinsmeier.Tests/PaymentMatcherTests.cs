using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

/// <summary>UC-F-02: what the import may assign alone, and why the rest waits.</summary>
public class PaymentMatcherTests
{
    private static readonly DateOnly Day = new(2026, 12, 10);

    private static Member Person(string last, Guid? head = null) => new() { FirstName = "Max", LastName = last, HouseholdHeadId = head };
    private static FeeClaim Claim(Member m, string reference, decimal amount = 30m, ClaimStatus status = ClaimStatus.Open) =>
        new() { MemberId = m.Id, Year = 2027, Reference = reference, Amount = amount, Status = status, PaidAmount = status == ClaimStatus.Paid ? amount : 0 };
    private static BankTransaction Credit(string name, string text = "", decimal amount = 30m) =>
        new() { ExternalId = Guid.NewGuid().ToString(), BookingDate = Day, Amount = amount, CounterpartyName = name, RemittanceInfo = text };

    private static void Waits(BankTransaction t, MatchContext context, string reason)
    {
        Assert.Empty(PaymentMatcher.Match([t], context));
        Assert.Contains(reason, PaymentMatcher.Reason(t, context));
    }

    [Theory]
    [InlineData(ClaimStatus.Paid, "schon bezahlt")]
    [InlineData(ClaimStatus.Cancelled, "abgeschrieben")]
    public void A_reference_of_a_claim_that_is_not_open_is_never_given_to_somebody_with_the_same_name(ClaimStatus status, string reason)
    {
        var (a, b) = (Person("Huber"), Person("Huber"));
        var context = new MatchContext([Claim(a, "MV-2027-0001", status: status), Claim(b, "MV-2027-0002")], [a, b]);
        Waits(Credit("Max Huber", "MV-2027-0001"), context, reason);
    }

    [Fact]
    public void A_name_counts_only_if_no_other_household_has_it_even_without_an_open_claim()
    {
        var (a, b) = (Person("Huber"), Person("Huber"));
        var open = Claim(b, "MV-2027-0002");
        Waits(Credit("Max Huber"), new([Claim(a, "MV-2027-0001", status: ClaimStatus.Paid), open], [a, b]), "mehreren Mitgliedern");
        Waits(Credit("Max Huber"), new([open], [a, b]), "mehreren Mitgliedern");
        // A family shares its name and its claim.
        Assert.Equal(MatchKind.AmountAndName, Assert.Single(PaymentMatcher.Match([Credit("Max Huber")], new([open], [b, Person("Huber", b.Id)]))).Kind);
    }

    [Theory]
    [InlineData("Berg", "Anna Bergmann", false)]
    [InlineData("Huber", "Eva Huber-Maier", false)]
    [InlineData("Müller", "ANNA MULLER", true)]
    [InlineData("Groß", "Eva Gross", true)]
    [InlineData("von Berg", "Eva von Berg", true)]
    [InlineData("O'Neil", "Eva ONeil", true)]
    public void Names_match_as_whole_words(string member, string payer, bool matches)
    {
        var m = Person(member);
        Assert.Equal(matches, PaymentMatcher.Match([Credit(payer)], new([Claim(m, "MV-2027-0001")], [m])).Count == 1);
    }

    [Fact]
    public void One_reference_that_begins_like_another_is_told_apart()
    {
        var (a, b) = (Person("Eins"), Person("Zwei"));
        var (shorter, longer) = (Claim(a, "MV-2027-0001"), Claim(b, "MV-2027-00012"));
        Assert.Same(longer, Assert.Single(PaymentMatcher.Match([Credit("", "MV-2027-00012")], new([shorter, longer], [a, b]))).Claim);
        Waits(Credit("", "MV-2027-0001 und MV-2027-0003"), new([shorter, Claim(b, "MV-2027-0003")], [a, b]), "mehrere Beiträge");
    }

    [Fact]
    public void More_than_the_open_amount_waits_and_a_part_does_not()
    {
        var m = Person("Huber");
        var claim = Claim(m, "MV-2027-0001");
        Waits(Credit("", "MV-2027-0001", 60m), new([claim], [m]), "nur 30,00 € offen");
        Assert.Single(PaymentMatcher.Match([Credit("", "MV-2027-0001", 10m)], new([claim], [m])));
        // The second payment for the same claim in one file.
        Assert.Single(PaymentMatcher.Match([Credit("", "MV-2027-0001"), Credit("", "MV-2027-0001")], new([claim], [m])));
    }

    [Fact]
    public void A_line_that_confirms_a_recorded_payment_is_linked_only_if_there_is_no_doubt()
    {
        var m = Person("Huber");
        var claim = Claim(m, "MV-2027-0001", status: ClaimStatus.Paid);
        FeePayment Recorded(DateOnly on, decimal amount = 30m) => new() { ClaimId = claim.Id, Kind = PaymentKind.Bank, Amount = amount, PaymentDate = on };
        MatchContext Context(params FeePayment[] p) => new([claim], [m], recorded: p);

        var match = Assert.Single(PaymentMatcher.Match([Credit("", "MV-2027-0001")], Context(Recorded(Day.AddDays(-3)))));
        PaymentMatcher.Apply(match);
        Assert.Equal((MatchKind.RecordedPayment, 30m, (Guid?)match.Transaction.Id), (match.Kind, claim.PaidAmount, match.Payment!.BankTransactionId));

        Waits(Credit("", "MV-2027-0001"), Context(Recorded(Day), Recorded(Day)), "von Hand erfasst");
        Waits(Credit("", "MV-2027-0001"), Context(Recorded(Day.AddDays(-60))), "von Hand erfasst");
        Waits(Credit("", "MV-2027-0001", 20m), Context(Recorded(Day)), "von Hand erfasst");
        Waits(Credit("Max Huber"), Context(Recorded(Day)), "von Hand erfasst");
        Waits(Credit("Oma Berger"), Context(Recorded(Day)), "schon von Hand erfasst");
    }
}
