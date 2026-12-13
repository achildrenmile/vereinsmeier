using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Tests;

public class PrivacyRuleTests
{
    private static DateOnly D(string s) => DateOnly.Parse(s, System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("2027-01-10", 0, "2027-02-10")] // UC-P-03
    [InlineData("2027-01-31", 0, "2027-02-28")]
    [InlineData("2028-01-31", 0, "2028-02-29")]
    [InlineData("2026-12-31", 0, "2027-01-31")]
    [InlineData("2027-01-31", 1, "2027-03-31")]
    [InlineData("2027-01-10", 2, "2027-04-10")]
    public void A_request_is_due_one_month_after_receipt(string received, int extension, string due) =>
        Assert.Equal(D(due), PrivacyDeadlines.RequestDue(D(received), extension));

    [Theory]
    [InlineData("2027-02-10", null)]
    [InlineData("2027-02-13", "Samstag")]
    [InlineData("2027-02-14", "Sonntag")]
    [InlineData("2027-03-29", "Feiertag (Ostermontag)")]
    [InlineData("2027-05-06", "Feiertag (Christi Himmelfahrt)")]
    [InlineData("2027-05-17", "Feiertag (Pfingstmontag)")]
    [InlineData("2027-05-27", "Feiertag (Fronleichnam)")]
    [InlineData("2027-10-26", "Feiertag (Nationalfeiertag)")]
    public void Weekends_and_holidays_are_named(string day, string? text) => Assert.Equal(text, PrivacyDeadlines.NonWorkingDay(D(day)));

