using System.Globalization;
using System.Text;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

public static class FeeRules
{
    /// <summary>
    /// Effective category on the due date: age-limited and proof-based categories fall back
    /// when the member is too old or the proof has expired.
    /// </summary>
    public static FeeCategoryOption EffectiveCategory(Member m, DateOnly dueDate, ClubOptions club) =>
        EffectiveCategory(m.FeeCategory, m.BirthDate, m.ExemptionProofUntil, dueDate, club);

    /// <summary>The same rule for a person without a member record, e.g. an applicant on the decision date.</summary>
    public static FeeCategoryOption EffectiveCategory(string feeCategory, DateOnly? birthDate, DateOnly? proofUntil, DateOnly dueDate, ClubOptions club)
    {
        var current = club.FeeCategories.FirstOrDefault(c => c.Key == feeCategory)
            ?? throw new InvalidOperationException($"Unknown fee category '{feeCategory}'.");
        for (var guard = 0; guard < 5; guard++)
        {
            var qualifies = true;
            if (current.MaxAge is { } maxAge && (birthDate is null || Age(birthDate.Value, dueDate) > maxAge))
                qualifies = false;
            if (current.RequiresProof && (proofUntil is null || proofUntil < dueDate))
                qualifies = false;
            if (qualifies) return current;
            current = club.FeeCategories.First(c => c.Key == current.FallbackKey);
        }
        throw new InvalidOperationException("Fee category fallback loop.");
    }

    public static int Age(DateOnly birth, DateOnly on)
    {
        var age = on.Year - birth.Year;
        if (on < birth.AddYears(age)) age--;
        return age;
    }

    /// <summary>Members that get a claim: active, not a dependent household member.</summary>
    public static bool IsBillable(Member m) =>
        m.Status == MemberStatus.Active && m.HouseholdHeadId is null && m.Number is not null;

    /// <summary>Structured payment reference, e.g. "MV-2027-0042".</summary>
    public static string Reference(ClubOptions club, int year, int memberNumber) =>
        $"{club.ReferencePrefix}-{year}-{memberNumber:0000}";

    /// <summary>Normalises text for reference search: upper case, letters and digits only.</summary>
    public static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToUpperInvariant(ch));
        }
        return sb.ToString();
    }
}
