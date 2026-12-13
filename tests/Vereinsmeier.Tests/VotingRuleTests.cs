using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class VotingRuleTests
{
    [Theory]
    [InlineData(4, 4, 3)] // two thirds of four, rounded up
    [InlineData(3, 3, 2)]
    [InlineData(5, 5, 4)]
    [InlineData(6, 6, 4)]
    [InlineData(2, 2, 2)]
    [InlineData(4, 3, 3)] // one conflicted: all others
    [InlineData(4, 2, 2)] // two conflicted: both others
    [InlineData(4, 1, 1)]
    [InlineData(0, 0, 1)] // nobody: never a quorum of zero
    public void Quorum_is_a_share_of_the_Praesidium_without_conflicted_members(int size, int eligible, int expected) =>
        Assert.Equal(expected, Voting.RequiredPresent(TwoThirds, size, eligible));

    [Theory]
    [InlineData(4, 3, 4, 3, true, false)] // nobody conflicted
    [InlineData(4, 2, 4, 2, false, false)]
    [InlineData(4, 3, 3, 2, true, false)] // one conflicted and present: counts for the presence
    [InlineData(4, 4, 2, 2, true, false)]
    [InlineData(4, 3, 2, 1, true, false)] // two conflicted and present, one other
    [InlineData(4, 3, 3, 3, true, false)] // the conflicted person left, three others are enough anyway
    [InlineData(4, 2, 2, 2, true, true)] // both conflicted left: accepted with the hint
    [InlineData(4, 2, 3, 2, false, false)] // somebody without a conflict is missing too
    [InlineData(4, 1, 2, 1, false, false)]
    [InlineData(4, 3, 1, 0, false, false)] // only conflicted people present: nobody may vote
    public void Present_members_with_a_conflict_count_for_the_quorum(int size, int present, int eligible, int presentEligible, bool met, bool hint)
    {
        var result = Voting.MeetingQuorum(TwoThirds, size, present, eligible, presentEligible);
        Assert.Equal((met, hint), (result.Met, result.Note is not null));
    }

    [Fact]
    public void The_share_of_the_quorum_is_checked()
    {
        Assert.Equal(4, Voting.RequiredPresent(new() { Parts = 1, OfParts = 1 }, 4, 4));
        Assert.Equal(2, Voting.RequiredPresent(new() { Parts = 1, OfParts = 2 }, 4, 4));
        Assert.Throws<DomainException>(() => Voting.RequiredPresent(new() { Parts = 3, OfParts = 2 }, 4, 4));
        Assert.Throws<DomainException>(() => Voting.RequiredPresent(new() { Parts = 0, OfParts = 0 }, 4, 4));
    }

    [Fact]
    public void Tie_is_decided_by_the_casting_vote_of_the_Praesident()
    {
        Assert.Equal((ResolutionOutcome.Adopted, true), Voting.DecideWithConflicts(2, 2, true, chairConflicted: false, requiresAll: false, eligible: 4));
        Assert.Equal((ResolutionOutcome.Rejected, true), Voting.DecideWithConflicts(2, 2, false, chairConflicted: false, requiresAll: false, eligible: 4));
        Assert.Equal((ResolutionOutcome.Adopted, false), Voting.DecideWithConflicts(2, 1, null, chairConflicted: false, requiresAll: false, eligible: 4));
    }

    [Fact]
    public void Conflicted_Praesident_has_no_casting_vote_and_a_tie_means_rejected()
    {
        Assert.Equal((ResolutionOutcome.Rejected, false), Voting.DecideWithConflicts(1, 1, true, chairConflicted: true, requiresAll: false, eligible: 3));
        Assert.Equal((ResolutionOutcome.Adopted, false), Voting.DecideWithConflicts(2, 1, null, chairConflicted: true, requiresAll: false, eligible: 3));
    }

    [Fact]
    public void Business_under_15_3_needs_every_member_without_conflict()
    {
        Assert.Equal(ResolutionOutcome.Adopted, Voting.DecideWithConflicts(3, 0, null, false, requiresAll: true, eligible: 3).Outcome);
        Assert.Equal(ResolutionOutcome.Rejected, Voting.DecideWithConflicts(2, 0, null, false, requiresAll: true, eligible: 3).Outcome);
        Assert.Equal(ResolutionOutcome.Rejected, Voting.DecideWithConflicts(3, 1, true, false, requiresAll: true, eligible: 4).Outcome);
    }

    private static readonly CircularResolutionOptions Default = new();
    private static readonly QuorumOptions TwoThirds = new();

    [Fact]
    public void Circular_by_default_needs_everybody_to_take_part()
    {
        var missing = Voting.DecideCircular(Default, TwoThirds, 4, 4, yes: 3, no: 0, abstain: 0, null, false, false);
        Assert.False(missing.IsValid);
        Assert.Contains("3 von 4", missing.FailureReason);

        var abstained = Voting.DecideCircular(Default, TwoThirds, 4, 4, yes: 2, no: 1, abstain: 1, null, false, false);
        Assert.True(abstained.IsValid);
        Assert.Equal(ResolutionOutcome.Adopted, abstained.Outcome);

        var tie = Voting.DecideCircular(Default, TwoThirds, 4, 4, yes: 2, no: 2, abstain: 0, chairVotedYes: true, false, false);
        Assert.Equal((true, ResolutionOutcome.Adopted, true), (tie.IsValid, tie.Outcome, tie.CastingVoteUsed));

        var chairAbstained = Voting.DecideCircular(Default, TwoThirds, 4, 4, yes: 1, no: 1, abstain: 2, chairVotedYes: null, false, false);
        Assert.Equal(ResolutionOutcome.Rejected, chairAbstained.Outcome);
    }

    [Fact]
    public void Circular_with_quorum_rule_and_unanimity_are_configurable()
    {
        var quorum = new CircularResolutionOptions { RequireAllToTakePart = false };
        Assert.True(Voting.DecideCircular(quorum, TwoThirds, 4, 4, 2, 1, 0, null, false, false).IsValid);
        Assert.False(Voting.DecideCircular(quorum, TwoThirds, 4, 4, 2, 0, 0, null, false, false).IsValid);

        var unanimous = new CircularResolutionOptions { RequireUnanimity = true };
        Assert.Equal(ResolutionOutcome.Adopted, Voting.DecideCircular(unanimous, TwoThirds, 4, 4, 4, 0, 0, null, false, false).Outcome);
        Assert.Equal(ResolutionOutcome.Rejected, Voting.DecideCircular(unanimous, TwoThirds, 4, 4, 3, 0, 1, null, false, false).Outcome);
        Assert.Equal(ResolutionOutcome.Rejected, Voting.DecideCircular(unanimous, TwoThirds, 4, 4, 3, 1, 0, null, false, false).Outcome);
    }

    [Fact]
    public void Circular_with_conflicts_counts_only_eligible_members()
    {
        // One of four conflicted: three eligible; the Präsident is conflicted, so a tie is rejected.
        var tie = Voting.DecideCircular(Default, TwoThirds, 4, 3, yes: 1, no: 1, abstain: 1, chairVotedYes: null, chairConflicted: true, requiresAll: false);
        Assert.Equal((true, ResolutionOutcome.Rejected, false), (tie.IsValid, tie.Outcome, tie.CastingVoteUsed));

        var allYes = Voting.DecideCircular(Default, TwoThirds, 4, 3, yes: 3, no: 0, abstain: 0, null, false, requiresAll: true);
        Assert.Equal(ResolutionOutcome.Adopted, allYes.Outcome);
        var oneAbstains = Voting.DecideCircular(Default, TwoThirds, 4, 3, yes: 2, no: 0, abstain: 1, null, false, requiresAll: true);
        Assert.Equal(ResolutionOutcome.Rejected, oneAbstains.Outcome);
    }
}