    [Theory]
    [InlineData("2026-12-11T18:00", "14.12.2026, 18:00 Uhr")] // UC-P-04: Friday to Monday
    [InlineData("2027-03-27T18:00", "30.03.2027, 19:00 Uhr")] // 72 real hours across the change to summer time
    [InlineData("2027-10-30T18:00", "02.11.2027, 17:00 Uhr")]
    [InlineData("2027-10-31T02:30", "03.11.2027, 01:30 Uhr")] // exists twice: the first one counts
    public void A_breach_is_due_after_72_hours(string known, string due)
    {
        var at = ClubTime.FromLocal(DateTime.Parse(known, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(due, ClubTime.Text(PrivacyDeadlines.BreachDue(at)));
        Assert.Equal(TimeSpan.FromHours(72), PrivacyDeadlines.BreachDue(at) - at);
    }

    [Fact]
    public void A_time_skipped_in_spring_is_refused() =>
        Assert.Throws<DomainException>(() => ClubTime.FromLocal(new DateTime(2027, 3, 28, 2, 30, 0)));

    private static Processor Complete() => new()
    {
        Name = "Beispieldienst", Kind = ProcessorKind.Processor, ServiceKey = ExternalServices.AiRecognition, Purpose = "Texterkennung", DataCategories = "Belege",
        Place = "Musterland", ThirdCountry = false, AgreementDate = new DateOnly(2026, 12, 1), AgreementUrl = "https://example.org/avv", ActivityIds = [Guid.NewGuid()],
    };

    [Fact]
    public void Every_missing_content_of_a_processor_is_named()
    {
        var today = new DateOnly(2026, 12, 12);
        Assert.Empty(ProcessorRules.Missing(Complete(), today));
        Assert.Equal(7, ProcessorRules.Missing(new Processor { Name = "X" }, today).Count);

        void Lacks(string label, Action<Processor> change)
        {
            var p = Complete();
            change(p);
            Assert.Contains(label, Assert.Single(ProcessorRules.Missing(p, today)));
        }
        Lacks("Zweck", p => p.Purpose = " ");
        Lacks("Datenkategorien", p => p.DataCategories = "");
        Lacks("Ort", p => p.Place = "");
        Lacks("Drittland", p => p.ThirdCountry = null);
        Lacks("Garantien", p => p.ThirdCountry = true);
        Lacks("Geprüfte Angaben", p => p.Place = "USA [bitte prüfen: Ort]");
        Lacks("Geprüfte Angaben", p => (p.ThirdCountry, p.Safeguards) = (true, "[bitte prüfen: Garantien]"));
        Lacks("Auftragsverarbeitungsvertrag (", p => p.AgreementUrl = null);
        Lacks("Datum", p => p.AgreementDate = null);
        Lacks("Datum", p => p.AgreementDate = today.AddDays(1));
        Lacks("Verarbeitungsverzeichnis", p => p.ActivityIds = []);
        Lacks("beendet", p => p.EndedOn = today);

        // Without a third country the form hides the safeguards, so a mark left there by the template must not block the entry.
        var inside = Complete();
        (inside.ThirdCountry, inside.Safeguards) = (false, "[bitte prüfen: Garantien]");
        Assert.Empty(ProcessorRules.Missing(inside, today));

        var recipient = Complete();
        (recipient.Kind, recipient.AgreementDate, recipient.AgreementUrl) = (ProcessorKind.Recipient, null, null);
        Assert.Empty(ProcessorRules.Missing(recipient, today));
    }

    [Fact]
    public void Templates_are_complete_and_take_the_periods_from_the_settings()
    {
        var club = new ClubOptions { PersonalDataRetentionMonths = 17, FinancialRetentionYears = 3 };
        club.Application.ClosedRetentionMonths = 5;
        var settings = new PrivacySettings { RequestRetentionMonths = 29 };
        Assert.Equal(ProcessingTemplates.All.Count, ProcessingTemplates.All.Select(t => t.Key).Distinct().Count());
        foreach (var t in ProcessingTemplates.All)
        {
            Assert.All(new[] { t.Title, t.Purpose, t.LegalBasis, t.PersonCategories, t.DataCategories, t.Recipients }, x => Assert.False(string.IsNullOrWhiteSpace(x)));
            Assert.NotEqual("", RetentionPeriods.For(t.Key, club, settings));
        }
        Assert.Contains("17 Monate nach dem Austritt", RetentionPeriods.For(ProcessingTemplates.Members, club, settings));
        Assert.Contains("5 Monate nach dem Abschluss", RetentionPeriods.For(ProcessingTemplates.Applications, club, settings));
        Assert.Contains("29 Monate nach der Beantwortung", RetentionPeriods.For(ProcessingTemplates.Privacy, club, settings));
        // External auditors follow the same setting as former members (RetentionService), names in reports stay.
        Assert.Contains("17 Monate nach dem letzten Tag der letzten Funktionsperiode", RetentionPeriods.For(ProcessingTemplates.Auditors, club, settings));
        Assert.Contains("Prüfberichten bleiben die Namen", RetentionPeriods.For(ProcessingTemplates.Auditors, club, settings));
        // Never less than the legal minimum.
        Assert.Contains("mindestens 7 Jahre ab", RetentionPeriods.For(ProcessingTemplates.Cash, club, settings));
        Assert.Equal("", RetentionPeriods.For(null, club, settings));
    }

    [Fact]
    public void A_long_entry_continues_on_further_pages_of_the_record()
    {
        // About 65 lines fit on a page. A table row cannot continue on the next one, the rest would be cut off.
        var entry = new SnapshotEntry("Lang", string.Join("\n", Enumerable.Range(1, 400).Select(n => $"Zeile {n}")), "x", "x", "x", "x", [], "x", "x", "x");
        var version = new RecordVersion { Number = 1, ApprovedOn = new DateOnly(2026, 12, 12), ApprovedBy = "tester" };
        var pdf = Vereinsmeier.Api.Documents.ProcessingRecordPdf.Render(new ClubOptions { Name = "Testverein" }, version, new RecordSnapshot("Testverein", "", null, null, null, [entry]));
        using var document = PdfSharp.Pdf.IO.PdfReader.Open(new MemoryStream(pdf), PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        Assert.InRange(document.PageCount, 7, 10);
    }
}
