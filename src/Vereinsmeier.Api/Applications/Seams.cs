using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Applications;

/// <summary>Called by the admission inside its transaction, before the final save; only queue mails and add entities here.</summary>
public interface IAdmissionFollowUp
{
    /// <param name="members">The applicant first, then the household members.</param>
    Task AdmittedAsync(MembershipApplication application, IReadOnlyList<Member> members, CancellationToken ct = default);
}

/// <summary>Runs once per day after 08:00 Vienna time (worker role), each job in its own scope. Must be idempotent.</summary>
public interface IDailyMemberJob
{
    string Name { get; }
    Task<int> RunAsync(CancellationToken ct = default);
}
