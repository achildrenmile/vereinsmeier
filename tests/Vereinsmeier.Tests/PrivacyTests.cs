using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Tests;

/// <summary>UC-P-01 to UC-P-05 through the API. All persons are invented.</summary>
[Trait("Category", "Integration")]
public class PrivacyTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post, Put = HttpMethod.Put, Delete = HttpMethod.Delete;

    private static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();
    private static string? S(JsonElement e, string name) => e.GetProperty(name).GetString();
    private static string[] List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToArray();

    private static async Task RefusedAsync(OnboardingApp app, HttpMethod method, string url, object? body, string part, string roles = P) =>
        Assert.Contains(part, await OnboardingApp.ErrorAsync(await app.SendAsync(method, url, roles, body)));

    private static Task<JsonElement> SettingsAsync(OnboardingApp app, string? contact = "datenschutz@example.org", int months = 36) =>
        app.JsonAsync(Put, "/api/privacy/settings", P, new
        {
            controllerDetails = "Testgasse 1, 9999 Teststadt, ZVR 000000000", contactName = contact is null ? null : "Dora Muster", contactEmail = contact, requestRetentionMonths = months,
        });

    private static object Activity(string purpose = "Newsletter verschicken", string basis = "Einwilligung") => new
    {
        title = "Newsletter", purpose, legalBasis = basis, personCategories = "Interessierte", dataCategories = "E-Mail-Adresse",
        recipients = "keine", thirdCountries = "keine", erasureNote = "bei Abmeldung", securityMeasures = "Passwortschutz",
    };

    /// <summary>Replaces what only the club can know, as a person would do.</summary>
    private static async Task CompleteRecordAsync(OnboardingApp app)
    {
        await SettingsAsync(app);
        await app.JsonAsync(Post, "/api/privacy/record/templates", P);
        await app.InScopeAsync(async (_, db) =>
        {
            foreach (var a in await db.ProcessingActivities.ToListAsync())
            {
                static string Fill(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\[bitte ergänzen[^\]]*\]", "ergänzt");
                (a.Purpose, a.LegalBasis, a.PersonCategories, a.DataCategories) = (Fill(a.Purpose), Fill(a.LegalBasis), Fill(a.PersonCategories), Fill(a.DataCategories));
                (a.Recipients, a.ThirdCountries, a.ErasureNote, a.SecurityMeasures) = (Fill(a.Recipients), Fill(a.ThirdCountries), Fill(a.ErasureNote), Fill(a.SecurityMeasures));
            }
            await db.SaveChangesAsync();
        });
    }

    private static async Task<int> ApproveAsync(OnboardingApp app)
    {
        var record = await app.JsonAsync(Get, "/api/privacy/record", P);
        Assert.Empty(List(record, "blockers"));
        return (await app.JsonAsync(Post, "/api/privacy/record/approve", P, new { contentHash = S(record, "contentHash") })).GetProperty("number").GetInt32();
    }

    [Fact]
    public async Task Only_the_Praesidium_has_access_and_the_Kassier_only_to_breaches()
    {
        await using var app = new OnboardingApp(pg);
        foreach (var url in new[] { "settings", "record", "processors", "services", "requests", "information", "consent-texts", "photo-consents" })
        {
            foreach (var role in new[] { "kassier", "mitglied", "rechnungspruefer" })
                Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Get, $"/api/privacy/{url}", role)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(Get, $"/api/privacy/{url}", null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(Get, $"/api/privacy/{url}", "vizepraesident")).StatusCode);
        }
        foreach (var role in new[] { "praesident", "vizepraesident", "kassier" })
            Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(Get, "/api/privacy/breaches", role)).StatusCode);
        foreach (var role in new[] { "mitglied", "rechnungspruefer" })
            Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Get, "/api/privacy/breaches", role)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(Get, "/api/privacy-information", null)).StatusCode);
    }

    [Fact]
    public async Task The_record_needs_complete_entries_and_keeps_approved_versions()
    {
        await using var app = new OnboardingApp(pg);
        await RefusedAsync(app, Post, "/api/privacy/record/approve", new { contentHash = "x" }, "noch keine Einträge");
        await CompleteRecordAsync(app);
        Assert.Equal(0, (await app.JsonAsync(Post, "/api/privacy/record/templates", P)).GetProperty("added").GetInt32());

        // Acceptance criterion: no approval without purpose or legal basis.
        var entry = await app.JsonAsync(Post, "/api/privacy/record/entries", P, Activity(purpose: "", basis: ""));
        Assert.Equal(["Zweck", "Rechtsgrundlage"], List(entry, "missing"));
        var hash = S(await app.JsonAsync(Get, "/api/privacy/record", P), "contentHash");
        await RefusedAsync(app, Post, "/api/privacy/record/approve", new { contentHash = hash }, "Newsletter: Zweck, Rechtsgrundlage ergänzen");

        // A change after the person opened the page is not approved by accident.
        await app.JsonAsync(Put, $"/api/privacy/record/entries/{Id(entry)}", P, Activity());
        await RefusedAsync(app, Post, "/api/privacy/record/approve", new { contentHash = hash }, "inzwischen geändert");
        Assert.Equal(1, await ApproveAsync(app));

        await app.JsonAsync(Put, $"/api/privacy/record/entries/{Id(entry)}", P, Activity(purpose: "Einladungen verschicken"));
        Assert.True((await app.JsonAsync(Get, "/api/privacy/record", P)).GetProperty("changedSinceApproval").GetBoolean());
        app.Clock.Now = app.Clock.Now.AddDays(1);
        Assert.Equal(2, await ApproveAsync(app));
        static string? Purpose(JsonElement v) => S(v.GetProperty("content").GetProperty("entries").EnumerateArray().Single(e => S(e, "title") == "Newsletter"), "purpose");
        Assert.Equal("Newsletter verschicken", Purpose(await app.JsonAsync(Get, "/api/privacy/record/versions/1", P)));
        Assert.Equal("Einladungen verschicken", Purpose(await app.JsonAsync(Get, "/api/privacy/record/versions/2", P)));

        var pdf = await app.SendAsync(Get, "/api/privacy/record/versions/1/record.pdf", P);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.Equal("%PDF"u8.ToArray(), (await pdf.Content.ReadAsByteArrayAsync())[..4]);
        await app.InScopeAsync(async (sp, db) =>
        {
            var (version, content) = (await sp.GetRequiredService<ProcessingRecord>().VersionAsync(1))!.Value;
            var text = ProcessingRecordPdf.PlainText(new ClubOptions { Name = "Testverein" }, version, content);
            Assert.Contains("12.12.2026", text);
            Assert.Contains("tester", text);
            Assert.Contains("Newsletter verschicken", text);

            db.RecordVersions.Attach(version).Property(v => v.ApprovedBy).CurrentValue = "jemand anderer";
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        });
    }

    [Fact]
    public async Task A_changed_retention_period_marks_the_entry_for_review()
    {
        await using var app = new OnboardingApp(pg);
        await CompleteRecordAsync(app);
        await ApproveAsync(app);
        await SettingsAsync(app, months: 24);

        var record = await app.JsonAsync(Get, "/api/privacy/record", P);
        // The notes about deleted logins are kept as long as answered requests, so both entries change.
        var changed = record.GetProperty("entries").EnumerateArray().Where(e => e.GetProperty("needsReview").GetBoolean()).ToList();
        Assert.Equal(new[] { ProcessingTemplates.Login, ProcessingTemplates.Privacy }.Order(), changed.Select(e => S(e, "templateKey")).Order());
        Assert.All(changed, e => Assert.Contains("24 Monate", S(e, "periods")));
        Assert.Equal(2, List(record, "blockers").Count(b => b.Contains("geänderte Löschfristen prüfen")));
        var entry = changed.Single(e => S(e, "templateKey") == ProcessingTemplates.Privacy);
        await RefusedAsync(app, Post, "/api/privacy/record/approve", new { contentHash = S(record, "contentHash") }, "prüfen");
        await RefusedAsync(app, Post, $"/api/privacy/record/entries/{Id(entry)}/reviewed", new { periods = "alt" }, "gerade geändert");
        foreach (var e in changed)
            Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(Post, $"/api/privacy/record/entries/{Id(e)}/reviewed", P, new { periods = S(e, "periods") })).StatusCode);
        Assert.Equal(2, await ApproveAsync(app));
    }

    private static object Service(Guid[] activities, string? url = "https://example.org/avv", string purpose = "Texterkennung") => new
    {
        name = "Beispieldienst", kind = "Processor", serviceKey = ExternalServices.AiRecognition, purpose, dataCategories = "Belege", place = "Musterland",
        thirdCountry = true, safeguards = "Standardvertragsklauseln", agreementDate = "2026-12-01", agreementUrl = url, activityIds = activities,
    };

    private static Task<ServiceGateResult> GateAsync(OnboardingApp app, string key = ExternalServices.AiRecognition) =>
        app.InScopeAsync((sp, _) => sp.GetRequiredService<ExternalServiceGate>().CheckAsync(key));

    [Fact]
    public async Task An_external_service_stays_off_until_the_entry_is_complete_and_released()
    {
        await using var app = new OnboardingApp(pg);
        Assert.False((await GateAsync(app)).Allowed);
        Assert.False((await GateAsync(app, "unbekannt")).Allowed);

        var activity = Id(await app.JsonAsync(Post, "/api/privacy/record/entries", P, Activity()));
        var processor = Id(await app.JsonAsync(Post, "/api/privacy/processors", P, Service([activity], url: null)));
        var url = $"/api/privacy/processors/{processor}";
        async Task<object> SeenAsync() => new { updatedAt = S(Assert.Single((await app.JsonAsync(Get, "/api/privacy/processors", P)).EnumerateArray()), "updatedAt") };
        await RefusedAsync(app, Post, "/api/privacy/processors", Service([activity]), "schon einen Eintrag");
        await RefusedAsync(app, Put, url, Service([Guid.NewGuid()]), "nicht gefunden");

        // Acceptance criterion: incomplete entry, the app refuses and names what is missing.
        await RefusedAsync(app, Post, $"{url}/release", await SeenAsync(), "Auftragsverarbeitungsvertrag (Datei oder Link)");
        var refused = await app.InScopeAsync((sp, _) => Assert.ThrowsAsync<DomainException>(() => sp.GetRequiredService<ExternalServiceGate>().RequireAsync(ExternalServices.AiRecognition)));
        Assert.Contains("Auftragsverarbeitungsvertrag (Datei oder Link)", refused.Message);

        // The agreement as a file.
        async Task<HttpResponseMessage> UploadAsync(byte[] content)
        {
            var part = new ByteArrayContent(content);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            var request = new HttpRequestMessage(Post, $"{url}/agreement") { Content = new MultipartFormDataContent { { part, "file", "avv.pdf" } } };
            request.Headers.Add("X-Test-Roles", P);
            return await app.CreateClient().SendAsync(request);
        }
        Assert.Contains("PDF-, JPEG- oder PNG-Datei", await OnboardingApp.ErrorAsync(await UploadAsync("<html>"u8.ToArray())));
        Assert.Equal(HttpStatusCode.OK, (await UploadAsync("%PDF-1.7 Test"u8.ToArray())).StatusCode);
        Assert.Equal("%PDF-1.7 Test", await (await app.SendAsync(Get, $"{url}/agreement", P)).Content.ReadAsStringAsync());

        // Complete is not enough, a person has to release it.
        Assert.Equal(["Freigabe durch ein Präsidiumsmitglied"], (await GateAsync(app)).Missing);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Post, $"{url}/release", "kassier")).StatusCode);
        Assert.Equal("tester", S(await app.JsonAsync(Post, $"{url}/release", P, await SeenAsync()), "releasedBy"));
        Assert.True((await GateAsync(app)).Allowed);

        // Any change withdraws the release, and so does losing the link to the record.
        await app.JsonAsync(Put, url, P, Service([activity], purpose: "Etwas anderes"));
        Assert.False((await GateAsync(app)).Allowed);
        await app.JsonAsync(Post, $"{url}/release", P, await SeenAsync());
        await RefusedAsync(app, Delete, url, null, "Freigabe zurück");
        await app.SendAsync(Delete, $"/api/privacy/record/entries/{activity}", P);
        Assert.Contains(ProcessorRules.ActivityLabel, (await GateAsync(app)).Missing);
    }

    private static Task<JsonElement> RequestAsync(OnboardingApp app, string kind, string receivedOn, Guid? memberId = null, string? name = null, string? email = null) =>
        app.JsonAsync(Post, "/api/privacy/requests", P, new { kind, receivedOn, memberId, name, email, note = "per Brief" });

    private static Task<JsonElement> IdentifyAsync(OnboardingApp app, Guid id) =>
        app.JsonAsync(Post, $"/api/privacy/requests/{id}/identity", P, new { method = "Rückfrage an die gespeicherte Adresse" });

    private static Task<int> RunJobAsync<T>(OnboardingApp app) where T : IDailyMemberJob =>
        app.InScopeAsync((sp, _) => sp.GetServices<IDailyMemberJob>().OfType<T>().Single().RunAsync());

    [Fact]
    public async Task A_request_is_reminded_once_seven_days_before_the_deadline_and_deleted_after_its_period()
    {
        await using var app = new OnboardingApp(pg);
        await SettingsAsync(app, months: 12);
        app.Clock.Now = new(2027, 1, 12, 9, 0, 0, TimeSpan.Zero);
        var r = await RequestAsync(app, "Access", "2027-01-10", name: "Nina Niemand", email: "nina@example.org");
        Assert.Equal("2027-02-10", S(r, "dueOn"));
        var url = $"/api/privacy/requests/{Id(r)}";

        app.Clock.Now = new(2027, 2, 2, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, await RunJobAsync<DataRequestReminderJob>(app));
        app.Clock.Now = new(2027, 2, 3, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, await RunJobAsync<DataRequestReminderJob>(app));
        Assert.Equal(0, await RunJobAsync<DataRequestReminderJob>(app));
        var mail = Assert.Single(await app.MailsAsync(DataRequestReminderJob.ReminderKind));
        Assert.Equal("datenschutz@example.org", mail.To);
        Assert.Contains("10.02.2027", mail.Subject);
        Assert.Contains($"/datenschutz/anfragen/{Id(r)}", mail.Body);
        Assert.DoesNotContain("Nina", mail.Subject + mail.Body);

        // An extension moves the deadline and is reminded again.
        await RefusedAsync(app, Post, $"{url}/extension", new { months = 3, reason = "viel", noticeOn = "2027-02-03" }, "zwei Monate");
        await RefusedAsync(app, Post, $"{url}/extension", new { months = 2, reason = " ", noticeOn = "2027-02-03" }, "Begründung");
        await RefusedAsync(app, Post, $"{url}/extension", new { months = 2, reason = "viel" }, "informiert");
        Assert.Equal("2027-04-10", S(await app.JsonAsync(Post, $"{url}/extension", P, new { months = 2, reason = "Viele Unterlagen", noticeOn = "2027-02-03" }), "dueOn"));
        app.Clock.Now = new(2027, 4, 3, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, await RunJobAsync<DataRequestReminderJob>(app));

        await RefusedAsync(app, Post, $"{url}/answer", new { answeredOn = "2027-04-03", outcome = "Fulfilled", answer = "Export geschickt" }, "Identität");
        await IdentifyAsync(app, Id(r));
        await RefusedAsync(app, Post, $"{url}/answer", new { answeredOn = "2027-04-03", outcome = "PartlyFulfilled", answer = "" }, "Begründung");
        await app.JsonAsync(Post, $"{url}/answer", P, new { answeredOn = "2027-04-03", outcome = "Fulfilled", answer = "Export geschickt" });
        await RefusedAsync(app, Post, $"{url}/answer", new { answeredOn = "2027-04-03", outcome = "Fulfilled", answer = "noch einmal" }, "schon beantwortet");

        app.Clock.Now = new(2028, 4, 2, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, await RunJobAsync<DataRequestDeletionJob>(app));
        app.Clock.Now = new(2028, 4, 3, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, await RunJobAsync<DataRequestDeletionJob>(app));
        Assert.Empty(await app.MailsAsync(DataRequestReminderJob.ReminderKind));
        await app.InScopeAsync(async (_, db) =>
        {
            var audit = await db.AuditEntries.Where(a => a.EntityId == Id(r)).ToListAsync();
            Assert.Contains(audit, a => a.Action == "Deleted");
            Assert.DoesNotContain(audit, a => a.Changes.Contains("Nina") || a.Changes.Contains("nina@") || a.Changes.Contains("per Brief") || a.Changes.Contains("Export geschickt"));
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }

    [Fact]
    public async Task An_extension_can_be_recorded_later_if_the_person_was_informed_within_the_first_month()
    {
        await using var app = new OnboardingApp(pg);
        app.Clock.Now = new(2027, 2, 15, 9, 0, 0, TimeSpan.Zero);
        var r = await RequestAsync(app, "Objection", "2027-01-10", name: "Nina Niemand");
        Assert.True(r.GetProperty("overdue").GetBoolean());
        Assert.True(r.GetProperty("canExtend").GetBoolean());
        var url = $"/api/privacy/requests/{Id(r)}/extension";
        await RefusedAsync(app, Post, url, new { months = 1, reason = "viel" }, "wann du die Person");
        await RefusedAsync(app, Post, url, new { months = 1, reason = " ", noticeOn = "2027-02-10" }, "Begründung");
        await RefusedAsync(app, Post, url, new { months = 1, reason = "viel", noticeOn = "2027-01-09" }, "zwischen dem Eingang und heute");
        await RefusedAsync(app, Post, url, new { months = 1, reason = "viel", noticeOn = "2027-02-16" }, "zwischen dem Eingang und heute");
        await RefusedAsync(app, Post, url, new { months = 1, reason = "viel", noticeOn = "2027-02-11" }, "bis 10.02.2027");

        r = await app.JsonAsync(Post, url, P, new { months = 1, reason = "Viele Unterlagen", noticeOn = "2027-02-10" });
        Assert.Equal("2027-03-10", S(r, "dueOn"));
        Assert.False(r.GetProperty("overdue").GetBoolean());
        Assert.False(r.GetProperty("canExtend").GetBoolean());
        // The day of the entry is not backdated to the day of the notice, and both are audited.
        Assert.Equal(("2027-02-15", "2027-02-10"), (S(r, "extendedOn"), S(r, "extensionNoticeOn")));
        await app.InScopeAsync(async (_, db) =>
        {
            var entry = await db.AuditEntries.Where(a => a.EntityId == Id(r)).OrderByDescending(a => a.Id).FirstAsync();
            Assert.Equal(app.Clock.Now, entry.At);
            Assert.Contains("2027-02-15", entry.Changes);
            Assert.Contains("2027-02-10", entry.Changes);
            Assert.DoesNotContain("Viele Unterlagen", entry.Changes);
        });
    }

    private static MembershipApplication Application(string first, string last, string email, ApplicationStatus status, string? note = null) => new()
    {
        Status = status, FirstName = first, LastName = last, Email = email, BirthDate = new DateOnly(1990, 1, 1), FeeCategory = "single",
        SubmittedAt = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), ClosedAt = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero), InternalNote = note,
        Declarations = [new Declaration { Kind = DeclarationKind.Privacy, Text = "Gelesen", TextVersion = "1", GivenAt = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero) }],
    };

    [Fact]
    public async Task The_export_for_a_non_member_contains_the_application_but_not_the_internal_note_or_other_people()
    {
        await using var app = new OnboardingApp(pg);
        await app.InScopeAsync((_, db) =>
        {
            db.MembershipApplications.AddRange(Application("Nina", "Niemand", "familie@example.org", ApplicationStatus.Rejected, "Geheime Notiz"),
                Application("Otto", "Niemand", "familie@example.org", ApplicationStatus.Rejected));
            db.SentMails.Add(new SentMail { To = "familie@example.org", Subject = "Antrag von Otto Niemand", Kind = "test", At = app.Clock.Now });
            return db.SaveChangesAsync();
        });
        var id = Id(await RequestAsync(app, "Access", "2026-12-12", name: "Nina  Niemand", email: "Familie@example.org"));
        await RefusedAsync(app, Get, $"/api/privacy/requests/{id}/export", null, "Identität");
        await IdentifyAsync(app, id);
        var res = await app.SendAsync(Get, $"/api/privacy/requests/{id}/export", P);
        Assert.Equal("datenauskunft-2026-12-12.json", res.Content.Headers.ContentDisposition?.FileName);
        var text = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Geheime Notiz", text);
        Assert.DoesNotContain("Otto", text);
        var data = JsonDocument.Parse(text).RootElement.GetProperty("data");
        Assert.True(data.GetProperty("internalNotes").GetProperty("exist").GetBoolean());
        Assert.Equal("Nina", S(Assert.Single(data.GetProperty("applications").GetProperty("applications").EnumerateArray()), "firstName"));
    }

    [Fact]
    public async Task Erasure_of_a_non_member_deletes_only_the_chosen_application()
    {
        await using var app = new OnboardingApp(pg);
        var (nina, otto, open) = (Application("Nina", "Niemand", "familie@example.org", ApplicationStatus.Rejected),
            Application("Otto", "Niemand", "familie@example.org", ApplicationStatus.Rejected), Application("Nina", "Niemand", "familie@example.org", ApplicationStatus.Applied));
        await app.InScopeAsync((_, db) =>
        {
            db.MembershipApplications.AddRange(nina, otto, open);
            return db.SaveChangesAsync();
        });
        var id = Id(await RequestAsync(app, "Erasure", "2026-12-12", name: "Nina Niemand", email: "familie@example.org"));
        await IdentifyAsync(app, id);
        var url = $"/api/privacy/requests/{id}/erasure";
        var preview = await app.JsonAsync(Get, url, P);
        Assert.Contains("Otto Niemand", Assert.Single(List(preview, "others")));
        Assert.Equal(2, preview.GetProperty("applications").GetArrayLength());
        await RefusedAsync(app, Post, url, new { member = false }, "wähle aus");
        await RefusedAsync(app, Post, url, new { member = false, applicationIds = new[] { otto.Id } }, "gehört nicht");
        await RefusedAsync(app, Post, url, new { member = false, applicationIds = new[] { open.Id } }, "noch nicht endgültig entschieden");
        var answer = S(await app.JsonAsync(Post, url, P, new { member = false, applicationIds = new[] { nina.Id } }), "answerText");
        Assert.Contains("noch nicht endgültig entschieden", answer);
        await app.InScopeAsync(async (_, db) => Assert.Equal(new[] { otto.Id, open.Id }.Order(), (await db.MembershipApplications.Select(a => a.Id).ToListAsync()).Order()));
        await RefusedAsync(app, Post, url, new { member = false, applicationIds = new[] { open.Id } }, "schon gelöscht");
    }

    [Fact]
    public async Task Erasure_of_a_former_member_keeps_the_bookings_and_names_the_reason()
    {
        await using var app = new OnboardingApp(pg);
        var (application, anna, _) = await app.AdmitAsync();
        var claim = new FeeClaim { MemberId = anna.Id, Year = 2026, Category = "single", Amount = 30m, PaidAmount = 30m, Status = ClaimStatus.Paid, DueDate = new(2026, 12, 20), Reference = "MV-2026-0002" };
        await app.InScopeAsync(async (_, db) =>
        {
            db.FeeClaims.Add(claim);
            db.BankTransactions.Add(new BankTransaction { ExternalId = "T1", BookingDate = new(2026, 12, 10), Amount = 30m, CounterpartyName = "Anna Musterfrau", RemittanceInfo = "Beitrag", MatchedClaimId = claim.Id });
            await db.SaveChangesAsync();
        });
        var access = Id(await RequestAsync(app, "Access", "2026-12-12", anna.Id));
        var r = await RequestAsync(app, "Erasure", "2026-12-12", anna.Id);
        Assert.Equal("Anna Musterfrau", S(r, "name"));
        await IdentifyAsync(app, Id(r));
        var url = $"/api/privacy/requests/{Id(r)}/erasure";

        // An active membership has to end first, and an open access request would lose its data.
        await RefusedAsync(app, Post, url, new { member = true }, "zuerst beendet");
        Assert.Contains("zuerst beendet", S(await app.JsonAsync(Get, url, P), "answerText"));
        await app.InScopeAsync(async (_, db) =>
        {
            var m = await db.Members.SingleAsync(x => x.Id == anna.Id);
            (m.Status, m.ExitDate) = (MemberStatus.Left, new DateOnly(2026, 12, 12));
            await db.SaveChangesAsync();
        });
        await RefusedAsync(app, Post, url, new { member = true }, "Offene Anfrage zum Datenschutz");
        await app.JsonAsync(Post, $"/api/privacy/requests/{access}/answer", P, new { answeredOn = "2026-12-12", outcome = "Refused", answer = "Zurückgezogen" });

        // Nothing happens before a person confirms.
        var stays = (await app.JsonAsync(Get, url, P)).GetProperty("stays").EnumerateArray().First();
        Assert.Equal("2033-12-31", S(stays, "until"));
        Assert.Contains("§ 132 BAO", S(stays, "reason"));
        await app.InScopeAsync(async (_, db) => Assert.Equal("Anna", (await db.Members.SingleAsync(m => m.Id == anna.Id)).FirstName));

        var answer = S(await app.JsonAsync(Post, url, P, new { member = true }), "answerText")!;
        Assert.Contains("bis 31.12.2033", answer);
        Assert.Contains("7 Jahren", answer);
        await app.InScopeAsync(async (_, db) =>
        {
            var m = await db.Members.SingleAsync(x => x.Id == anna.Id);
            Assert.NotNull(m.AnonymisedAt);
            Assert.DoesNotContain("Anna", m.FullName);
            Assert.False(await db.MembershipApplications.AnyAsync(a => a.Id == application.Id));
            Assert.Equal("Anna Musterfrau", (await db.BankTransactions.SingleAsync()).CounterpartyName);
            Assert.All(await db.DataSubjectRequests.ToListAsync(), x => Assert.Null(x.MemberId));
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
        await app.JsonAsync(Post, $"/api/privacy/requests/{Id(r)}/answer", P, new { answeredOn = "2026-12-12", outcome = "PartlyFulfilled", answer });
    }

    private static object Breach(string knownAt = "2026-12-11T18:00", string measures = "Empfänger um Löschung gebeten") => new
    {
        title = "Fehlversand", description = "Liste an falsche Adresse", knownAt, dataCategories = "Namen", personCategories = "Mitglieder",
        personCount = 12, consequences = "Kenntnis durch Dritte", measures,
    };

    [Fact]
    public async Task A_breach_with_a_high_risk_cannot_be_closed_without_a_report()
    {
        await using var app = new OnboardingApp(pg);
        var url = $"/api/privacy/breaches/{Id(await app.JsonAsync(Post, "/api/privacy/breaches", P, Breach()))}";
        var noReport = new { noReportReason = "Empfänger hat gelöscht" };
        await app.JsonAsync(Post, $"{url}/risk", P, new { risk = "High", reason = "Bankdaten" });
        await RefusedAsync(app, Post, $"{url}/report", noReport, "hohen Risiko");
        await app.JsonAsync(Post, $"{url}/risk", P, new { risk = "Likely", reason = "Nur Namen" });
        Assert.Equal("Empfänger hat gelöscht", S(await app.JsonAsync(Post, $"{url}/report", P, noReport), "noReportReason"));
        // The decision does not survive a higher risk.
        var b = await app.JsonAsync(Post, $"{url}/risk", P, new { risk = "High", reason = "Bankdaten" });
        Assert.Equal(JsonValueKind.Null, b.GetProperty("noReportReason").ValueKind);
        await RefusedAsync(app, Post, $"{url}/close", null, "Datenschutzbehörde melden");
    }

    [Fact]
    public async Task No_report_is_refused_when_somebody_raises_the_risk_at_the_same_time()
    {
        await using var app = new OnboardingApp(pg);
        var id = Id(await app.JsonAsync(Post, "/api/privacy/breaches", P, Breach()));
        var url = $"/api/privacy/breaches/{id}";
        await app.JsonAsync(Post, $"{url}/risk", P, new { risk = "Likely", reason = "Nur Namen" });
        await app.InScopeAsync(async (_, db) =>
        {
            // The other change is not committed yet when the decision is made.
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.DataBreaches.Where(b => b.Id == id).ExecuteUpdateAsync(u => u.SetProperty(b => b.Risk, BreachRisk.High));
            var decision = app.SendAsync(Post, $"{url}/report", P, new { noReportReason = "Empfänger hat gelöscht" });
            await Task.Delay(1000);
            await tx.CommitAsync();
            Assert.Contains("inzwischen geändert", await OnboardingApp.ErrorAsync(await decision));
            Assert.Null((await db.DataBreaches.AsNoTracking().SingleAsync(b => b.Id == id)).NoReportReason);
        });
    }

    [Fact]
    public async Task The_public_link_leads_to_the_privacy_information_once_one_is_published()
    {
        await using var app = new OnboardingApp(pg);
        async Task<JsonElement> LinkAsync()
        {
            var res = await app.SendAsync(Get, "/api/privacy-information/link", null); // without login
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        }
        Assert.Equal(JsonValueKind.Null, (await LinkAsync()).GetProperty("url").ValueKind);
        await app.JsonAsync(Post, "/api/privacy/information", P, new { text = "Erste Fassung" });
        Assert.Equal("/datenschutzinformation", S(await LinkAsync(), "url"));
    }

    [Fact]
    public async Task The_breach_register_counts_72_hours_and_needs_a_reason_without_a_report()
    {
        await using var app = new OnboardingApp(pg);
        await SettingsAsync(app);
        await RefusedAsync(app, Post, "/api/privacy/breaches", Breach("2026-12-13T18:00"), "Zukunft", "kassier");
        var b = await app.JsonAsync(Post, "/api/privacy/breaches", "kassier", Breach());
        Assert.Equal("14.12.2026, 18:00 Uhr", S(b, "dueAtText"));
        Assert.Equal("2026-12-11T18:00", S(b, "knownAtLocal"));
        Assert.True(b.GetProperty("countdownRunning").GetBoolean());
        var url = $"/api/privacy/breaches/{Id(b)}";

        await RefusedAsync(app, Post, $"{url}/report", new { noReportReason = "Harmlos" }, "zuerst das Risiko");
        await RefusedAsync(app, Post, $"{url}/risk", new { risk = "Unlikely", reason = "" }, "fehlt");
        await app.JsonAsync(Post, $"{url}/risk", P, new { risk = "Unlikely", reason = "Nur Namen" });
        await RefusedAsync(app, Post, $"{url}/report", new { noReportReason = " " }, "Begründung nötig");
        b = await app.JsonAsync(Post, $"{url}/report", P, new { noReportReason = "Empfänger hat gelöscht" });
        Assert.False(b.GetProperty("countdownRunning").GetBoolean());
        Assert.Empty(List(b, "open"));
        Assert.NotNull(S(await app.JsonAsync(Post, $"{url}/close", P), "closedBy"));

        // A higher risk opens the case again: decide on the report and inform the persons.
        b = await app.JsonAsync(Post, $"{url}/risk", P, new { risk = "High", reason = "Auch Bankdaten" });
        Assert.Equal(JsonValueKind.Null, b.GetProperty("closedAt").ValueKind);
        Assert.Equal(["An die Datenschutzbehörde melden.", "Betroffene Personen informieren."], List(b, "open"));

        app.Clock.Now = new(2026, 12, 14, 18, 0, 0, TimeSpan.Zero); // 19:00 in Vienna
        await RefusedAsync(app, Post, $"{url}/report", new { reportedAt = "2026-12-14T18:30" }, "begründe die Verspätung");
        await app.JsonAsync(Post, $"{url}/report", P, new { reportedAt = "2026-12-14T18:30", lateReason = "Bankdaten erst spät entdeckt" });
        await RefusedAsync(app, Post, $"{url}/persons", new { }, "begründe");
        Assert.Empty(List(await app.JsonAsync(Post, $"{url}/persons", P, new { informedOn = "2026-12-14" }), "open"));

        var text = S(await app.JsonAsync(Get, $"{url}/notification-text", P), "text")!;
        foreach (var part in new[] { "Testgasse 1", "Dora Muster", "11.12.2026, 18:00 Uhr", "Liste an falsche Adresse", "Kenntnis durch Dritte", "Bankdaten erst spät entdeckt", "[noch offen]" })
            Assert.Contains(part, text);
        // Nothing leaves the app.
        await app.InScopeAsync(async (_, db) => Assert.False(await db.OutboxMails.AnyAsync()));
    }

    [Fact]
    public async Task Breaches_cannot_be_deleted_and_corrections_stay_visible()
    {
        await using var app = new OnboardingApp(pg);
        var id = Id(await app.JsonAsync(Post, "/api/privacy/breaches", P, Breach()));
        Assert.Equal(2, (await app.JsonAsync(Post, "/api/privacy/breaches", P, Breach())).GetProperty("number").GetInt32());
        await app.JsonAsync(Put, $"/api/privacy/breaches/{id}", "vizepraesident", Breach(measures: "Passwörter geändert"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await app.SendAsync(Delete, $"/api/privacy/breaches/{id}", P)).StatusCode);
        var change = (await app.JsonAsync(Get, $"/api/privacy/breaches/{id}/history", P)).EnumerateArray().Last();
        Assert.Equal(["Empfänger um Löschung gebeten", "Passwörter geändert"], List(change.GetProperty("changes"), "Measures"));
        await app.InScopeAsync(async (_, db) =>
        {
            db.DataBreaches.Remove(await db.DataBreaches.SingleAsync(b => b.Id == id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        });
    }

    [Fact]
    public async Task A_withdrawn_photo_consent_shows_in_the_member_list_and_informs_the_contact_person()
    {
        await using var app = new OnboardingApp(pg);
        await SettingsAsync(app);
        var (_, anna, _) = await app.AdmitAsync();
        await app.InScopeAsync((_, db) =>
        {
            db.Declarations.Add(new Declaration { MemberId = anna.Id, Kind = DeclarationKind.Photo, Text = "Fotos erlaubt", TextVersion = "1", GivenAt = app.Clock.Now });
            return db.SaveChangesAsync();
        });
        async Task<string?> StateAsync() => S(Assert.Single((await app.JsonAsync(Get, "/api/privacy/photo-consents", P)).EnumerateArray()), "state");
        Assert.Equal("Given", await StateAsync());

        // By letter: recorded as a request, the same withdrawal as in the self-service.
        var id = Id(await RequestAsync(app, "ConsentWithdrawal", "2026-12-12", anna.Id));
        await RefusedAsync(app, Post, $"/api/privacy/requests/{id}/withdraw-photo-consent", null, "Identität");
        await IdentifyAsync(app, id);
        Assert.Equal(1, (await app.JsonAsync(Post, $"/api/privacy/requests/{id}/withdraw-photo-consent", P)).GetProperty("withdrawn").GetInt32());
        Assert.Equal("Withdrawn", await StateAsync());
        await app.InScopeAsync(async (_, db) =>
            Assert.Equal("datenschutz@example.org", Assert.Single(await db.OutboxMails.AsNoTracking().Where(m => m.Body.Contains("Anna Musterfrau") && m.To.StartsWith("datenschutz")).ToListAsync()).To));
    }

    [Fact]
    public async Task Published_information_is_public_versioned_and_never_changes_earlier_declarations()
    {
        await using var app = new OnboardingApp(pg);
        Assert.Contains(ProcessingTemplates.Todo, S(await app.JsonAsync(Get, "/api/privacy/information/draft", P), "text"));
        await RefusedAsync(app, Post, "/api/privacy/information", new { text = "Text [bitte ergänzen: Kontakt]" }, "ergänze zuerst");
        await app.JsonAsync(Post, "/api/privacy/information", P, new { text = "Erste Fassung" });
        await RefusedAsync(app, Post, "/api/privacy/information", new { text = "Erste Fassung" }, "gleich");
        await app.InScopeAsync((_, db) =>
        {
            db.Declarations.Add(new Declaration { Kind = DeclarationKind.Privacy, Text = "Gelesen", TextVersion = "1", PrivacyInformationNumber = 1, GivenAt = app.Clock.Now, MemberId = null });
            return db.SaveChangesAsync();
        });
        await app.JsonAsync(Post, "/api/privacy/information", P, new { text = "Zweite Fassung" });

        Assert.Equal("Zweite Fassung", S(JsonDocument.Parse(await (await app.SendAsync(Get, "/api/privacy-information", null)).Content.ReadAsStringAsync()).RootElement, "text"));
        Assert.Equal("Erste Fassung", S(JsonDocument.Parse(await (await app.SendAsync(Get, "/api/privacy-information/1", null)).Content.ReadAsStringAsync()).RootElement, "text"));
        var list = (await app.JsonAsync(Get, "/api/privacy/information", P)).EnumerateArray().ToList();
        Assert.Equal([0, 1], list.Select(i => i.GetProperty("declarations").GetInt32()));
        var form = JsonDocument.Parse(await (await app.SendAsync(Get, "/api/applications/form", null)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(2, form.GetProperty("privacyInformation").GetInt32());
        Assert.Contains("/datenschutzinformation/2", form.GetProperty("declarations").EnumerateArray().Select(d => S(d, "url")));
    }

    [Fact]
    public async Task One_text_version_never_stands_for_two_texts()
    {
        await using var app = new OnboardingApp(pg);
        var now = app.Clock.Now;
        Task<string?> RecordAsync(ApplicationOptions before, ApplicationOptions after) => app.InScopeAsync(async (_, db) =>
        {
            var error = await ConsentTexts.RecordAsync(db, before, after, now, "tester", default);
            if (error is null) await db.SaveChangesAsync();
            return error;
        });
        static ApplicationOptions Texts(string version, string photo) => new() { TextVersion = version, StatutesText = "S", PrivacyText = "P", PhotoText = photo };
        Assert.Null(await RecordAsync(Texts("1", "alt"), Texts("2", "neu")));
        Assert.Contains("schon für andere", await RecordAsync(Texts("2", "neu"), Texts("1", "ganz neu")));
        Assert.Null(await RecordAsync(Texts("2", "neu"), Texts("1", "alt")));
        Assert.Equal(["2", "1"], (await app.JsonAsync(Get, "/api/privacy/consent-texts", P)).EnumerateArray().Select(t => S(t, "version")!).OrderDescending());
    }

    [Fact]
    public async Task The_member_export_contains_requests_and_names_internal_notes_without_their_content()
    {
        await using var app = new OnboardingApp(pg);
        var (application, anna, _) = await app.AdmitAsync();
        await app.InScopeAsync(async (_, db) =>
        {
            (await db.MembershipApplications.SingleAsync(a => a.Id == application.Id)).InternalNote = "Geheime Notiz";
            await db.SaveChangesAsync();
        });
        var id = Id(await RequestAsync(app, "Access", "2026-12-12", anna.Id));
        await IdentifyAsync(app, id);
        var text = await (await app.SendAsync(Get, $"/api/privacy/requests/{id}/export", P)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("Geheime Notiz", text);
        var further = JsonDocument.Parse(text).RootElement.GetProperty("data").GetProperty("further");
        Assert.Contains("interne Notizen", S(further.GetProperty("internalNotes"), "statement"));
        Assert.Equal("Access", S(Assert.Single(further.GetProperty("dataSubjectRequests").EnumerateArray()), "kind"));
    }
}
