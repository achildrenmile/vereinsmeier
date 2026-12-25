using System.Linq.Expressions;

namespace Vereinsmeier.Api.Members;

/// <summary>
/// Who is a member on a given day (UC-M-05). A voluntary exit takes effect on its date: until the day before the person has all
/// rights and duties, from that day on none. The date decides and not only <see cref="Member.Status"/>, which a job sets afterwards.
/// </summary>
public static class Membership
{
    /// <summary>
    /// Active and not out by that day. Somebody who left later counts for the days before, so a meeting can still be recorded after the exit.
    /// Endings by the club and deaths keep the status they were given when they were entered.
    /// </summary>
    public static Expression<Func<Member, bool>> On(DateOnly day) => m =>
        (m.Status == MemberStatus.Active && (m.ExitDate == null || m.ExitDate > day))
        || (m.Status == MemberStatus.Left && m.AnonymisedAt == null && m.ExitReason == ExitReason.Voluntary && m.ExitDate > day);

    /// <summary>A fee is due for a year in which the person is a member for at least one day; an exit on 1 January is none.</summary>
    public static bool InYear(Member m, int year) => m.ExitDate is not { } exit || exit > new DateOnly(year, 1, 1);

    /// <summary>The exit is entered and has not taken effect yet.</summary>
    public static DateOnly? PlannedExit(Member m) => m.Status == MemberStatus.Active ? m.ExitDate : null;

    /// <summary>
    /// A voluntary exit can be taken back until its date. Entries from before exits waited for their date already have the status
    /// "left"; for them the same applies.
    /// </summary>
    public static bool CanWithdrawExit(Member m, DateOnly today) =>
        m.AnonymisedAt is null && m.Status is (MemberStatus.Active or MemberStatus.Left) && m.ExitReason == ExitReason.Voluntary && m.ExitDate > today;
}
