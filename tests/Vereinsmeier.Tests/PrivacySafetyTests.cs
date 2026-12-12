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
}
