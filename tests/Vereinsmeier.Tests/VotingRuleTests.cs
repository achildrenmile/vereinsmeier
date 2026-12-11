using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class VotingRuleTests
{
    [Theory]
    [InlineData(3, 4, 4, 3)] // nobody conflicted: configured quorum
    [InlineData(3, 4, 3, 3)] // one conflicted: 3/4 of 3, rounded up
    [InlineData(3, 4, 2, 2)] // two conflicted: 3/4 of 2, rounded up
    [InlineData(3, 4, 1, 1)]
    [InlineData(3, 2, 2, 2)] // quorum larger than the body: all of them
    public void Quorum_is_computed_without_conflicted_members(int quorum, int size, int eligible, int expected) =>
        Assert.Equal(expected, Voting.RequiredPresent(quorum, size, eligible));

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

    [Fact]
    public void Circular_by_default_needs_everybody_to_take_part()
    {
        var missing = Voting.DecideCircular(Default, 3, 4, 4, yes: 3, no: 0, abstain: 0, null, false, false);
        Assert.False(missing.IsValid);
        Assert.Contains("3 von 4", missing.FailureReason);

        var abstained = Voting.DecideCircular(Default, 3, 4, 4, yes: 2, no: 1, abstain: 1, null, false, false);
        Assert.True(abstained.IsValid);
        Assert.Equal(ResolutionOutcome.Adopted, abstained.Outcome);

        var tie = Voting.DecideCircular(Default, 3, 4, 4, yes: 2, no: 2, abstain: 0, chairVotedYes: true, false, false);
        Assert.Equal((true, ResolutionOutcome.Adopted, true), (tie.IsValid, tie.Outcome, tie.CastingVoteUsed));

        var chairAbstained = Voting.DecideCircular(Default, 3, 4, 4, yes: 1, no: 1, abstain: 2, chairVotedYes: null, false, false);
        Assert.Equal(ResolutionOutcome.Rejected, chairAbstained.Outcome);
    }

    [Fact]
    public void Circular_with_quorum_rule_and_unanimity_are_configurable()
    {
        var quorum = new CircularResolutionOptions { RequireAllToTakePart = false };
        Assert.True(Voting.DecideCircular(quorum, 3, 4, 4, 2, 1, 0, null, false, false).IsValid);
        Assert.False(Voting.DecideCircular(quorum, 3, 4, 4, 2, 0, 0, null, false, false).IsValid);

        var unanimous = new CircularResolutionOptions { RequireUnanimity = true };
        Assert.Equal(ResolutionOutcome.Adopted, Voting.DecideCircular(unanimous, 3, 4, 4, 4, 0, 0, null, false, false).Outcome);
        Assert.Equal(ResolutionOutcome.Rejected, Voting.DecideCircular(unanimous, 3, 4, 4, 3, 0, 1, null, false, false).Outcome);
        Assert.Equal(ResolutionOutcome.Rejected, Voting.DecideCircular(unanimous, 3, 4, 4, 3, 1, 0, null, false, false).Outcome);
    }

    [Fact]
    public void Circular_with_conflicts_counts_only_eligible_members()
    {
        // One of four conflicted: three eligible; the Präsident is conflicted, so a tie is rejected.
        var tie = Voting.DecideCircular(Default, 3, 4, 3, yes: 1, no: 1, abstain: 1, chairVotedYes: null, chairConflicted: true, requiresAll: false);
        Assert.Equal((true, ResolutionOutcome.Rejected, false), (tie.IsValid, tie.Outcome, tie.CastingVoteUsed));

        var allYes = Voting.DecideCircular(Default, 3, 4, 3, yes: 3, no: 0, abstain: 0, null, false, requiresAll: true);
        Assert.Equal(ResolutionOutcome.Adopted, allYes.Outcome);
        var oneAbstains = Voting.DecideCircular(Default, 3, 4, 3, yes: 2, no: 0, abstain: 1, null, false, requiresAll: true);
        Assert.Equal(ResolutionOutcome.Rejected, oneAbstains.Outcome);
    }
}
