using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Tests;

/// <summary>UC-P-06: the twelve months and the reminders, without a database.</summary>
public class YearlyReviewRuleTests
{
    private static readonly DateOnly Done = new(2027, 3, 10);

    [Fact]
    public void A_review_counts_for_twelve_months_and_is_due_on_the_day_after()
    {
        Assert.Equal(ReviewState.Never, ReviewRules.State(null, Done));
        Assert.Equal(new DateOnly(2028, 3, 10), ReviewRules.ValidUntil(Done));
        Assert.Equal(ReviewState.Current, ReviewRules.State(Done, new(2028, 3, 10)));
        Assert.Equal(ReviewState.Due, ReviewRules.State(Done, new(2028, 3, 11)));
        Assert.Equal(ReviewState.Current, ReviewRules.State(Done, Done));
    }

    [Fact]
    public void A_review_of_the_leap_day_is_valid_until_the_last_day_of_february()
    {
        var leap = new DateOnly(2028, 2, 29);
        Assert.Equal(new DateOnly(2029, 2, 28), ReviewRules.ValidUntil(leap));
        Assert.Equal(ReviewState.Current, ReviewRules.State(leap, new(2029, 2, 28)));
        Assert.Equal(ReviewState.Due, ReviewRules.State(leap, new(2029, 3, 1)));
        // The year before a leap year: 28 February plus twelve months is 28 February, the leap day is already late.
        var before = new DateOnly(2027, 2, 28);
        Assert.Equal(new DateOnly(2028, 2, 28), ReviewRules.ValidUntil(before));
        Assert.Equal(ReviewState.Due, ReviewRules.State(before, new(2028, 2, 29)));
    }

    [Fact]
    public void The_twelve_months_count_in_club_time_not_in_UTC()
    {
        // 23:30 UTC on 10 March 2028 is already 11 March in Vienna.
        var late = new FixedClock(new DateTimeOffset(2028, 3, 10, 23, 30, 0, TimeSpan.Zero));
        Assert.Equal(new DateOnly(2028, 3, 11), ClubTime.Today(late));
        Assert.Equal(ReviewState.Due, ReviewRules.State(Done, ClubTime.Today(late)));
        var earlier = new FixedClock(new DateTimeOffset(2028, 3, 10, 21, 30, 0, TimeSpan.Zero));
        Assert.Equal(ReviewState.Current, ReviewRules.State(Done, ClubTime.Today(earlier)));
        // Summer time: 22:30 UTC on 30 June is 00:30 on 1 July.
        Assert.Equal(new DateOnly(2027, 7, 1), ClubTime.Today(new FixedClock(new DateTimeOffset(2027, 6, 30, 22, 30, 0, TimeSpan.Zero))));
    }

    [Theory]
    [InlineData(null, 1, "2027-03-10", true)]
    [InlineData("2027-03-10", 1, "2027-04-09", false)]
    [InlineData("2027-03-10", 1, "2027-04-10", true)]
    [InlineData("2027-01-31", 1, "2027-02-27", false)]
    [InlineData("2027-01-31", 1, "2027-02-28", true)]
    [InlineData("2027-03-10", 3, "2027-05-10", false)]
    [InlineData("2027-03-10", 3, "2027-06-10", true)]
    [InlineData("2027-03-10", 0, "2027-03-11", false)]
    public void The_first_reminder_is_sent_at_once_then_at_most_once_per_interval(string? last, int months, string today, bool due) =>
        Assert.Equal(due, ReviewRules.ReminderDue(last is null ? null : DateOnly.Parse(last), months, DateOnly.Parse(today)));

    [Fact]
    public void Nothing_is_prefilled_and_a_decision_needs_its_reason()
    {
        var review = new PrivacyReview();
        review.Set(ReviewItems.All.Select(i => new ReviewItemState(i.Key, true, null, null, null)).ToList());
        review.BackupTestedOn = new DateOnly(2027, 3, 1);
        review.BackupNote = "Sicherung zurückgespielt, App läuft";
        review.Set(new List<ReviewAssessment>
        {
            new(Guid.NewGuid(), ReviewTopic.DataProtectionOfficer, null, ReviewDecision.NotNeeded, "", DateTimeOffset.UnixEpoch, "x"),
            new(Guid.NewGuid(), ReviewTopic.ImpactAssessment, null, null, "Weil", DateTimeOffset.UnixEpoch, "x"),
        });
        var open = ReviewRules.Open(review, ["Jugendarbeit"], new DateOnly(2027, 3, 10));
        Assert.Equal(3, open.Count);
        Assert.Contains(open, o => o.Contains("Datenschutzbeauftragte") && o.Contains("Begründung fehlt"));
        Assert.Contains(open, o => o.Contains("Folgenabschätzung") && o.Contains("Entscheidung fehlt"));
        Assert.Contains(open, o => o.Contains("Jugendarbeit"));
    }

    [Theory]
    [InlineData("0001-01-01", null, false)]
    [InlineData("2025-12-11", null, false)]
    [InlineData("2025-12-12", null, true)]
    [InlineData("2025-12-13", null, true)]
    [InlineData("2026-12-13", null, false)]
    [InlineData("2027-03-10", "2027-03-10", false)]
    [InlineData("2027-03-11", "2027-03-10", true)]
    [InlineData("2026-12-12", "2027-03-10", false)]
    public void The_restore_test_has_to_be_recent(string tested, string? last, bool counts) =>
        Assert.Equal(counts, ReviewRules.BackupDateProblem(DateOnly.Parse(tested), last is null ? null : DateOnly.Parse(last), new DateOnly(2026, 12, 12).AddDays(last is null ? 0 : 200)) is null);

    [Fact]
    public void The_restore_test_needs_a_date_not_in_the_future_and_a_note()
    {
        var review = new PrivacyReview { BackupTestedOn = new DateOnly(2027, 3, 11) };
        var open = ReviewRules.Open(review, [], new DateOnly(2027, 3, 10));
        Assert.Contains(open, o => o.Contains("Zukunft"));
        Assert.Contains(open, o => o.Contains("Notiz"));
        Assert.Equal(ReviewItems.All.Count, open.Count(o => o.Contains("noch nicht abgehakt")));
    }
}
