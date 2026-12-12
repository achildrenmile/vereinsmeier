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
}
