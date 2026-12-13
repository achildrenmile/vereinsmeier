using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;
using Vereinsmeier.Api.Tasks;

namespace Vereinsmeier.Tests;

public class TaskRuleTests
{
    private static readonly DateOnly Due = new(2027, 3, 31);
    private static ClubTask Task(DateOnly? assigned = null) => new() { DueOn = Due, AssignedOn = assigned ?? new(2027, 1, 10) };

    [Fact]
    public void Reminders_come_3_days_before_on_the_due_date_and_then_weekly()
    {
        var t = Task();
        var sent = new List<DateOnly>();
        for (var day = new DateOnly(2027, 1, 10); day <= new DateOnly(2027, 4, 22); day = day.AddDays(1))
            if (TaskRules.ReminderDue(t, day) is { } date)
            {
                Assert.Equal(day, date);
                sent.Add(day);
                t.RemindedFor = date;
            }
        Assert.Equal([new(2027, 3, 28), new(2027, 3, 31), new(2027, 4, 7), new(2027, 4, 14), new(2027, 4, 21)], sent);
    }

    [Fact]
    public void After_a_pause_only_the_latest_missed_reminder_is_sent()
    {
        var t = Task();
        t.RemindedFor = new(2027, 3, 28);
        Assert.Equal(new DateOnly(2027, 4, 14), TaskRules.ReminderDue(t, new(2027, 4, 16)));
        t.RemindedFor = new(2027, 4, 14);
        Assert.Null(TaskRules.ReminderDue(t, new(2027, 4, 16)));
        Assert.Equal(new DateOnly(2027, 4, 21), TaskRules.ReminderDue(t, new(2027, 4, 21)));
    }

    [Theory]
    [InlineData("2027-03-28", "2027-03-30", null)] // assigned on the first reminder date: the mail about the assignment is enough
    [InlineData("2027-03-29", "2027-03-31", "2027-03-31")]
    [InlineData("2027-03-31", "2027-04-06", null)]
    [InlineData("2027-04-02", "2027-04-07", "2027-04-07")] // an overdue task given to somebody else
    public void Dates_up_to_the_day_of_the_assignment_are_not_reminded(string assigned, string today, string? expected) =>
        Assert.Equal(expected is null ? null : DateOnly.Parse(expected), TaskRules.ReminderDue(Task(DateOnly.Parse(assigned)), DateOnly.Parse(today)));

    [Theory]
    [InlineData(ClubTaskStatus.Done)]
    [InlineData(ClubTaskStatus.Dropped)]
    public void A_closed_task_is_neither_reminded_nor_overdue(ClubTaskStatus status)
    {
        var t = Task();
        t.Status = status;
        Assert.Null(TaskRules.ReminderDue(t, new(2027, 4, 7)));
        Assert.False(TaskRules.Overdue(t, new(2027, 4, 7)));
    }

    [Fact]
    public void A_task_is_overdue_from_the_day_after_the_due_date()
    {
        Assert.False(TaskRules.Overdue(Task(), Due));
        Assert.True(TaskRules.Overdue(Task(), Due.AddDays(1)));
    }

    [Fact]
    public void Only_closed_tasks_without_a_resolution_are_deleted_after_the_configured_period()
    {
        var club = new ClubOptions();
        var t = Task();
        Assert.Null(TaskRules.DeletedFrom(t, club));
        (t.Status, t.ClosedOn) = (ClubTaskStatus.Done, new(2027, 4, 1));
        Assert.Equal(new DateOnly(2029, 4, 1), TaskRules.DeletedFrom(t, club));
        club.Tasks.RetentionMonths = 6;
        Assert.Equal(new DateOnly(2027, 10, 1), TaskRules.DeletedFrom(t, club));
        t.ResolutionId = Guid.NewGuid();
        Assert.Null(TaskRules.DeletedFrom(t, club));
    }

    [Theory]
    [InlineData("Mit Otto Offline geholt", "Mit [andere Person] geholt")]
    [InlineData("Otto hat Offlines Zelt, Max Muster die Plane", "[andere Person] hat [andere Person] Zelt, Max Muster die Plane")]
    [InlineData("max berger und Anna Muster, nicht Muster", "[andere Person] und [andere Person], nicht Muster")]
    [InlineData("Ernst fragen, es ist ernst", "[andere Person] fragen, es ist ernst")]
    [InlineData("otto@example.org oder max@example.org", "[andere Person] oder max@example.org")]
    [InlineData("Tel. 0660 1234567, meine: 0660/765 43 21", "Tel. [andere Person], meine: 0660/765 43 21")]
    [InlineData("Rückruf +43 660 1234567 am 31.03.2027 um 18:00, 2027-03-31, 1200 €", "Rückruf [andere Person] am 31.03.2027 um 18:00, 2027-03-31, 1200 €")]
    [InlineData("IBAN AT61 1904 3002 3457 3201 von OE0ABC", "IBAN [andere Person] von [andere Person]")]
    [InlineData("Ottomane kaufen", "Ottomane kaufen")]
    [InlineData(null, null)]
    public void Other_people_are_masked_in_the_export(string? text, string? expected)
    {
        var max = new Vereinsmeier.Api.Members.Member { FirstName = "Max", LastName = "Muster", Email = "max@example.org", Phone = "0660 7654321", CallSign = "OE0MAX" };
        Assert.Equal(expected, TaskPersonalData.Masker(max, ["Otto Offline", "Max Berger", "Anna Muster", "Ernst von Beispiel", "Max Muster"], ["OE0ABC", "OE0MAX"])(text));
    }

    [Fact]
    public void The_record_of_processing_names_the_configured_period()
    {
        var club = new ClubOptions();
        club.Tasks.RetentionMonths = 7;
        Assert.Contains(ProcessingTemplates.All, t => t.Key == ProcessingTemplates.Tasks);
        Assert.Contains("7 Monate nach dem Abschluss", RetentionPeriods.For(ProcessingTemplates.Tasks, club, new PrivacySettings()));
    }
}
