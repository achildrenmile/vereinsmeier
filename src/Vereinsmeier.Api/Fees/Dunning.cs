using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

public sealed record DunningAction(FeeClaim Claim, DunningLevelOption Level);

public static class Dunning
{
    /// <summary>Claims that reach a higher dunning level today. Only the highest due level is sent.</summary>
    public static List<DunningAction> Due(IEnumerable<FeeClaim> claims, DateOnly today, ClubOptions club)
    {
        var levels = club.DunningLevels.OrderBy(l => l.Level).ToList();
        var result = new List<DunningAction>();
        foreach (var c in claims.Where(c => c.Status == ClaimStatus.Open && c.Outstanding > 0 && !c.DunningPaused))
        {
            var reached = levels.LastOrDefault(l => c.DueDate.AddDays(l.DaysAfterDue) <= today);
            if (reached is not null && reached.Level > c.DunningLevel)
                result.Add(new DunningAction(c, reached));
        }
        return result;
    }

    public static void MarkSent(DunningAction a, DateOnly today)
    {
        a.Claim.DunningLevel = a.Level.Level;
        a.Claim.LastDunningOn = today;
    }

    /// <summary>
    /// Arrears longer than the configured months: the member is suggested for termination.
    /// The suggestion starts the day after the period has fully elapsed. Nothing ends automatically.
    /// </summary>
    public static bool SuggestTermination(FeeClaim c, DateOnly today, ClubOptions club) =>
        c.Status == ClaimStatus.Open && c.Outstanding > 0 && today > c.DueDate.AddMonths(club.TerminationSuggestionMonths);
}
