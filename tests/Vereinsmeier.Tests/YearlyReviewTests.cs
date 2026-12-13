using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Tests;

/// <summary>UC-P-06 through the API and the daily job. All persons are invented. Every test runs with the limited database account.</summary>
[Trait("Category", "Integration")]
public class YearlyReviewTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post, Put = HttpMethod.Put, Delete = HttpMethod.Delete;

    private static string S(JsonElement e, string name) => e.GetProperty(name).GetString()!;
    private static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();
    private static string[] Open(JsonElement e) => e.GetProperty("open").EnumerateArray().Select(x => x.GetString()!).ToArray();
    private static JsonElement Item(JsonElement review, string key) => review.GetProperty("items").EnumerateArray().Single(i => S(i, "key") == key);
    private static string[] Facts(JsonElement review, string key) => Item(review, key).GetProperty("facts").EnumerateArray().Select(f => S(f, "text")).ToArray();

    private static Task RefusedAsync(OnboardingApp app, HttpMethod method, string url, object? body, string part) =>
        Task.Run(async () => Assert.Contains(part, await OnboardingApp.ErrorAsync(await app.SendAsync(method, url, P, body))));

    private static Task ContactAsync(OnboardingApp app, string? email = "datenschutz@example.org", int? reminderMonths = null) =>
        app.JsonAsync(Put, "/api/privacy/settings", P, new
        {
            controllerDetails = "Testgasse 1, 9999 Teststadt", contactName = email is null ? null : "Dora Muster", contactEmail = email, requestRetentionMonths = 36, reviewReminderMonths = reminderMonths,
        });

    private static Task<int> RemindAsync(OnboardingApp app) =>
        app.InScopeAsync((sp, _) => sp.GetServices<IDailyMemberJob>().OfType<ReviewReminderJob>().Single().RunAsync());

    private static async Task<JsonElement> StartAsync(OnboardingApp app) => await app.JsonAsync(Post, "/api/privacy/reviews", P);

    /// <summary>Ticks everything and decides as a person would; the suggestions are assessed by the caller.</summary>
    private static async Task FillAsync(OnboardingApp app, Guid id, string? skip = null)
    {
        var url = $"/api/privacy/reviews/{id}";
        await app.JsonAsync(Put, $"{url}/backup-test", P, new { testedOn = ClubTime.Today(app.Clock).ToString("yyyy-MM-dd"), note = "Sicherung zurückgespielt, App läuft mit den Daten." });
        foreach (var kind in Enum.GetNames<SecurityCheckKind>())
            await app.JsonAsync(Post, "/api/privacy/security-checks", P, new { kind, doneOn = ClubTime.Today(app.Clock).ToString("yyyy-MM-dd") });
        foreach (var item in ReviewItems.All.Where(i => i.Key != skip))
            await app.JsonAsync(Put, $"{url}/items/{item.Key}", P, new { done = true, note = (string?)null });
        await app.JsonAsync(Put, $"{url}/assessments", P, new { kind = "DataProtectionOfficer", decision = "NotNeeded", reason = "Keine umfangreiche Verarbeitung besonderer Daten." });
        await app.JsonAsync(Put, $"{url}/assessments", P, new { kind = "ImpactAssessment", decision = "NotNeeded", reason = "Kein hohes Risiko für die Betroffenen." });
    }

    [Fact]
    public async Task The_list_of_entrusted_access_is_a_point_of_the_review_with_what_the_app_knows()
    {
        await using var app = new OnboardingApp(pg);
        var review = await StartAsync(app);
        Assert.Equal("/uebergabe/zugaenge", S(Item(review, ReviewItems.Entrusted), "link"));
        Assert.Equal(["Es ist noch nichts erfasst, was Personen anvertraut ist."], Facts(review, ReviewItems.Entrusted));

        var (anna, bert) = (OnboardingApp.Member(1, "Anna", "Muster", "anna@example.org"), OnboardingApp.Member(2, "Bert", "Muster", "bert@example.org", MemberStatus.Left));
        await app.InScopeAsync((_, db) =>
        {
            db.Members.AddRange(anna, bert);
            return db.SaveChangesAsync();
        });
        foreach (var (name, holders) in new[] { ("Girokonto", new[] { anna.Id }), ("Domain", [anna.Id, bert.Id]) })
            await app.JsonAsync(Post, "/api/handover/entries", P, new { kind = "Account", name, holderIds = holders, keptAt = "Passwortmanager des Vereins" });
        Assert.Equal(["2 Einträge, zuletzt geändert am 12.12.2026.", "Wichtige Zugänge mit höchstens einem Halter: 1.", "Einträge, bei denen ein Halter nicht mehr im Verein ist: 1."],
            Facts(await app.JsonAsync(Get, $"/api/privacy/reviews/{Id(review)}", P), ReviewItems.Entrusted));

        // A person ticks the point; without it the review cannot be completed.
        await FillAsync(app, Id(review), skip: ReviewItems.Entrusted);
        await RefusedAsync(app, Post, $"/api/privacy/reviews/{Id(review)}/complete", new { }, "Anvertraute Zugänge: noch nicht abgehakt");
    }

    [Fact]
    public async Task A_review_starts_empty_needs_every_point_and_a_reasoned_assessment_and_is_fixed_afterwards()
    {
        await using var app = new OnboardingApp(pg);
        await ContactAsync(app);
        var status = await app.JsonAsync(Get, "/api/privacy/reviews/status", P);
        Assert.Equal("Never", S(status, "state"));

        var review = await StartAsync(app);
        var id = Id(review);
        await RefusedAsync(app, Post, "/api/privacy/reviews", null, "läuft schon");
        Assert.Equal(1, review.GetProperty("number").GetInt32());
        Assert.Equal(ReviewItems.All.Count, review.GetProperty("items").GetArrayLength());
        // Nothing is ticked and nothing is decided for the person.
        Assert.All(review.GetProperty("items").EnumerateArray(), i => Assert.False(i.GetProperty("done").GetBoolean()));
        Assert.All(review.GetProperty("assessments").EnumerateArray(), a => { Assert.Equal(JsonValueKind.Null, a.GetProperty("decision").ValueKind); Assert.Equal("", S(a, "reason")); });
        Assert.Equal(ReviewItems.All.Count + 4, Open(review).Length);
        var url = $"/api/privacy/reviews/{id}";
        await RefusedAsync(app, Post, $"{url}/complete", new { }, "noch nicht vollständig");

        // The restore test is a date and a note by a person.
        await RefusedAsync(app, Put, $"{url}/items/backup", new { done = true }, "Datum und Notiz");
        await RefusedAsync(app, Put, $"{url}/backup-test", new { testedOn = "2026-12-13", note = "x" }, "Zukunft");
        await RefusedAsync(app, Put, $"{url}/backup-test", new { testedOn = "2026-12-01", note = " " }, "Notiz");
        await RefusedAsync(app, Put, $"{url}/items/unbekannt", new { done = true }, "gibt es nicht");

        await FillAsync(app, id, skip: ReviewItems.Information);
        await RefusedAsync(app, Post, $"{url}/complete", new { }, "Datenschutzinformation: noch nicht abgehakt");
        await app.JsonAsync(Put, $"{url}/items/{ReviewItems.Information}", P, new { done = true, note = "Version 1 passt." });
        // A decision without reason does not count.
        await app.JsonAsync(Put, $"{url}/assessments", P, new { kind = "ImpactAssessment", decision = "Needed", reason = "" });
        await RefusedAsync(app, Post, $"{url}/complete", new { }, "Folgenabschätzung: Begründung fehlt");
        await app.JsonAsync(Put, $"{url}/assessments", P, new { kind = "ImpactAssessment", decision = "NotNeeded", reason = "Kein hohes Risiko." });

        app.Clock.Now = new(2026, 12, 13, 23, 30, 0, TimeSpan.Zero);
        var done = await app.JsonAsync(Post, $"{url}/complete", P, new { summary = "Alles in Ordnung." });
        Assert.True(done.GetProperty("completed").GetBoolean());
        // The real day in club time (23:30 UTC is already the 14th), the user, and twelve months of validity.
        Assert.Equal("2026-12-14", S(done, "completedOn"));
        Assert.Equal("2027-12-14", S(done, "validUntil"));
        Assert.Contains("tester", S(done, "completedBy"));
        Assert.Equal("Current", S(await app.JsonAsync(Get, "/api/privacy/reviews/status", P), "state"));

        // Fixed: no change, no deletion; only a new review.
        await RefusedAsync(app, Put, $"{url}/items/record", new { done = false }, "abgeschlossen");
        await RefusedAsync(app, Put, $"{url}/assessments", new { kind = "ImpactAssessment", decision = "Needed", reason = "anders" }, "abgeschlossen");
        await RefusedAsync(app, Put, $"{url}/backup-test", new { testedOn = "2026-12-02", note = "anders" }, "abgeschlossen");
        await RefusedAsync(app, Post, $"{url}/complete", new { }, "abgeschlossen");
        await RefusedAsync(app, Delete, url, null, "abgeschlossen");
        await app.InScopeAsync(async (_, db) =>
        {
            var row = await db.PrivacyReviews.SingleAsync();
            row.Summary = "nachträglich";
            Assert.Contains("fixed", (await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync())).Message);
            db.ChangeTracker.Clear();
            db.PrivacyReviews.Remove(await db.PrivacyReviews.SingleAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        });

        // The history keeps it, and a new review for the next year gets the next number.
        var second = await StartAsync(app);
        Assert.Equal(2, second.GetProperty("number").GetInt32());
        var list = (await app.JsonAsync(Get, "/api/privacy/reviews", P)).EnumerateArray().ToList();
        Assert.Equal([2, 1], list.Select(r => r.GetProperty("number").GetInt32()));
        Assert.False(list[0].GetProperty("completed").GetBoolean());
        Assert.Equal("Alles in Ordnung.", S(await app.JsonAsync(Get, url, P), "summary"));
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(Delete, $"/api/privacy/reviews/{Id(second)}", P)).StatusCode);
        Assert.Single((await app.JsonAsync(Get, "/api/privacy/reviews", P)).EnumerateArray());

        // Audited with the user, and the chain is intact.
        await app.InScopeAsync(async (_, db) =>
        {
            var audit = await db.AuditEntries.Where(a => a.Entity == nameof(PrivacyReview)).ToListAsync();
            Assert.Contains(audit, a => a.Action == "Added");
            Assert.Contains(audit, a => a.Action == "Modified" && a.Changes.Contains("CompletedAt"));
            Assert.Contains(audit, a => a.Action == "Deleted");
            Assert.All(audit, a => Assert.Equal("tester", a.Actor));
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }

    [Fact]
    public async Task The_checklist_shows_what_the_app_knows_and_the_person_still_ticks()
    {
        await using var app = new OnboardingApp(pg);
        await ContactAsync(app);
        app.Clock.Now = new(2027, 3, 10, 9, 0, 0, TimeSpan.Zero);
        await app.InScopeAsync(async (_, db) =>
        {
            db.DataSubjectRequests.AddRange(
                new DataSubjectRequest { Kind = RequestKind.Access, ReceivedOn = new(2027, 1, 10), Name = "Nina Niemand", CreatedAt = app.Clock.Now, CreatedBy = "x" },
                new DataSubjectRequest { Kind = RequestKind.Erasure, ReceivedOn = new(2027, 3, 1), Name = "Otto Ohne", CreatedAt = app.Clock.Now, CreatedBy = "x" });
            await db.SaveChangesAsync();
        });
        var review = await StartAsync(app);
        Assert.Equal(["2 offene Anfragen.", "1 davon mit abgelaufener Frist."], Facts(review, ReviewItems.Requests));
        Assert.Contains("Das Verzeichnis wurde noch nie freigegeben.", Facts(review, ReviewItems.Record));
        Assert.Contains("Es ist noch keine Datenschutzinformation veröffentlicht.", Facts(review, ReviewItems.Information));
        Assert.Empty(Facts(review, ReviewItems.Backup));
        Assert.True(Item(review, ReviewItems.Requests).GetProperty("facts")[1].GetProperty("attention").GetBoolean());
        Assert.Equal("/datenschutz/anfragen", S(Item(review, ReviewItems.Requests), "link"));
        // The facts are no tick.
        Assert.False(Item(review, ReviewItems.Requests).GetProperty("done").GetBoolean());

        // A completed review keeps the facts of its day.
        await FillAsync(app, Id(review));
        await app.JsonAsync(Post, $"/api/privacy/reviews/{Id(review)}/complete", P, new { });
        await app.InScopeAsync(async (_, db) =>
        {
            db.DataSubjectRequests.RemoveRange(await db.DataSubjectRequests.ToListAsync());
            await db.SaveChangesAsync();
        });
        var kept = await app.JsonAsync(Get, $"/api/privacy/reviews/{Id(review)}", P);
        Assert.Equal(["2 offene Anfragen.", "1 davon mit abgelaufener Frist."], Facts(kept, ReviewItems.Requests));

        var pdf = await app.SendAsync(Get, $"/api/privacy/reviews/{Id(review)}/review.pdf", P);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.Equal("%PDF"u8.ToArray(), (await pdf.Content.ReadAsByteArrayAsync())[..4]);
        var text = PrivacyReviewPdf.PlainText(new ClubOptions { Name = "Testverein" }, (await app.InScopeAsync(async (sp, _) => (await sp.GetRequiredService<PrivacyReviewService>().GetAsync(Id(review)))!)));
        Assert.Contains("Keine umfangreiche Verarbeitung besonderer Daten.", text);
        Assert.Contains("1 davon mit abgelaufener Frist.", text);
        Assert.Contains("10.03.2027", text);
        Assert.Contains("Sicherung zurückgespielt", text);
    }

    [Fact]
    public async Task New_processing_the_app_sees_is_assessed_separately()
    {
        await using var app = new OnboardingApp(pg);
        await ContactAsync(app);
        await app.InScopeAsync(async (_, db) =>
        {
            var kid = OnboardingApp.Member(1, "Kim", "Klein", "kim@example.org");
            kid.BirthDate = new DateOnly(2016, 5, 1);
            var adult = OnboardingApp.Member(2, "Alex", "Alt", "alex@example.org");
            adult.BirthDate = new DateOnly(1980, 5, 1);
            db.Members.AddRange(kid, adult);
            db.RecognitionSettings.Add(new Vereinsmeier.Api.Recognition.RecognitionSetting { Enabled = true });
            db.Processors.Add(new Processor { Name = "KI-Anbieter", Kind = ProcessorKind.Processor, ServiceKey = ExternalServices.AiRecognition, UpdatedAt = DateTimeOffset.UnixEpoch, UpdatedBy = "x" });
            await db.SaveChangesAsync();
        });
        var review = await StartAsync(app);
        var url = $"/api/privacy/reviews/{Id(review)}";
        Assert.Equal(["KI-Erkennung von Bildern und Scans", "Jugendarbeit"], review.GetProperty("suggestions").EnumerateArray().Select(s => S(s, "subject")));
        Assert.Contains("eingeschaltet", review.GetProperty("suggestions")[0].GetProperty("reason").GetString());
        Assert.Contains("1 aktive Mitglieder sind unter 18.", review.GetProperty("suggestions")[1].GetProperty("reason").GetString());
        await FillAsync(app, Id(review));
        await RefusedAsync(app, Post, $"{url}/complete", new { }, "Neue Verarbeitung „KI-Erkennung von Bildern und Scans“: noch nicht eingeschätzt");

        // The person decides, with a reason; an assessment without one is refused at the end.
        await app.JsonAsync(Put, $"{url}/assessments", P, new { kind = "NewProcessing", subject = "Jugendarbeit", decision = "NotNeeded" });
        await app.JsonAsync(Put, $"{url}/assessments", P, new { kind = "NewProcessing", subject = "KI-Erkennung von Bildern und Scans", decision = "Needed", reason = "Fotos von Kindern: Folgenabschätzung machen." });
        await RefusedAsync(app, Post, $"{url}/complete", new { }, "„Jugendarbeit“: Entscheidung und Begründung fehlen");
        var again = await app.JsonAsync(Put, $"{url}/assessments", P, new { kind = "NewProcessing", subject = "jugendarbeit", decision = "NotNeeded", reason = "Nur Namen und Geburtsjahr." });
        Assert.Equal(4, again.GetProperty("assessments").GetArrayLength());
        Assert.All(again.GetProperty("suggestions").EnumerateArray(), s => Assert.True(s.GetProperty("assessed").GetBoolean()));
        await RefusedAsync(app, Put, $"{url}/assessments", new { kind = "NewProcessing", subject = " ", decision = "NotNeeded", reason = "x" }, "Bezeichnung");
        await RefusedAsync(app, Delete, $"{url}/assessments/{again.GetProperty("assessments")[0].GetProperty("id").GetGuid()}", null, "gehört immer zur Prüfung");
        // Another processing of the person's own can be added and removed.
        var own = await app.JsonAsync(Put, $"{url}/assessments", P, new { kind = "NewProcessing", subject = "Newsletter", decision = "NotNeeded", reason = "Nur Mitglieder." });
        var ownId = own.GetProperty("assessments").EnumerateArray().Single(a => S(a, "subject") == "Newsletter").GetProperty("id").GetGuid();
        await app.JsonAsync(Delete, $"{url}/assessments/{ownId}", P);
        Assert.True((await app.JsonAsync(Post, $"{url}/complete", P, new { })).GetProperty("completed").GetBoolean());
    }

    [Fact]
    public async Task The_dashboard_status_and_the_reminder_follow_the_twelve_months()
    {
        await using var app = new OnboardingApp(pg);
        await ContactAsync(app);
        app.Clock.Now = new(2027, 3, 10, 9, 0, 0, TimeSpan.Zero);
        // Never done: due at once, one mail, then nothing the same month.
        var status = await app.JsonAsync(Get, "/api/privacy/reviews/status", P);
        Assert.Equal("Never", S(status, "state"));
        Assert.Contains("noch nie", S(status, "message"));
        Assert.Equal(1, await RemindAsync(app));
        Assert.Equal(0, await RemindAsync(app));
        app.Clock.Now = new(2027, 4, 9, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, await RemindAsync(app));
        app.Clock.Now = new(2027, 4, 10, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, await RemindAsync(app));
        var mails = await app.MailsAsync(ReviewReminderJob.Kind);
        Assert.Equal(2, mails.Count);
        Assert.All(mails, m => Assert.Equal("datenschutz@example.org", m.To));
        Assert.Contains("https://app.example.org/datenschutz/pruefung", mails[0].Body);
        Assert.DoesNotContain("Dora", mails[0].Body);

        // Done on 2027-04-12: no reminder for twelve months, the dashboard stays quiet.
        app.Clock.Now = new(2027, 4, 12, 9, 0, 0, TimeSpan.Zero);
        var review = await StartAsync(app);
        await FillAsync(app, Id(review));
        await app.JsonAsync(Post, $"/api/privacy/reviews/{Id(review)}/complete", P, new { });
        app.Clock.Now = new(2028, 4, 12, 9, 0, 0, TimeSpan.Zero);
        status = await app.JsonAsync(Get, "/api/privacy/reviews/status", P);
        Assert.Equal("Current", S(status, "state"));
        Assert.Equal("2028-04-12", S(status, "validUntil"));
        Assert.Equal(0, await RemindAsync(app));

        // Older than twelve months: the dashboard shows it and the contact person is reminded, once, then monthly.
        app.Clock.Now = new(2028, 4, 13, 9, 0, 0, TimeSpan.Zero);
        status = await app.JsonAsync(Get, "/api/privacy/reviews/status", P);
        Assert.Equal("Due", S(status, "state"));
        Assert.Contains("überfällig", S(status, "message"));
        Assert.Equal(1, await RemindAsync(app));
        Assert.Equal(0, await RemindAsync(app));
        app.Clock.Now = new(2028, 5, 12, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, await RemindAsync(app));
        app.Clock.Now = new(2028, 5, 13, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, await RemindAsync(app));
        Assert.Equal(4, (await app.MailsAsync(ReviewReminderJob.Kind)).Count);
        Assert.Contains("12.04.2027", (await app.MailsAsync(ReviewReminderJob.Kind)).Last().Body);
    }

    [Fact]
    public async Task Security_test_and_hardening_check_are_dates_by_a_person_with_a_reminder_after_twelve_months()
    {
        await using var app = new OnboardingApp(pg);
        await ContactAsync(app);
        const string url = "/api/privacy/security-checks";
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Post, url, "kassier", new { kind = "Hardening", doneOn = "2026-12-01" })).StatusCode);
        await RefusedAsync(app, Post, url, new { kind = "Hardening" }, "Datum fehlt");
        await RefusedAsync(app, Post, url, new { kind = "Hardening", doneOn = "2026-12-13" }, "Zukunft");
        await RefusedAsync(app, Post, url, new { kind = "Hardening", doneOn = "0026-12-01" }, "zehn Jahre");

        var review = await StartAsync(app);
        Assert.Equal(["Sicherheitstest: noch nie vermerkt.", "Härtungscheck: noch nie vermerkt."], Facts(review, ReviewItems.Security));
        var item = $"/api/privacy/reviews/{Id(review)}/items/{ReviewItems.Security}";
        await app.JsonAsync(Post, url, P, new { kind = "SecurityTest", doneOn = "2025-12-01", note = "Durch Test GmbH" });
        await RefusedAsync(app, Put, item, new { done = true }, "Härtungscheck");
        await app.JsonAsync(Post, url, P, new { kind = "Hardening", doneOn = "2026-12-01" });
        await RefusedAsync(app, Put, item, new { done = true }, "älter als zwölf Monate");
        await app.JsonAsync(Put, item, P, new { done = true, note = "Termin im Jänner." });
        // The mail about the review also names the overdue test: one mail, not two.
        Assert.Equal(1, await RemindAsync(app));
        Assert.Contains("Sicherheitstest: zuletzt am 01.12.2025, seit 01.12.2026 überfällig.", Assert.Single(await app.MailsAsync(ReviewReminderJob.Kind)).Body);

        // The latest note counts, also when it corrects the date. The note stays out of the audit log.
        await app.JsonAsync(Post, url, P, new { kind = "SecurityTest", doneOn = "2026-12-10", note = "Durch Test GmbH" });
        await FillAsync(app, Id(review));
        await app.JsonAsync(Post, $"/api/privacy/reviews/{Id(review)}/complete", P, new { });
        app.Clock.Now = app.Clock.Now.AddMonths(6);
        await app.JsonAsync(Post, url, P, new { kind = "Hardening", doneOn = "2026-12-03" });
        Assert.Equal(0, await RemindAsync(app));
        app.Clock.Now = new(2027, 12, 4, 9, 0, 0, TimeSpan.Zero); // the review is valid until the 12th
        var status = await app.JsonAsync(Get, "/api/privacy/reviews/status", P);
        Assert.Equal("Current", S(status, "state"));
        Assert.Equal([false, true], status.GetProperty("security").EnumerateArray().Select(c => c.GetProperty("overdue").GetBoolean()));
        Assert.Equal(1, await RemindAsync(app));
        Assert.Equal(0, await RemindAsync(app));
        var mail = Assert.Single(await app.MailsAsync(ReviewReminderJob.SecurityKind));
        Assert.Contains("Härtungscheck: zuletzt am 03.12.2026, seit 03.12.2027 überfällig.", mail.Body);
        Assert.DoesNotContain("Sicherheitstest:", mail.Body);
        await app.JsonAsync(Post, url, P, new { kind = "Hardening", doneOn = "2027-12-04" });
        Assert.Equal(0, await RemindAsync(app));
        await app.InScopeAsync(async (_, db) =>
        {
            var audit = await db.AuditEntries.Where(a => a.Entity == nameof(SecurityCheck)).ToListAsync();
            Assert.Equal(await db.SecurityChecks.CountAsync(), audit.Count);
            Assert.All(audit, a => Assert.DoesNotContain("GmbH", a.Changes));
            db.SecurityChecks.Remove(await db.SecurityChecks.FirstAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        });
    }

    [Fact]
    public async Task Two_jobs_at_the_same_time_send_one_reminder_and_the_interval_is_a_setting()
    {
        await using var app = new OnboardingApp(pg);
        await ContactAsync(app, reminderMonths: 3);
        Assert.Equal(3, (await app.JsonAsync(Get, "/api/privacy/settings", P)).GetProperty("reviewReminderMonths").GetInt32());
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RemindAsync(app)));
        Assert.Equal(1, results.Sum());
        Assert.Single(await app.MailsAsync(ReviewReminderJob.Kind));
        app.Clock.Now = app.Clock.Now.AddMonths(2);
        Assert.Equal(0, await RemindAsync(app));
        app.Clock.Now = app.Clock.Now.AddMonths(1);
        Assert.Equal(1, await RemindAsync(app));

        await RefusedAsync(app, Put, "/api/privacy/settings", new { controllerDetails = "x", requestRetentionMonths = 36, reviewReminderMonths = 13 }, "zwischen 1 und 12");
        // A page that does not send the setting leaves it as it is.
        await app.JsonAsync(Put, "/api/privacy/settings", P, new { controllerDetails = "x", requestRetentionMonths = 36 });
        Assert.Equal(3, (await app.JsonAsync(Get, "/api/privacy/settings", P)).GetProperty("reviewReminderMonths").GetInt32());
    }

    [Fact]
    public async Task Without_a_contact_person_the_Praesidium_is_reminded_and_without_anybody_nothing_is_sent()
    {
        await using var app = new OnboardingApp(pg);
        await ContactAsync(app, email: null);
        Assert.Equal(0, await RemindAsync(app));

        await app.InScopeAsync(async (_, db) =>
        {
            db.Members.AddRange(
                new Member { Number = 1, FirstName = "Paula", LastName = "Test", Email = "praesidentin@example.org", Status = MemberStatus.Active, PraesidiumFunction = "Präsidentin" },
                new Member { Number = 2, FirstName = "Karl", LastName = "Test", Email = "kassier@example.org", Status = MemberStatus.Active, PraesidiumFunction = "Kassier" });
            await db.SaveChangesAsync();
        });
        Assert.Equal(1, await RemindAsync(app));
        var mail = Assert.Single(await app.MailsAsync(ReviewReminderJob.Kind));
        Assert.Equal("praesidentin@example.org", mail.To);
    }

    [Fact]
    public async Task The_limited_account_can_work_with_reviews_but_not_with_the_audit_log()
    {
        var connection = pg.NewDatabase("rv");
        var name = new Npgsql.NpgsqlConnectionStringBuilder(connection).Database!;
        foreach (var privilege in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
            Assert.Equal(true, ScalarAsOwner(name, $"SELECT has_table_privilege('{PostgresFixture.AppAccount}', 'privacy_reviews', '{privilege}')"));
        Assert.Equal(false, ScalarAsOwner(name, $"SELECT has_table_privilege('{PostgresFixture.AppAccount}', 'privacy_reviews', 'TRUNCATE')"));
        Assert.Equal(false, ScalarAsOwner(name, $"SELECT has_table_privilege('{PostgresFixture.AppAccount}', 'audit_entries', 'UPDATE')"));
        Assert.Equal(false, ScalarAsOwner(name, $"SELECT has_schema_privilege('{PostgresFixture.AppAccount}', 'public', 'CREATE')"));
        await using var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(connection).UseSnakeCaseNamingConvention().Options);
        db.PrivacyReviews.Add(new PrivacyReview { Number = 1, StartedAt = DateTimeOffset.UnixEpoch, StartedBy = "x" });
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.PrivacyReviews.CountAsync());
    }

    private object? ScalarAsOwner(string database, string sql)
    {
        using var con = new Npgsql.NpgsqlConnection(pg.Owner(database));
        con.Open();
        using var cmd = new Npgsql.NpgsqlCommand(sql, con);
        return cmd.ExecuteScalar();
    }

    [Fact]
    public async Task A_note_that_names_a_person_does_not_stay_in_the_audit_log()
    {
        await using var app = new OnboardingApp(pg);
        var url = $"/api/privacy/reviews/{Id(await StartAsync(app))}";
        await app.JsonAsync(Put, $"{url}/items/requests", P, new { done = false, note = "Anfrage von Ottilie Quellenfrei offen" });
        await app.JsonAsync(Put, $"{url}/items/requests", P, new { done = false, note = (string?)null });
        await app.JsonAsync(Put, $"{url}/backup-test", P, new { testedOn = "2026-12-01", note = "Quellenfrei hat die Sicherung geprüft" });
        await app.JsonAsync(Put, $"{url}/assessments", P, new { kind = "ImpactAssessment", decision = "NotNeeded", reason = "Quellenfrei ist nicht betroffen" });
        Assert.Equal(0, await app.InScopeAsync((_, db) => db.AuditEntries.CountAsync(a => a.Changes.Contains("Quellenfrei"))));
        // The review itself keeps what was written.
        Assert.Contains("Quellenfrei", await (await app.SendAsync(Get, url, P)).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_restore_test_counts_only_after_the_last_review_or_at_most_twelve_months_back_for_the_first()
    {
        await using var app = new OnboardingApp(pg);
        var url = $"/api/privacy/reviews/{Id(await StartAsync(app))}";
        foreach (var date in new[] { "0001-01-01", "2025-12-11", "2026-12-13" })
            await RefusedAsync(app, Put, $"{url}/backup-test", new { testedOn = date, note = "x" }, date == "2026-12-13" ? "Zukunft" : "höchstens zwölf Monate");
        var ok = await app.JsonAsync(Put, $"{url}/backup-test", P, new { testedOn = "2025-12-12", note = "x" });
        Assert.Equal("2025-12-12", S(ok, "backupTestedOn"));

        // A date stored before the rule, or an old one, keeps the point open with the reason.
        await app.InScopeAsync(async (_, db) => { var r = await db.PrivacyReviews.SingleAsync(); r.BackupTestedOn = new DateOnly(1, 1, 1); await db.SaveChangesAsync(); });
        Assert.Contains(Open(await app.JsonAsync(Get, url, P)), o => o.Contains("höchstens zwölf Monate"));

        await FillAsync(app, Id(await app.JsonAsync(Get, url, P)));
        await app.JsonAsync(Post, $"{url}/complete", P, new { });
        // The next review: the test has to be younger than the last review.
        var next = $"/api/privacy/reviews/{Id(await StartAsync(app))}";
        await RefusedAsync(app, Put, $"{next}/backup-test", new { testedOn = "2026-12-12", note = "x" }, "nach der letzten Prüfung vom 12.12.2026");
        app.Clock.Now = app.Clock.Now.AddDays(1);
        await app.JsonAsync(Put, $"{next}/backup-test", P, new { testedOn = "2026-12-13", note = "x" });
    }

    [Fact]
    public async Task Parallel_start_change_discard_and_completion_keep_a_completed_review_fixed()
    {
        await using var app = new OnboardingApp(pg);
        var starts = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => app.SendAsync(Post, "/api/privacy/reviews", P)));
        Assert.Single(starts, r => r.IsSuccessStatusCode);
        for (var round = 0; round < 8; round++)
        {
            app.Clock.Now = app.Clock.Now.AddDays(1);
            var open = await app.InScopeAsync((_, db) => db.PrivacyReviews.Where(r => r.CompletedAt == null).Select(r => (Guid?)r.Id).FirstOrDefaultAsync());
            var id = open ?? Id(await StartAsync(app));
            await FillAsync(app, id);
            var url = $"/api/privacy/reviews/{id}";
            var all = await Task.WhenAll(
                app.SendAsync(Post, $"{url}/complete", P, new { summary = "eins" }),
                app.SendAsync(Put, $"{url}/items/record", P, new { done = false }),
                app.SendAsync(Put, $"{url}/assessments", P, new { kind = "ImpactAssessment", decision = "Needed", reason = "" }),
                app.SendAsync(Post, $"{url}/complete", P, new { summary = "zwei" }),
                app.SendAsync(Delete, url, P));
            Assert.DoesNotContain(all, r => (int)r.StatusCode >= 500);
            Assert.True(new[] { all[0], all[3] }.Count(r => r.IsSuccessStatusCode) <= 1);
            if (!all[0].IsSuccessStatusCode && !all[3].IsSuccessStatusCode) continue;
            var kept = await app.JsonAsync(Get, url, P);
            Assert.True(kept.GetProperty("completed").GetBoolean());
            Assert.All(kept.GetProperty("items").EnumerateArray(), i => Assert.True(i.GetProperty("done").GetBoolean()));
            Assert.All(kept.GetProperty("assessments").EnumerateArray(), a => Assert.NotEqual("", S(a, "reason")));
        }
    }
}
