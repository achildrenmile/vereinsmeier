using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>The test clock reports UTC as local zone, like a server in a container.</summary>
public class ClubTimeTests
{
    private static DateTimeOffset Utc(string t) => DateTimeOffset.Parse(t + "Z", System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("2026-12-31T22:59:59", "2026-12-31")]
    [InlineData("2026-12-31T23:00:00", "2027-01-01")] // UTC still has the old year
    [InlineData("2026-07-01T21:59:59", "2026-07-01")]
    [InlineData("2026-07-01T22:00:00", "2026-07-02")]
    // Change to summer time on 28 March 2027 at 01:00 UTC: 23 hours
    [InlineData("2027-03-27T22:59:59", "2027-03-27")]
    [InlineData("2027-03-27T23:00:00", "2027-03-28")]
    [InlineData("2027-03-28T21:59:59", "2027-03-28")]
    [InlineData("2027-03-28T22:00:00", "2027-03-29")]
    // Change to winter time on 31 October 2027 at 01:00 UTC: 25 hours
    [InlineData("2027-10-30T21:59:59", "2027-10-30")]
    [InlineData("2027-10-30T22:00:00", "2027-10-31")]
    [InlineData("2027-10-31T22:59:59", "2027-10-31")]
    [InlineData("2027-10-31T23:00:00", "2027-11-01")]
    public void Today_is_the_day_of_the_club_on_a_server_in_utc(string utc, string day) =>
        Assert.Equal(DateOnly.Parse(day), ClubTime.Today(new FixedClock(Utc(utc))));

    [Theory]
    [InlineData("2027-01-01", "2026-12-31T23:00:00", 24)]
    [InlineData("2027-03-28", "2027-03-27T23:00:00", 23)]
    [InlineData("2027-10-31", "2027-10-30T22:00:00", 25)]
    public void A_day_starts_at_local_midnight_and_follows_the_clock_change(string day, string start, int hours)
    {
        var d = DateOnly.Parse(day);
        Assert.Equal(Utc(start), ClubTime.StartOfDay(d));
        Assert.Equal(TimeSpan.Zero, ClubTime.StartOfDay(d).Offset);
        Assert.Equal(TimeSpan.FromHours(hours), ClubTime.StartOfDay(d.AddDays(1)) - ClubTime.StartOfDay(d));
    }

    [Fact]
    public void Zone_is_configurable_and_an_unknown_one_is_an_error()
    {
        Assert.Equal("Europe/Vienna", ClubTime.Find(null).Id);
        Assert.Equal("Europe/Vienna", ClubTime.Find(" ").Id);
        Assert.Equal("Europe/Lisbon", ClubTime.Find("Europe/Lisbon").Id);
        Assert.Contains("Club:TimeZone", Assert.Throws<InvalidOperationException>(() => ClubTime.Find("Europe/Nowhere")).Message);
    }

    [Theory]
    // Meeting on the first day after the change; the deadline day lies before it.
    [InlineData("2027-03-29T16:00:00", "2027-03-26T23:00:00")]
    [InlineData("2027-11-01T17:00:00", "2027-10-29T22:00:00")]
    public void Motion_deadline_ends_at_local_midnight_across_a_clock_change(string starts, string end)
    {
        var gov = new GovernanceService(null!, new FixedClock(Utc(starts)), Options.Create(new ClubOptions()), null!, NullLogger<GovernanceService>.Instance);
        Assert.Equal(Utc(end), gov.MotionDeadline(new Meeting { StartsAt = Utc(starts) }).AddTicks(1));
    }
}

[Trait("Category", "Integration")]
public class ClubDateTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Resolutions_deadlines_and_reports_use_the_club_day_shortly_after_midnight()
    {
        await using var app = new OnboardingApp(pg);
        // 00:30 on New Year's Day for the club, still 31 December in UTC.
        app.Clock.Now = new(2026, 12, 31, 23, 30, 0, TimeSpan.Zero);
        await app.InScopeAsync(async (sp, _) =>
        {
            var r = await sp.GetRequiredService<ResolutionService>().RecordAsync(new(ResolutionBody.Praesidium, "Test", "", 3, 0, 0, null));
            Assert.Equal((new DateOnly(2027, 1, 1), "P-2027-001"), (r.Date, r.Label));
        });

        // § 21: closed at 00:30 on 1 March, so the audit is due four months after that day.
        await app.InScopeAsync(async (_, db) =>
        {
            db.FiscalYears.Add(new FiscalYear { Year = 2026, ClosedAt = new(2027, 2, 28, 23, 30, 0, TimeSpan.Zero) });
            await db.SaveChangesAsync();
            var d = await AuditService.DeadlinesAsync(db, 2026);
            Assert.Equal((new DateOnly(2027, 3, 1), new DateOnly(2027, 7, 1)), (d.StatementOn, d.AuditDue));
        });
        // Last day 1 July; overdue from local midnight on.
        Assert.False(await OverdueAsync(new(2027, 7, 1, 21, 59, 0, TimeSpan.Zero)));
        Assert.True(await OverdueAsync(new(2027, 7, 1, 22, 0, 0, TimeSpan.Zero)));

        Task<bool> OverdueAsync(DateTimeOffset now) => app.InScopeAsync(async (sp, db) =>
        {
            app.Clock.Now = now;
            return (await AuditService.DeadlinesAsync(db, 2026)).AuditOverdue(new AuditorDirectory(db, sp.GetRequiredService<TimeProvider>()).Today);
        });
    }
}
