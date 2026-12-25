using System.Text;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class FeeLogicTests
{
    // Public example IBAN (documentation sample), not a real club account.
    private const string TestIban = "AT611904300234573201";
    private static readonly ClubOptions Club = new() { Name = "Musterverein", Iban = TestIban, ReferencePrefix = "MV" };

    [Theory]
    [InlineData("AT611904300234573201", true)]
    [InlineData("AT61 1904 3002 3457 3201", true)]
    [InlineData("AT611904300234573202", false)]
    [InlineData("DE89370400440532013000", true)]
    [InlineData("XX00", false)]
    public void Iban_check(string iban, bool valid) => Assert.Equal(valid, Iban.IsValid(iban));

    [Fact]
    public void Epc_payload_has_the_mandatory_fields_in_order()
    {
        var p = EpcQr.Payload("Musterverein", "AT61 1904 3002 3457 3201", null, 30m, "Mitgliedsbeitrag 2027 MV-2027-0042");
        var lines = p.Split('\n');
        Assert.Equal(["BCD", "002", "1", "SCT", "", "Musterverein", TestIban, "EUR30.00", "", "", "Mitgliedsbeitrag 2027 MV-2027-0042"], lines);
        Assert.True(Encoding.UTF8.GetByteCount(p) <= 331);
        var png = EpcQr.Png(p);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]);
    }

    [Fact]
    public void Epc_rejects_invalid_iban() =>
        Assert.Throws<ArgumentException>(() => EpcQr.Payload("X", "AT611904300234573202", null, 1m, "x"));

    [Theory]
    [InlineData(70, 70)]
    [InlineData(71, 70)]
    [InlineData(90, 70)]
    public void Epc_payload_shortens_a_long_beneficiary_name(int length, int expected)
    {
        var name = new string('Ä', length); // two bytes each, the worst case of an Austrian name for the size limit

        var p = EpcQr.Payload(name, TestIban, null, 30m, "Mitgliedsbeitrag 2027 MV-2027-0042");

        Assert.Equal(name[..expected], p.Split('\n')[5]);
    }

    [Fact]
    public void Fee_notice_of_a_club_with_a_long_name_can_be_produced()
    {
        var club = new ClubOptions { Name = "Musterverein " + new string('x', 77), Iban = TestIban };
        var member = new Member { FirstName = "Anna", LastName = "Muster" };
        var claim = new Api.Fees.FeeClaim { Year = 2027, Amount = 30m, Reference = "MV-2027-0042", DueDate = new DateOnly(2027, 1, 31) };

        var pdf = Api.Documents.FeeNoticePdf.Render(club, member, claim, new DateOnly(2026, 12, 7), null);

        Assert.Equal(90, club.Name.Length);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
    }

    [Fact]
    public void Youth_category_falls_back_after_18th_birthday()
    {
        var m = new Member { FeeCategory = "youth", BirthDate = new DateOnly(2009, 1, 15) };
        Assert.Equal("youth", FeeRules.EffectiveCategory(m, new DateOnly(2027, 1, 14), Club).Key);
        Assert.Equal("single", FeeRules.EffectiveCategory(m, new DateOnly(2027, 1, 15), Club).Key);
    }

    [Fact]
    public void Student_proof_expired_means_normal_fee()
    {
        var m = new Member { FeeCategory = "student", ExemptionProofUntil = new DateOnly(2026, 9, 30) };
        var cat = FeeRules.EffectiveCategory(m, new DateOnly(2026, 12, 11), Club);
        Assert.Equal("single", cat.Key);
        Assert.Equal(30m, cat.Amount);
    }

    [Fact]
    public void Household_members_are_not_billed_separately()
    {
        var head = new Member { Status = MemberStatus.Active, Number = 1 };
        var dependent = new Member { Status = MemberStatus.Active, Number = 2, HouseholdHeadId = head.Id };
        Assert.True(FeeRules.IsBillable(head));
        Assert.False(FeeRules.IsBillable(dependent));
    }

    [Fact]
    public void Reference_format() => Assert.Equal("MV-2027-0042", FeeRules.Reference(Club, 2027, 42));

    [Fact]
    public void Dunning_levels_follow_the_due_date_also_at_the_end_of_a_month()
    {
        var claim = new FeeClaim { Amount = 30m, DueDate = new DateOnly(2027, 1, 31), NotifiedOn = new DateOnly(2027, 1, 31) };
        Assert.Empty(Dunning.Due([claim], new DateOnly(2027, 2, 27), Club));
        var first = Assert.Single(Dunning.Due([claim], new DateOnly(2027, 2, 28), Club));
        Assert.Equal(1, first.Level.Level);
        Dunning.MarkSent(first, new DateOnly(2027, 2, 28));
        Assert.Empty(Dunning.Due([claim], new DateOnly(2027, 3, 13), Club));
        Assert.Equal(2, Assert.Single(Dunning.Due([claim], new DateOnly(2027, 3, 14), Club)).Level.Level);
    }

    [Fact]
    public void After_a_gap_only_the_highest_level_is_due_and_the_second_waits_two_weeks()
    {
        var claim = new FeeClaim { Amount = 30m, DueDate = new DateOnly(2027, 1, 31), NotifiedOn = new DateOnly(2027, 1, 31) };
        Assert.Equal(2, Assert.Single(Dunning.Due([claim], new DateOnly(2027, 5, 1), Club)).Level.Level);

        // The first went out late: the second is planned for 14 March but waits for 14 days after the real day.
        (claim.DunningLevel, claim.LastDunningOn) = (1, new DateOnly(2027, 3, 10));
        Assert.Empty(Dunning.Due([claim], new DateOnly(2027, 3, 23), Club));
        Assert.Equal(2, Assert.Single(Dunning.Due([claim], new DateOnly(2027, 3, 24), Club)).Level.Level);
    }

    [Fact]
    public void Saved_levels_in_days_keep_their_meaning()
    {
        var club = new ClubOptions { DunningLevels = System.Text.Json.JsonSerializer.Deserialize<List<DunningLevelOption>>(
            """[{"Level":1,"DaysAfterDue":14,"Label":"Zahlungserinnerung"},{"Level":2,"DaysAfterDue":30,"Label":"Mahnung"}]""")! };
        var claim = new FeeClaim { Amount = 30m, DueDate = new DateOnly(2026, 12, 11), NotifiedOn = new DateOnly(2026, 12, 11) };
        Assert.Empty(Dunning.Due([claim], new DateOnly(2026, 12, 24), club));
        Dunning.MarkSent(Assert.Single(Dunning.Due([claim], new DateOnly(2026, 12, 25), club)), new DateOnly(2026, 12, 25));
        Assert.Empty(Dunning.Due([claim], new DateOnly(2027, 1, 9), club));
        Assert.Single(Dunning.Due([claim], new DateOnly(2027, 1, 10), club));
    }

    [Fact]
    public void Arrears_start_with_the_recorded_notice()
    {
        var claim = new FeeClaim { Amount = 30m, DueDate = new DateOnly(2027, 1, 31) };
        Assert.Null(Dunning.EndingFrom(claim, Club));
        Assert.False(Dunning.SuggestTermination(claim, new DateOnly(2028, 1, 1), Club));
        Assert.Empty(Dunning.Due([claim], new DateOnly(2028, 1, 1), Club));
        claim.NotifiedOn = new DateOnly(2027, 2, 10); // a mail that went out late counts like a letter
        Assert.Equal(new DateOnly(2027, 4, 11), Dunning.EndingFrom(claim, Club));
        (claim.NotifiedByLetter, claim.NotifiedOn) = (true, new DateOnly(2027, 2, 10));
        Assert.Equal(new DateOnly(2027, 4, 11), Dunning.EndingFrom(claim, Club));
        Assert.Empty(Dunning.Due([claim], new DateOnly(2027, 3, 9), Club));
        Assert.Single(Dunning.Due([claim], new DateOnly(2027, 3, 10), Club));
        claim.NotifiedOn = new DateOnly(2027, 1, 2); // delivered before the due date: the due date counts
        Assert.Equal(new DateOnly(2027, 4, 1), Dunning.EndingFrom(claim, Club));
    }

    [Fact]
    public void Paused_or_paid_claims_get_no_dunning()
    {
        var paused = new FeeClaim { Amount = 30m, DueDate = new DateOnly(2026, 1, 1), NotifiedOn = new DateOnly(2026, 1, 1), MemberId = Guid.NewGuid() };
        var paid = new FeeClaim { Amount = 30m, PaidAmount = 30m, DueDate = new DateOnly(2026, 1, 1), Status = ClaimStatus.Paid };
        Assert.Empty(Dunning.Due([paused, paid], new DateOnly(2026, 6, 1), Club, new HashSet<Guid> { paused.MemberId }));
    }

    [Fact]
    public void Termination_is_suggested_only_after_two_full_months()
    {
        var claim = new FeeClaim { Amount = 30m, DueDate = new DateOnly(2026, 12, 11), NotifiedOn = new DateOnly(2026, 12, 11) };
        Assert.False(Dunning.SuggestTermination(claim, new DateOnly(2027, 2, 11), Club));
        Assert.True(Dunning.SuggestTermination(claim, new DateOnly(2027, 2, 12), Club));
    }

    [Fact]
    public void Matcher_prefers_reference_then_amount_and_name()
    {
        var anna = new Member { LastName = "Musterfrau", FirstName = "Anna" };
        var bernd = new Member { LastName = "Beispiel", FirstName = "Bernd" };
        var cA = new FeeClaim { MemberId = anna.Id, Amount = 30m, Reference = "MV-2027-0001" };
        var cB = new FeeClaim { MemberId = bernd.Id, Amount = 40m, Reference = "MV-2027-0002" };
        var members = new Dictionary<Guid, Member> { [anna.Id] = anna, [bernd.Id] = bernd };
        var t1 = new BankTransaction { ExternalId = "1", Amount = 30m, RemittanceInfo = "Beitrag mv 2027 0001", CounterpartyName = "Someone Else" };
        var t2 = new BankTransaction { ExternalId = "2", Amount = 40m, RemittanceInfo = "Mitgliedsbeitrag", CounterpartyName = "BEISPIEL BERND" };
        var t3 = new BankTransaction { ExternalId = "3", Amount = 25m, RemittanceInfo = "Spende", CounterpartyName = "Unbekannt" };

        var r = PaymentMatcher.Match([t1, t2, t3], [cA, cB], members);

        Assert.Equal(2, r.Count);
        Assert.Contains(r, x => x.Transaction == t1 && x.Claim == cA && x.Kind == MatchKind.Reference);
        Assert.Contains(r, x => x.Transaction == t2 && x.Claim == cB && x.Kind == MatchKind.AmountAndName);
        r.ForEach(PaymentMatcher.Apply);
        Assert.Equal(ClaimStatus.Paid, cA.Status);
        Assert.Null(t3.MatchedClaimId);
    }

    [Fact]
    public void Matcher_leaves_ambiguous_amount_and_name_for_manual_assignment()
    {
        var a = new Member { LastName = "Huber" };
        var b = new Member { LastName = "Huber" };
        var ca = new FeeClaim { MemberId = a.Id, Amount = 30m, Reference = "MV-2027-0001" };
        var cb = new FeeClaim { MemberId = b.Id, Amount = 30m, Reference = "MV-2027-0002" };
        var t = new BankTransaction { ExternalId = "x", Amount = 30m, CounterpartyName = "Huber" };
        Assert.Empty(PaymentMatcher.Match([t], [ca, cb], new Dictionary<Guid, Member> { [a.Id] = a, [b.Id] = b }));
    }

    [Theory]
    [InlineData(3, 1, null, ResolutionOutcome.Adopted, false)]
    [InlineData(1, 3, null, ResolutionOutcome.Rejected, false)]
    [InlineData(2, 2, true, ResolutionOutcome.Adopted, true)]
    [InlineData(2, 2, false, ResolutionOutcome.Rejected, true)]
    [InlineData(0, 0, true, ResolutionOutcome.Rejected, false)]
    public void Voting_simple_majority_with_casting_vote(int yes, int no, bool? chair, ResolutionOutcome outcome, bool casting) =>
        Assert.Equal((outcome, casting), Voting.Decide(yes, no, chair));
}
