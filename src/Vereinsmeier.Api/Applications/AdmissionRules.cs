using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

/// <summary>What an accepted applicant has to pay, and for which fee year.</summary>
public sealed record AdmissionTerms(int FeeYear, decimal MembershipFee, decimal CourseFee, string? CourseFeeReason, DateOnly? ExemptionProofUntil, DateOnly DueOn)
{
    public decimal Total => MembershipFee + CourseFee;
    /// <summary>No membership fee: the admission is effective at once, even if a course fee is still due.</summary>
    public bool Free => MembershipFee == 0;
}

public static class AdmissionRules
{
    public const decimal MaxAmount = 100_000m;

    /// <summary>An acceptance from 1 December charges the first fee for the next calendar year.</summary>
    public static int FeeYear(DateOnly decidedOn) => decidedOn.Month == 12 ? decidedOn.Year + 1 : decidedOn.Year;

    /// <summary>
    /// "MV-A-2026-0007": the letter keeps the normalised form apart from member references ("MV20260007" is not
    /// contained in "MVA20260007"). Only a prefix that is empty or made of the letter A could still collide;
    /// the claim matching therefore skips every credit that carries a known application reference.
    /// </summary>
    public static string Reference(ClubOptions club, int year, int number) => $"{club.ReferencePrefix}-A-{year}-{number:0000}";

    /// <summary>The payment is due when the reminder would go out.</summary>
    public static DateOnly DueOn(DateOnly mailSentOn, ClubOptions club) => mailSentOn.AddDays(club.Application.PaymentReminderDays);

    /// <summary>Fee of the open course; once another course (or none) is open, the fee noted on the application.</summary>
    public static decimal DefaultCourseFee(MembershipApplication a, ClubOptions club) =>
        a.CourseName is null ? 0 : club.Course is { } c && c.Name == a.CourseName ? c.Fee : a.CourseFee;

    /// <summary>
    /// Amount for the list: the fixed one after the acceptance, before that the one to expect (a required proof is
    /// taken as valid). Null if nothing is due or the category no longer exists.
    /// </summary>
    public static decimal? ListTotal(MembershipApplication a, DateOnly today, ClubOptions club)
    {
        if (a.FeeYear is not null) return a.Total;
        if (a.Status is ApplicationStatus.Rejected or ApplicationStatus.Lapsed) return null;
        if (club.FeeCategories.All(c => c.Key != a.FeeCategory)) return null;
        try { return FeeRules.EffectiveCategory(a.FeeCategory, a.BirthDate, DateOnly.MaxValue, today, club).Amount + DefaultCourseFee(a, club); }
        catch (InvalidOperationException) { return null; }
    }

    /// <param name="reasonRequired">False for the preview, where the reason may not have been typed yet.</param>
    public static AdmissionTerms Terms(MembershipApplication a, DateOnly? proofUntil, decimal? courseFee, string? courseFeeReason,
        DateOnly today, ClubOptions club, bool reasonRequired, MemberType memberType = MemberType.Supporting)
    {
        MemberTypes.RequireAdmissible(club, memberType);
        var category = club.FeeCategories.FirstOrDefault(c => c.Key == a.FeeCategory)
            ?? throw new DomainException($"Die Beitragskategorie '{a.FeeCategory}' gibt es nicht mehr. Bitte in den Einstellungen prüfen.");
        if (category.RequiresProof)
        {
            if (proofUntil is null) throw new DomainException($"Für die Kategorie „{category.Label}“ fehlt das Datum, bis zu dem der Nachweis gilt.");
            if (proofUntil < today) throw new DomainException("Der Nachweis ist bereits abgelaufen.");
        }
        decimal membershipFee;
        try { membershipFee = FeeRules.EffectiveCategory(a.FeeCategory, a.BirthDate, proofUntil, today, club).Amount; }
        catch (InvalidOperationException) { throw new DomainException("Für diese Beitragskategorie ist keine gültige Ersatzkategorie eingestellt."); }

        if (!club.PaysFee(memberType)) membershipFee = 0;

        var standard = DefaultCourseFee(a, club);
        var fee = courseFee ?? standard;
        if (fee < 0) throw new DomainException("Die Kursgebühr darf nicht negativ sein.");
        if (fee > MaxAmount) throw new DomainException("Die Kursgebühr ist zu hoch.");
        if (decimal.Round(fee, 2) != fee) throw new DomainException("Die Kursgebühr hat mehr als zwei Nachkommastellen.");
        if (a.CourseName is null && fee != 0) throw new DomainException("Zu diesem Antrag ist kein Kurs gebucht.");
        var reason = fee == standard || string.IsNullOrWhiteSpace(courseFeeReason) ? null : courseFeeReason.Trim();
        if (reasonRequired && fee != standard && reason is null) throw new DomainException("Eine abweichende Kursgebühr braucht eine Begründung.");
        if (reason?.Length > 500) throw new DomainException("Die Begründung ist zu lang (max. 500 Zeichen).");

        return new(FeeYear(today), membershipFee, fee, reason, proofUntil, DueOn(today, club));
    }
}
