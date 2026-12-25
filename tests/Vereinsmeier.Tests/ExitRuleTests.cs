using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

/// <summary>UC-M-05: which dates and resolutions may end a membership.</summary>
public class ExitRuleTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);
    private static readonly DateOnly Entry = new(2026, 3, 1);

    private static string? Refusal(ExitReason reason, DateOnly date, DateOnly? entry = null, DateOnly? decided = null)
    {
        var member = new Member { Status = MemberStatus.Active, EntryDate = entry ?? Entry };
        var resolution = decided is { } d ? new Resolution { Body = ResolutionBody.Praesidium, Outcome = ResolutionOutcome.Adopted, Date = d } : null;
        try
        {
            MemberLifecycleRules.RequireExitDate(member, reason, date, resolution, Today);
            return null;
        }
        catch (DomainException e)
        {
            return e.Message;
        }
    }

    [Fact]
    public void A_voluntary_exit_is_today_or_later_but_not_after_the_next_year()
    {
        Assert.Null(Refusal(ExitReason.Voluntary, Today));
        Assert.Null(Refusal(ExitReason.Voluntary, new(2026, 12, 31)));
        Assert.Null(Refusal(ExitReason.Voluntary, new(2027, 12, 31)));
        Assert.Contains("Vergangenheit", Refusal(ExitReason.Voluntary, Today.AddDays(-1)));
        Assert.Contains("31.12.2027", Refusal(ExitReason.Voluntary, new(2028, 1, 1)));
    }

    [Fact]
    public void No_exit_is_before_the_entry()
    {
        foreach (var reason in Enum.GetValues<ExitReason>())
            Assert.Contains("Eintritt", Refusal(reason, Entry.AddDays(-1), decided: new(2026, 1, 1)));
        // A member admitted from next month on can only leave from then on.
        Assert.Contains("Eintritt", Refusal(ExitReason.Voluntary, Today, entry: Today.AddDays(20)));
        // After a takeover the entry date may be unknown.
        MemberLifecycleRules.RequireExitDate(new Member { Status = MemberStatus.Active }, ExitReason.Voluntary, Today, null, Today);
    }

    [Theory]
    [InlineData(ExitReason.Arrears)]
    [InlineData(ExitReason.Expelled)]
    public void An_exit_by_resolution_is_not_before_the_resolution(ExitReason reason)
    {
        var decided = Today.AddDays(-5);
        Assert.Null(Refusal(reason, decided, decided: decided));
        Assert.Null(Refusal(reason, Today, decided: decided));
        Assert.Contains("Beschluss", Refusal(reason, decided.AddDays(-1), decided: decided));
        // It takes effect when it is entered: with a later day the member would lose vote and login before the date on record.
        Assert.Contains("Zukunft", Refusal(reason, Today.AddDays(1), decided: decided));
    }

    [Fact]
    public void The_day_of_death_is_a_real_past_date()
    {
        Assert.Null(Refusal(ExitReason.Deceased, Today.AddDays(-40)));
        Assert.Null(Refusal(ExitReason.Deceased, Today));
        Assert.Contains("Zukunft", Refusal(ExitReason.Deceased, Today.AddDays(1)));
    }
}
