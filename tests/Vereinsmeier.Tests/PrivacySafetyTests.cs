using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Tests;

/// <summary>Edge cases of the data protection module: other people's data, half-finished work, parallel changes. All persons are invented.</summary>
[Trait("Category", "Integration")]
public class PrivacySafetyTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post, Put = HttpMethod.Put, Delete = HttpMethod.Delete;

    private static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();
    private static string? S(JsonElement e, string name) => e.GetProperty(name).GetString();

    private static object Activity(string title) => new
    {
        title, purpose = "Test", legalBasis = "Test", personCategories = "Test", dataCategories = "Test", recipients = "Test",
        thirdCountries = "keine", erasureNote = "Test", securityMeasures = "Test",
    };

    private static object Service(Guid[] activities, string purpose = "Texterkennung") => new
    {
        name = "Beispieldienst", kind = "Processor", serviceKey = ExternalServices.AiRecognition, purpose, dataCategories = "Belege", place = "Musterland",
        thirdCountry = false, agreementDate = "2026-12-01", agreementUrl = "https://example.org/avv", activityIds = activities,
    };

    private static Task<bool> AllowedAsync(OnboardingApp app) =>
        app.InScopeAsync(async (sp, _) => (await sp.GetRequiredService<ExternalServiceGate>().CheckAsync(ExternalServices.AiRecognition)).Allowed);

    private static async Task<Guid> RequestAsync(OnboardingApp app, string kind, Guid? memberId = null, string? name = null, string? email = null)
    {
        var id = Id(await app.JsonAsync(Post, "/api/privacy/requests", P, new { kind, receivedOn = "2026-12-12", memberId, name, email }));
        await app.JsonAsync(Post, $"/api/privacy/requests/{id}/identity", P, new { method = "Rückfrage" });
        return id;
    }

    private static async Task<string> ExportAsync(OnboardingApp app, Guid request)
    {
        var res = await app.SendAsync(Get, $"/api/privacy/requests/{request}/export", P);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadAsStringAsync();
    }

    private static MembershipApplication Rejected(string first, string last, string email, string? proof = null) => new()
    {
        Status = ApplicationStatus.Rejected, FirstName = first, LastName = last, Email = email, BirthDate = new DateOnly(1990, 1, 1), FeeCategory = "single",
        SubmittedAt = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), ClosedAt = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero), ProofStorageKey = proof,
    };

    private static AuditorTerm Term(string name, string email, DateOnly end) => new()
    {
        Name = name, Email = email, AppointedOn = new(2021, 12, 1), StartsOn = new(2021, 12, 1), PlannedEnd = end, FirstFiscalYear = 2021, LastFiscalYear = 2025,
        RecordedLater = true, RecordedAt = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), RecordedBy = "tester", EndNote = "Umzug",
    };

    [Fact]
    public async Task Losing_one_of_several_links_to_the_record_withdraws_the_release()
    {
        await using var app = new OnboardingApp(pg);
        var a = Id(await app.JsonAsync(Post, "/api/privacy/record/entries", P, Activity("Eins")));
        var b = Id(await app.JsonAsync(Post, "/api/privacy/record/entries", P, Activity("Zwei")));
        var p = await app.JsonAsync(Post, "/api/privacy/processors", P, Service([a, b]));
        await app.JsonAsync(Post, $"/api/privacy/processors/{Id(p)}/release", P, new { updatedAt = S(p, "updatedAt") });
        Assert.True(await AllowedAsync(app));
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(Delete, $"/api/privacy/record/entries/{a}", P)).StatusCode);
        Assert.False(await AllowedAsync(app));
    }

    [Fact]
    public async Task Nobody_releases_a_service_entry_they_have_not_seen()
    {
        await using var app = new OnboardingApp(pg);
        var a = Id(await app.JsonAsync(Post, "/api/privacy/record/entries", P, Activity("Eins")));
        var seen = await app.JsonAsync(Post, "/api/privacy/processors", P, Service([a]));
        var url = $"/api/privacy/processors/{Id(seen)}";
        // Somebody else changes the entry while the page is open.
        app.Clock.Now = app.Clock.Now.AddSeconds(5);
        await app.JsonAsync(Put, url, "vizepraesident", Service([a], "Alle Mitgliederdaten"));
        Assert.Contains("inzwischen geändert", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, $"{url}/release", P, new { updatedAt = S(seen, "updatedAt") })));
        Assert.Contains("inzwischen geändert", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, $"{url}/release", P, new { })));
        Assert.False(await AllowedAsync(app));
    }

    [Fact]
    public async Task A_raised_risk_asks_again_whether_the_persons_are_informed()
    {
        await using var app = new OnboardingApp(pg);
        var b = await app.JsonAsync(Post, "/api/privacy/breaches", P, new { title = "Fehlversand", description = "Liste", knownAt = "2026-12-11T18:00" });
        var url = $"/api/privacy/breaches/{Id(b)}";
        await app.JsonAsync(Post, $"{url}/risk", P, new { risk = "Unlikely", reason = "Nur Namen" });
        await app.JsonAsync(Post, $"{url}/persons", P, new { notInformedReason = "Kein Risiko" });
        b = await app.JsonAsync(Post, $"{url}/risk", P, new { risk = "High", reason = "Auch Bankdaten" });
        Assert.Contains("Betroffene Personen informieren.", b.GetProperty("open").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task The_public_information_shows_nothing_internal()
    {
        await using var app = new OnboardingApp(pg);
        var resolution = new Resolution { Body = ResolutionBody.Praesidium, Date = new(2026, 12, 12), Number = 1, Title = "Datenschutz", Outcome = ResolutionOutcome.Adopted };
        await app.InScopeAsync((_, db) =>
        {
            db.Resolutions.Add(resolution);
            return db.SaveChangesAsync();
        });
        await app.JsonAsync(Post, "/api/privacy/information", P, new { text = "<script>alert(1)</script>", resolutionId = resolution.Id });
        var res = await app.SendAsync(Get, "/api/privacy-information", null);
        Assert.True(res.Headers.CacheControl?.NoStore);
        Assert.Equal("application/json", res.Content.Headers.ContentType?.MediaType);
        var info = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["number", "publishedOn", "text"], info.EnumerateObject().Select(x => x.Name).Order());
    }

    [Fact]
    public async Task Parallel_publishing_and_approval_never_fail_with_an_internal_error()
    {
        await using var app = new OnboardingApp(pg);
        await app.JsonAsync(Put, "/api/privacy/settings", P, new { controllerDetails = "Testgasse 1", contactName = "Dora Muster", contactEmail = "datenschutz@example.org", requestRetentionMonths = 36 });
        await app.JsonAsync(Post, "/api/privacy/record/entries", P, Activity("Eins"));
        var hash = S(await app.JsonAsync(Get, "/api/privacy/record", P), "contentHash");
        async Task<HttpStatusCode[]> AllAsync(string url, object body) =>
            (await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => app.SendAsync(Post, url, P, body)))).Select(r => r.StatusCode).ToArray();
        foreach (var codes in new[] { await AllAsync("/api/privacy/information", new { text = "Fassung" }), await AllAsync("/api/privacy/record/approve", new { contentHash = hash }) })
        {
            Assert.Contains(HttpStatusCode.OK, codes);
            Assert.All(codes, c => Assert.True(c is HttpStatusCode.OK or HttpStatusCode.UnprocessableEntity, c.ToString()));
        }
        await app.InScopeAsync(async (_, db) => Assert.Single(await db.PrivacyInformation.ToListAsync()));
    }

    [Fact]
    public async Task The_member_export_leaves_out_mails_and_addresses_of_other_people()
    {
        await using var app = new OnboardingApp(pg);
        var (_, anna, _) = await app.AdmitAsync();
        var photo = new Declaration { MemberId = anna.Id, Kind = DeclarationKind.Photo, Text = "Fotos", TextVersion = "1", GivenAt = app.Clock.Now };
        var claim = new FeeClaim { MemberId = anna.Id, Year = 2026, Category = "single", Amount = 30m, PaidAmount = 30m, Status = ClaimStatus.Paid, DueDate = new(2026, 12, 20), Reference = "MV-2026-0002" };
        await app.InScopeAsync(async (_, db) =>
        {
            // A child with the same address.
            db.Members.Add(OnboardingApp.Member(9, "Otto", "Musterfrau", "anna@example.org"));
            db.Declarations.Add(photo);
            db.FeeClaims.Add(claim);
            db.FeePayments.Add(new FeePayment { ClaimId = claim.Id, PaymentDate = new(2026, 12, 11), Amount = 30m, Note = "bar beim Treffen", RecordedAt = app.Clock.Now });
            db.SentMails.Add(new SentMail { To = "anna@example.org", Subject = "Beitrag von Otto Musterfrau", Kind = "test", At = app.Clock.Now });
            db.SentMails.Add(new SentMail { To = "anna@example.org", Subject = "Dein Beitrag", Kind = "test", At = app.Clock.Now, RelatedId = claim.Id });
            db.SentMails.Add(new SentMail { To = "kassier-privat@example.org", Subject = "Nachweis läuft ab", Kind = "test", At = app.Clock.Now, RelatedId = anna.Id });
            db.AuditReports.Add(new AuditReport { Year = 2025, Date = new(2026, 3, 1), Auditors = "Anna Musterfrau, Max Prüfer", Result = "Ordnungsgemäß." });
            await db.SaveChangesAsync();
        });
        var text = await ExportAsync(app, await RequestAsync(app, "Access", anna.Id));
        Assert.DoesNotContain("Otto", text);
        Assert.DoesNotContain("kassier-privat", text);
        Assert.DoesNotContain("Max Prüfer", text);
        // What concerns the person is there.
        Assert.Contains("Dein Beitrag", text);
        Assert.Contains("Nachweis läuft ab", text);
        Assert.Contains("bar beim Treffen", text);
        Assert.Contains("\"auditReports\": [\n", text.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task The_member_export_covers_an_application_under_the_address_named_in_the_request()
    {
        await using var app = new OnboardingApp(pg);
        var (_, anna, _) = await app.AdmitAsync();
        await app.InScopeAsync((_, db) =>
        {
            db.MembershipApplications.Add(Rejected("Anna", "Musterfrau", "anna.alt@example.org"));
            return db.SaveChangesAsync();
        });
        var export = JsonDocument.Parse(await ExportAsync(app, await RequestAsync(app, "Access", anna.Id, email: "anna.alt@example.org"))).RootElement;
        Assert.Equal("anna.alt@example.org", S(Assert.Single(export.GetProperty("otherAddress").GetProperty("applications").EnumerateArray()), "email"));
    }

    [Fact]
    public async Task An_external_auditor_gets_the_terms_and_can_be_erased_after_the_last_one()
    {
        await using var app = new OnboardingApp(pg);
        var (old, running) = (Term("Erika Extern", "erika@example.org", new(2026, 12, 1)), Term("Rosa Extern", "rosa@example.org", new(2028, 12, 1)));
        await app.InScopeAsync((_, db) =>
        {
            db.AuditorTerms.AddRange(old, running, Term("Emil Extern", "erika@example.org", new(2026, 12, 1)));
            db.AuditReports.Add(new AuditReport { Year = 2025, Date = new(2026, 3, 1), Auditors = "Erika Extern, Max Prüfer", Result = "Ordnungsgemäß." });
            db.AccountLinks.Add(new AccountLink { Subject = "s1", Username = "erika", Email = "rosa@example.org", RequestedAt = app.Clock.Now });
            return db.SaveChangesAsync();
        });
        var text = await ExportAsync(app, await RequestAsync(app, "Access", name: "Erika Extern", email: "erika@example.org"));
        Assert.Contains("Umzug", text);
        Assert.Contains("\"year\": 2025", text);
        Assert.DoesNotContain("Emil", text);
        Assert.DoesNotContain("Max Prüfer", text);
        var own = JsonSerializer.Serialize(await app.JsonAsync(Get, $"/api/auditors/{old.Id}/export", P));
        Assert.DoesNotContain("Max Pr", own);

        // A term in force blocks the erasure.
        var url = $"/api/privacy/requests/{await RequestAsync(app, "Erasure", name: "Rosa Extern", email: "rosa@example.org")}/erasure";
        var preview = await app.JsonAsync(Get, url, P);
        Assert.Contains("Laufende Funktionsperiode", S(preview.GetProperty("auditor"), "blocker"));
        // Also what the app does not erase on its own is named, and the person deciding has to give the reason.
        Assert.Contains(ProcessingTemplates.Todo, S(preview, "answerText"));
        Assert.Contains("Verknüpfung eines Zugangs", S(preview, "answerText"));
        Assert.Contains("Laufende Funktionsperiode", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, url, P, new { member = false, auditor = true })));

        url = $"/api/privacy/requests/{await RequestAsync(app, "Erasure", name: "Erika Extern", email: "erika@example.org")}/erasure";
        preview = await app.JsonAsync(Get, url, P);
        Assert.Contains("Emil Extern", string.Join(" ", preview.GetProperty("others").EnumerateArray().Select(x => x.GetString())));
        await app.InScopeAsync(async (_, db) => Assert.Null((await db.AuditorTerms.SingleAsync(t => t.Id == old.Id)).AnonymisedAt));
        Assert.Contains("Prüfbericht", S(await app.JsonAsync(Post, url, P, new { member = false, auditor = true }), "answerText"));
        await app.InScopeAsync(async (_, db) =>
        {
            var t = await db.AuditorTerms.SingleAsync(x => x.Id == old.Id);
            Assert.Equal((null, null, null, 2021), (t.Name, t.Email, t.EndNote, t.FirstFiscalYear));
            Assert.Equal(["Emil Extern", "Rosa Extern"], await db.AuditorTerms.Where(x => x.Name != null).Select(x => x.Name!).Order().ToListAsync());
            Assert.DoesNotContain("Erika", string.Concat(await db.AuditEntries.Select(a => a.Changes).ToListAsync()));
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }

    private sealed class BrokenFileStore(string failing) : IFileStore
    {
        public bool Broken = true;
        public Task SaveAsync(string key, Stream content, CancellationToken ct = default) => Task.CompletedTask;
        public Task<Stream?> OpenAsync(string key, CancellationToken ct = default) => Task.FromResult<Stream?>(null);
        public Task MoveAsync(string fromKey, string toKey, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string key, CancellationToken ct = default) => Broken && key == failing ? throw new IOException("disk") : Task.CompletedTask;
    }

    [Theory]
    [InlineData("application")]
    [InlineData("member")]
    public async Task An_erasure_that_fails_changes_nothing_and_can_be_repeated(string failing)
    {
        await using var app = new OnboardingApp(pg);
        var (own, anna, _) = await app.AdmitAsync();
        var (one, two) = (Rejected("Anna", "Musterfrau", "anna@example.org", "one"), Rejected("Anna", "Musterfrau", "anna@example.org", "application"));
        await app.InScopeAsync(async (_, db) =>
        {
            db.MembershipApplications.AddRange(one, two);
            (await db.MembershipApplications.SingleAsync(a => a.Id == own.Id)).ProofStorageKey = "member";
            var m = await db.Members.SingleAsync(x => x.Id == anna.Id);
            (m.Status, m.ExitDate) = (MemberStatus.Left, new DateOnly(2026, 12, 12));
            await db.SaveChangesAsync();
        });
        var request = await RequestAsync(app, "Erasure", anna.Id);
        var files = new BrokenFileStore(failing);
        Task<string> EraseAsync() => app.InScopeAsync((sp, _) => ActivatorUtilities.CreateInstance<RequestFulfilment>(sp,
                ActivatorUtilities.CreateInstance<RetentionService>(sp, files), ActivatorUtilities.CreateInstance<ApplicationDeletionJob>(sp, files), files)
            .EraseAsync(request, new EraseInput(true, [one.Id, two.Id])));

        await Assert.ThrowsAsync<IOException>(EraseAsync);
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(3, await db.MembershipApplications.CountAsync());
            Assert.Null((await db.Members.SingleAsync(m => m.Id == anna.Id)).AnonymisedAt);
            Assert.Null((await db.DataSubjectRequests.SingleAsync()).ErasedAt);
        });

        files.Broken = false;
        Assert.Contains("Anträge mit Erklärungen", await EraseAsync());
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(0, await db.MembershipApplications.CountAsync());
            Assert.NotNull((await db.Members.SingleAsync(m => m.Id == anna.Id)).AnonymisedAt);
            Assert.NotNull((await db.DataSubjectRequests.SingleAsync()).ErasedAt);
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }

    [Fact]
    public async Task The_answer_names_the_remedies_and_does_not_claim_that_nothing_is_attributable()
    {
        await using var app = new OnboardingApp(pg);
        var (_, anna, _) = await app.AdmitAsync();
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == anna.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MemberStatus.Left).SetProperty(m => m.ExitDate, new DateOnly(2026, 12, 12))));
        var answer = S(await app.JsonAsync(Get, $"/api/privacy/requests/{await RequestAsync(app, "Erasure", anna.Id)}/erasure", P), "answerText")!;
        // Art. 12(4) GDPR: complaint and judicial remedy.
        Assert.Contains("Datenschutzbehörde beschweren", answer);
        Assert.Contains("gerichtlich", answer);
        // Bookings and the audit log still lead to the person.
        Assert.DoesNotContain("keiner Person mehr zuordnen", answer);
    }

    [Fact]
    public async Task An_export_without_an_approved_record_says_what_is_missing()
    {
        await using var app = new OnboardingApp(pg);
        var text = await ExportAsync(app, await RequestAsync(app, "Access", name: "Nina Niemand", email: "nina@example.org"));
        Assert.Contains("noch nicht freigegeben", S(JsonDocument.Parse(text).RootElement.GetProperty("information"), "processingNote"));
    }
}
