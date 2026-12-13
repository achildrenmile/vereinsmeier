using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

public sealed record DunningAction(FeeClaim Claim, DunningLevelOption Level);

public static class Dunning
{
    /// <summary>A level never follows the one before sooner than this, unless the settings plan a shorter time.</summary>
    public const int MinimumGapDays = 14;

    /// <summary>The periods run from the due date; after a printed notice that was delivered later, from the delivery.</summary>
    public static DateOnly Start(FeeClaim c) => c is { NotifiedByLetter: true, NotifiedOn: { } on } && on > c.DueDate ? on : c.DueDate;

    public static DateOnly After(DateOnly start, DunningLevelOption l) => start.AddMonths(l.MonthsAfterDue).AddDays(l.DaysAfterDue);

    public static List<DunningLevelOption> Levels(ClubOptions club) => club.DunningLevels.OrderBy(l => l.Level).ToList();

    /// <summary>True if <paramref name="a"/> comes after <paramref name="b"/> for every due date, also around short months.</summary>
    public static bool Later(DunningLevelOption a, DunningLevelOption b) =>
        Enumerable.Range(0, 366).Select(new DateOnly(2027, 3, 1).AddDays).All(d => After(d, a) > After(d, b));

    /// <summary>Days that have to pass after a reminder was really sent before a higher level follows.</summary>
    private static int Gap(FeeClaim c, List<DunningLevelOption> levels, DunningLevelOption next) =>
        levels.LastOrDefault(l => l.Level <= c.DunningLevel) is { } before
            ? Math.Min(MinimumGapDays, After(Start(c), next).DayNumber - After(Start(c), before).DayNumber) : MinimumGapDays;

    /// <summary>Claims that reach a higher dunning level today. Only the highest due level is sent.</summary>
    /// <param name="skip">Members who get no reminders, see <see cref="SkipAsync"/>.</param>
    public static List<DunningAction> Due(IEnumerable<FeeClaim> claims, DateOnly today, ClubOptions club, IReadOnlySet<Guid>? skip = null)
    {
        var levels = Levels(club);
        var result = new List<DunningAction>();
        foreach (var c in claims.Where(c => c.Status == ClaimStatus.Open && c.Outstanding > 0 && skip?.Contains(c.MemberId) != true))
        {
            var reached = levels.LastOrDefault(l => After(Start(c), l) <= today);
            if (reached is null || reached.Level <= c.DunningLevel) continue;
            if (c is { DunningLevel: > 0, LastDunningOn: { } last } && today < last.AddDays(Gap(c, levels, reached))) continue;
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

    /// <summary>Members who get letters instead of mails.</summary>
    public static async Task<HashSet<Guid>> WithoutEmailAsync(VereinsDb db, CancellationToken ct = default) =>
        (await db.Members.Where(m => m.Email.Trim() == "").Select(m => m.Id).ToListAsync(ct)).ToHashSet();

    public static void MarkSent(DunningAction a, DateOnly today)
    {
        a.Claim.DunningLevel = a.Level.Level;
        a.Claim.LastDunningOn = today;
    }

    /// <summary>Marks the reminder and keeps it in the history; the caller saves.</summary>
    public static void Record(VereinsDb db, DunningAction a, DateOnly on, bool byLetter, DateTimeOffset now, string by)
    {
        MarkSent(a, on);
        db.FeeReminders.Add(new FeeReminder { ClaimId = a.Claim.Id, Level = a.Level.Level, Label = a.Level.Label, SentOn = on, ByLetter = byLetter, RecordedAt = now, RecordedBy = by });
    }

    /// <summary>
    /// First day on which the statutes allow ending the membership: the day after the configured months have fully
    /// elapsed. Null while nobody recorded that a member without an e-mail address got the notice.
    /// </summary>
    public static DateOnly? EndingFrom(FeeClaim c, bool withoutEmail, ClubOptions club) =>
        withoutEmail && c.NotifiedOn is null ? null : Start(c).AddMonths(club.TerminationSuggestionMonths).AddDays(1);

    /// <summary>The statutes allow ending the membership because of this claim. Only a suggestion; nothing ends automatically.</summary>
    public static bool SuggestTermination(FeeClaim c, DateOnly today, ClubOptions club, bool withoutEmail = false) =>
        c.Status == ClaimStatus.Open && c.Outstanding > 0 && today >= EndingFrom(c, withoutEmail, club);
}
