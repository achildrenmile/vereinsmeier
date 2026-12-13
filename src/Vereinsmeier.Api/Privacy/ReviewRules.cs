using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

public enum ReviewState { Never, Current, Due }

/// <summary>Rules of the yearly review (UC-P-06). Dates are club dates (see <c>ClubTime</c>).</summary>
public static class ReviewRules
{
    public const int Months = 12;

    /// <summary>The last day on which a review counts as current: twelve months after completion. 29 February becomes 28 February.</summary>
    public static DateOnly ValidUntil(DateOnly completedOn) => completedOn.AddMonths(Months);

    /// <summary>"Never" if there is no completed review; "Due" if the last one is older than twelve months.</summary>
    public static ReviewState State(DateOnly? lastCompletedOn, DateOnly today) =>
        lastCompletedOn is not { } last ? ReviewState.Never : today > ValidUntil(last) ? ReviewState.Due : ReviewState.Current;

    /// <summary>
    /// Whether another reminder is due. The first reminder of a cycle is sent at once; the next ones only after the set number of
    /// months since the last one, so the contact person is never flooded.
    /// </summary>
    public static bool ReminderDue(DateOnly? lastReminderOn, int months, DateOnly today) =>
        lastReminderOn is not { } last || today >= last.AddMonths(Math.Max(1, months));

    /// <summary>
    /// Why a date does not count as the restore test of this review, or null. It has to be after the last completed review, so an old
    /// test does not count twice; for the first review at most twelve months back. It cannot lie in the future.
    /// </summary>
    public static string? BackupDateProblem(DateOnly testedOn, DateOnly? lastCompletedOn, DateOnly today)
    {
        if (testedOn > today) return "Das Datum des Tests liegt in der Zukunft.";
        if (lastCompletedOn is { } last)
            return testedOn > last ? null : $"Der Test muss nach der letzten Prüfung vom {ClubTime.Text(last)} stattgefunden haben. Ein älterer Test zählt nicht noch einmal.";
        return testedOn >= today.AddMonths(-Months) ? null : $"Der Test darf höchstens zwölf Monate zurückliegen (frühestens {ClubTime.Text(today.AddMonths(-Months))}).";
    }

    /// <summary>What is missing before a review can be completed; empty: it can.</summary>
    public static List<string> Open(PrivacyReview review, IReadOnlyCollection<string> unassessedSuggestions, DateOnly today, DateOnly? lastCompletedOn = null)
    {
        var open = new List<string>();
        var items = review.Items();
        foreach (var item in ReviewItems.All)
            if (items.FirstOrDefault(i => i.Key == item.Key) is not { Done: true })
                open.Add($"{item.Title}: noch nicht abgehakt");
        if (review.BackupTestedOn is null) open.Add("Test der Datenwiederherstellung: Datum fehlt");
        else if (BackupDateProblem(review.BackupTestedOn.Value, lastCompletedOn, today) is { } problem) open.Add("Test der Datenwiederherstellung: " + problem);
        if (string.IsNullOrWhiteSpace(review.BackupNote)) open.Add("Test der Datenwiederherstellung: Notiz zum Ergebnis fehlt");

        var assessments = review.AssessmentList();
        foreach (var kind in new[] { ReviewTopic.DataProtectionOfficer, ReviewTopic.ImpactAssessment })
        {
            var a = assessments.FirstOrDefault(x => x.Kind == kind);
            if (a?.Decision is null) open.Add($"{Label(kind)}: Entscheidung fehlt");
            else if (string.IsNullOrWhiteSpace(a.Reason)) open.Add($"{Label(kind)}: Begründung fehlt");
        }
        foreach (var a in assessments.Where(x => x.Kind == ReviewTopic.NewProcessing))
            if (a.Decision is null || string.IsNullOrWhiteSpace(a.Reason)) open.Add($"Neue Verarbeitung „{a.Subject}“: Entscheidung und Begründung fehlen");
        foreach (var s in unassessedSuggestions) open.Add($"Neue Verarbeitung „{s}“: noch nicht eingeschätzt");
        return open;
    }

    public static string Label(ReviewTopic kind) => kind switch
    {
        ReviewTopic.DataProtectionOfficer => "Datenschutzbeauftragte/r",
        ReviewTopic.ImpactAssessment => "Datenschutz-Folgenabschätzung",
        _ => "Neue Verarbeitung",
    };
}
