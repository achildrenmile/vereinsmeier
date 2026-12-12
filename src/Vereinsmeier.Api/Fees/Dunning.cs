using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

public sealed record DunningAction(FeeClaim Claim, DunningLevelOption Level);

public static class Dunning
{
    /// <summary>Claims that reach a higher dunning level today. Only the highest due level is sent.</summary>
    /// <param name="skip">Members who get no reminders, see <see cref="SkipAsync"/>.</param>
    public static List<DunningAction> Due(IEnumerable<FeeClaim> claims, DateOnly today, ClubOptions club, IReadOnlySet<Guid>? skip = null)
    {
        var levels = club.DunningLevels.OrderBy(l => l.Level).ToList();
        var result = new List<DunningAction>();
        foreach (var c in claims.Where(c => c.Status == ClaimStatus.Open && c.Outstanding > 0 && skip?.Contains(c.MemberId) != true))
        {
            var reached = levels.LastOrDefault(l => c.DueDate.AddDays(l.DaysAfterDue) <= today);
            if (reached is not null && reached.Level > c.DunningLevel)
                result.Add(new DunningAction(c, reached));
        }
        return result;
    }

    /// <summary>
    /// People who get neither reminders nor a termination suggestion today: those with a dunning pause and those who
    /// are no longer members. Their claims stay open; the Kassier decides what happens to them.
    /// </summary>
    public static async Task<HashSet<Guid>> SkipAsync(VereinsDb db, DateOnly today, CancellationToken ct = default) =>
        (await DunningPauseService.InForce(db, today).Select(p => p.MemberId)
            .Union(db.Members.Where(m => m.Status != MemberStatus.Active).Select(m => m.Id)).ToListAsync(ct)).ToHashSet();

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
