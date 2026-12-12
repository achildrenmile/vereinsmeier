using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>Open applications as member records, as they were stored before ADR 0008; admission by resolution still works for them.</summary>
internal static class LegacyApplications
{
    public static async Task<Member> AddAsync(VereinsDb db, TimeProvider clock, string last, string category = "single")
    {
        var member = new Member
        {
            FirstName = "Test", LastName = last, Email = $"{last.ToLowerInvariant()}@example.org", FeeCategory = category,
            Status = MemberStatus.Applied, AppliedOn = DateOnly.FromDateTime(clock.GetLocalNow().DateTime), PrivacyConsentAt = clock.GetUtcNow(),
        };
        db.Members.Add(member);
        await db.SaveChangesAsync();
        return member;
    }
}
