using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

/// <summary>The page search (Members.tsx) and the CSV export share this filter, so a member is found by name, e-mail and number.</summary>
public class MemberCsvTests
{
    private static Member Member(int? number = 1, string firstName = "Anna", string lastName = "Musterfrau", string email = "anna@example.org", string? callSign = null) =>
        new() { Number = number, FirstName = firstName, LastName = lastName, Email = email, CallSign = callSign };

    [Fact]
    public void Search_finds_a_member_by_its_number()
    {
        Assert.True(MemberCsv.Matches(Member(42), "42"));
        Assert.False(MemberCsv.Matches(Member(43), "42"));
        Assert.True(MemberCsv.Matches(Member(42), "4")); // the search stays a substring match
    }

    [Fact]
    public void Empty_or_null_search_matches_every_member()
    {
        Assert.True(MemberCsv.Matches(Member(42), null));
        Assert.True(MemberCsv.Matches(Member(42), ""));
        Assert.True(MemberCsv.Matches(Member(null), ""));
    }

    [Fact]
    public void Name_email_and_call_sign_still_match()
    {
        var m = Member(7, "Örjan", "Musterfrau", "oe9@example.org", "OE9XYZ");
        Assert.True(MemberCsv.Matches(m, "örjan")); // case-insensitive, umlauts as typed
        Assert.True(MemberCsv.Matches(m, "Musterfrau"));
        Assert.True(MemberCsv.Matches(m, "oe9@example.org"));
        Assert.True(MemberCsv.Matches(m, "oe9x")); // call sign
        Assert.False(MemberCsv.Matches(m, "bert"));
    }

    [Fact]
    public void A_null_number_does_not_match_a_number_query()
    {
        var m = Member(null, "Anna", "Musterfrau");
        Assert.False(MemberCsv.Matches(m, "42"));
        Assert.False(MemberCsv.Matches(m, "null")); // no number is rendered, not even as text
        Assert.False(MemberCsv.Matches(m, "1"));
    }
}