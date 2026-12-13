using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>People with an account, a confirmed link and a running term, as an approval or a vote needs them.</summary>
internal static class Officers
{
    /// <param name="people">Account (also the first name) and function; null: a linked member without a term.</param>
    public static async Task<List<Member>> AddAsync(VereinsDb db, params (string Account, string? Function)[] people)
    {
        var result = new List<Member>();
        foreach (var (account, function) in people)
        {
            var m = OnboardingApp.Member(900 + db.Members.Count() + result.Count, account, "Muster", $"{account}@example.org");
            result.Add(m);
            db.Members.Add(m);
            db.AccountLinks.Add(new AccountLink { Subject = account, Username = account, Email = m.Email, MemberId = m.Id, Status = LinkStatus.Confirmed });
            if (function is not null) db.OfficeTerms.Add(Term(m.Id, function));
        }
        await db.SaveChangesAsync();
        return result;
    }

    public static OfficeTerm Term(Guid member, string function) => new()
    {
        MemberId = member, Function = function, RecordedLater = true, AppointedOn = new(2024, 1, 10), StartsOn = new(2024, 1, 10), PlannedEnd = new(2029, 1, 10),
        RecordedAt = new(2024, 1, 10, 9, 0, 0, TimeSpan.Zero),
    };
}
