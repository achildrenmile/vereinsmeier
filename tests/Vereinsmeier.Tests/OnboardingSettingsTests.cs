using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

[Trait("Category", "Integration")]
public class OnboardingSettingsTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>What a client from before this change sends.</summary>
    private static JsonObject OldInput() => JsonSerializer.SerializeToNode(new
    {
        name = "Musterverein", iban = "AT611904300234573201", approvalThreshold = 100m,
        feeCategories = new ClubOptions().FeeCategories, dunningLevels = new ClubOptions().DunningLevels, mailTemplates = new MailTemplateOptions(),
    }, Web)!.AsObject();

    private static JsonObject With(Action<JsonObject> change)
    {
        var input = OldInput();
        input["application"] = JsonSerializer.SerializeToNode(new ApplicationOptions(), Web);
        input["course"] = JsonSerializer.SerializeToNode(new { name = "Testkurs", fee = 50.5m, startsOn = "2027-03-01" }, Web);
        change(input);
        return input;
    }

    private static Task<HttpResponseMessage> PutAsync(OnboardingApp app, JsonObject input) => app.SendAsync(HttpMethod.Put, "/api/settings", "praesident", input);

    private static ClubOptions Club(OnboardingApp app) => app.Services.GetRequiredService<IOptions<ClubOptions>>().Value;

    [Fact]
    public async Task Different_saved_reminder_periods_get_a_suggestion_until_somebody_answers_it()
    {
        await using var app = new OnboardingApp(pg);
        Assert.Equal(JsonValueKind.Null, (await app.JsonAsync(HttpMethod.Get, "/api/settings", "praesident")).GetProperty("dunningSuggestion").ValueKind);

        var input = OldInput();
        input["dunningLevels"]![0]!["daysAfterDue"] = 5;
        (await PutAsync(app, input)).EnsureSuccessStatusCode();
        var settings = await app.JsonAsync(HttpMethod.Get, "/api/settings", "praesident");
        Assert.Equal(new ClubOptions().DunningLevels.Count, settings.GetProperty("dunningSuggestion").GetArrayLength());
        // Only shown: the saved period still applies.
        Assert.Equal(5, settings.GetProperty("dunningLevels")[0].GetProperty("daysAfterDue").GetInt32());

        input["statutes"] = JsonSerializer.SerializeToNode(new StatuteSettings { DunningHintDone = true }, Web);
        (await PutAsync(app, input)).EnsureSuccessStatusCode();
        settings = await app.JsonAsync(HttpMethod.Get, "/api/settings", "praesident");
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("dunningSuggestion").ValueKind);
        Assert.Equal(5, settings.GetProperty("dunningLevels")[0].GetProperty("daysAfterDue").GetInt32());
    }

    [Fact]
    public async Task Application_and_course_round_trip_and_omitted_parts_keep_their_value()
    {
        await using var app = new OnboardingApp(pg);
        var defaults = await app.JsonAsync(HttpMethod.Get, "/api/settings", "praesident");
        Assert.Equal("1", defaults.GetProperty("application").GetProperty("textVersion").GetString());
        Assert.Equal(JsonValueKind.Null, defaults.GetProperty("course").ValueKind);
        Assert.Contains("positionen", defaults.GetProperty("placeholders").GetProperty("Acceptance").EnumerateArray().Select(p => p.GetString()));

        // An old client on a fresh installation: the configuration still applies.
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app, OldInput())).StatusCode);
        await app.InScopeAsync(async (_, db) =>
        {
            var row = await db.ClubSettings.SingleAsync();
            Assert.Equal(("", ""), (row.Application, row.Course));
        });

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app, With(i =>
        {
            i["application"]!["statutesUrl"] = " https://example.org/statuten.pdf ";
            i["application"]!["onboardingReminderDays"] = 5;
        }))).StatusCode);
        void AssertStored()
        {
            Assert.Equal("https://example.org/statuten.pdf", Club(app).Application.StatutesUrl);
            Assert.Equal(5, Club(app).Application.OnboardingReminderDays);
        }
        AssertStored();
        Assert.Equal(("Testkurs", 50.5m, new DateOnly(2027, 3, 1)), (Club(app).Course!.Name, Club(app).Course!.Fee, Club(app).Course!.StartsOn!.Value));

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app, OldInput())).StatusCode);
        AssertStored();
        Assert.Equal("Testkurs", Club(app).Course!.Name);

        var closed = OldInput();
        closed["course"] = null;
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app, closed)).StatusCode);
        AssertStored();
        Assert.Null(Club(app).Course);
        Assert.Equal(JsonValueKind.Null, (await app.JsonAsync(HttpMethod.Get, "/api/settings", "praesident")).GetProperty("course").ValueKind);
        await app.InScopeAsync(async (_, db) => Assert.Equal("null", (await db.ClubSettings.SingleAsync()).Course));
    }

    [Fact]
    public async Task A_changed_declaration_text_needs_a_new_version()
    {
        await using var app = new OnboardingApp(pg);
        // Also against the configured text, before anything was saved.
        var changed = With(i => i["application"]!["photoText"] = "Neuer Text");
        Assert.Contains("Textversion", await OnboardingApp.ErrorAsync(await PutAsync(app, changed)));
        changed = With(i =>
        {
            i["application"]!["photoText"] = "Neuer Text";
            i["application"]!["textVersion"] = "2";
        });
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app, changed)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(app, changed)).StatusCode);
        Assert.Contains("Textversion", await OnboardingApp.ErrorAsync(await PutAsync(app, With(i => i["application"]!["textVersion"] = "2"))));
    }

    [Fact]
    public void Invalid_values_are_reported()
    {
        static List<string> Errors(Action<JsonObject> change) => SettingsService.Validate(With(change).Deserialize<ClubSettingsInput>(Web)!);
        Assert.Empty(Errors(_ => { }));
        Assert.Empty(Errors(i => i["course"] = null));
        Assert.Contains(Errors(i => i["application"]!["privacyText"] = " "), e => e.Contains("Datenschutz"));
        Assert.Contains(Errors(i => i["application"]!["statutesText"] = null), e => e.Contains("Statuten"));
        Assert.Contains(Errors(i => i["application"]!["textVersion"] = ""), e => e.Contains("Textversion"));
        Assert.Contains(Errors(i => i["application"]!["privacyUrl"] = "javascript:alert(1)"), e => e.Contains("http"));
        Assert.Contains(Errors(i => i["application"]!["statutesUrl"] = "/statuten"), e => e.Contains("http"));
        Assert.Contains(Errors(i => i["application"]!["confirmationDays"] = 0), e => e.Contains("Fristen"));
        Assert.Contains(Errors(i => i["application"]!["closedRetentionMonths"] = -1), e => e.Contains("Monaten"));
        Assert.Contains(Errors(i => i["application"]!["paymentReminderDays"] = 30), e => e.Contains("Verfall"));
        Assert.Contains(Errors(i => i["course"]!["name"] = " "), e => e.Contains("Kursname"));
        Assert.Contains(Errors(i => i["course"]!["fee"] = -1), e => e.Contains("Kursgebühr"));
        Assert.Contains(Errors(i => i["course"]!["fee"] = 10.005m), e => e.Contains("Kursgebühr"));
        Assert.Contains(Errors(i => i["course"] = "x"), e => e.Contains("ungültig"));
        Assert.Contains(Errors(i => i["mailTemplates"]!["acceptanceBody"] = "{stufe}"), e => e.Contains("Text Aufnahme") && e.Contains("{stufe}"));
        Assert.Contains(Errors(i => i["mailTemplates"]!["rejectionBody"] = "{betrag}"), e => e.Contains("Text Ablehnung"));
        Assert.Contains(Errors(i => i["mailTemplates"]!["rejectionSubject"] = ""), e => e.Contains("Betreff Ablehnung"));
    }

    [Fact]
    public void Rows_saved_before_the_new_templates_load_with_defaults()
    {
        var row = new ClubSettings { MailTemplates = """{"feeNoticeSubject":"Eigener Betreff"}""", FeeCategories = "[]", DunningLevels = "[]" };
        var o = new ClubOptions { Course = new CourseOptions { Name = "Konfiguriert" } };
        row.ApplyTo(o);
        Assert.Equal("Eigener Betreff", o.MailTemplates.FeeNoticeSubject);
        Assert.Equal(new MailTemplateOptions().AcceptanceBody, o.MailTemplates.AcceptanceBody);
        Assert.Equal(new MailTemplateOptions().RejectionSubject, o.MailTemplates.RejectionSubject);
        Assert.Equal("Konfiguriert", o.Course.Name);
    }

    [Theory]
    [InlineData(ApplicationStatus.Unconfirmed, true)]
    [InlineData(ApplicationStatus.Applied, true)]
    [InlineData(ApplicationStatus.Accepted, true)]
    [InlineData(ApplicationStatus.Rejected, false)]
    [InlineData(ApplicationStatus.Lapsed, false)]
    public async Task Categories_of_open_applications_cannot_be_removed(ApplicationStatus status, bool blocked)
    {
        await using var app = new OnboardingApp(pg);
        await app.InScopeAsync(async (_, db) =>
        {
            db.MembershipApplications.Add(new MembershipApplication { Status = status, FeeCategory = "family" });
            await db.SaveChangesAsync();
        });
        var input = OldInput();
        input["feeCategories"]!.AsArray().RemoveAt(1);
        var res = await PutAsync(app, input);
        if (blocked) Assert.Contains("offenen Anträgen verwendet: family", await OnboardingApp.ErrorAsync(res));
        else Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }
}
