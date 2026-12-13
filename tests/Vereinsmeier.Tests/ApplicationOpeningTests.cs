using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>UC-M-01: the online form is closed until the club opens it; everything else keeps working.</summary>
public partial class ApplicationIntakeTests
{
    private static readonly (string, string) Closed = ("Club:Application:OnlineOpen", "false");

    /// <summary>Saves the settings with the switch changed, as the settings page does.</summary>
    private static async Task SetOnlineOpenAsync(App app, bool open)
    {
        var settings = (await JsonAsync(await app.AsAsync("praesident", HttpMethod.Get, "/api/settings"))).Deserialize<JsonObject>()!;
        settings["application"]!["onlineOpen"] = open;
        await JsonAsync(await app.AsAsync("praesident", HttpMethod.Put, "/api/settings", settings));
    }

    /// <summary>What has to be there before the form can be opened: a published information and an approved record with the applications.</summary>
    private static Task<int> ReadyAsync(App app, bool information = true, bool record = true, string title = "Mitgliedsanträge und Aufnahme") => app.DbAsync(db =>
    {
        if (information) db.PrivacyInformation.Add(new() { Number = 1, Text = "Erste Fassung", PublishedOn = new(2026, 12, 12), PublishedAt = Start, PublishedBy = "tester" });
        if (record) db.RecordVersions.Add(new() { Number = db.RecordVersions.Count() + 1, ApprovedOn = new(2026, 12, 12), ApprovedAt = Start, ApprovedBy = "tester", Content = JsonSerializer.Serialize(new { entries = new[] { new { title } } }) });
        return db.SaveChangesAsync();
    });

    private static async Task<Dictionary<string, bool>> ChecksAsync(App app) => (await JsonAsync(await app.AsAsync("praesident", HttpMethod.Get, "/api/settings"))).GetProperty("openingChecks").EnumerateArray()
        .ToDictionary(c => c.GetProperty("key").GetString()!, c => c.GetProperty("done").GetBoolean());

    private static async Task<HttpResponseMessage> TrySetOnlineOpenAsync(App app, bool open)
    {
        var settings = (await JsonAsync(await app.AsAsync("praesident", HttpMethod.Get, "/api/settings"))).Deserialize<JsonObject>()!;
        settings["application"]!["onlineOpen"] = open;
        return await app.AsAsync("praesident", HttpMethod.Put, "/api/settings", settings);
    }

    [Fact]
    public async Task Opening_needs_the_privacy_information_and_the_record_and_warns_about_the_rest()
    {
        await using var app = new App(pg, Closed);
        await app.AddPraesidiumAsync();
        Assert.Equal(new() { ["information"] = false, ["record"] = false, ["framework"] = false, ["test-mail"] = false }, await ChecksAsync(app));
        await AssertErrorAsync(await TrySetOnlineOpenAsync(app, true), "Die Datenschutzinformation ist veröffentlicht.");

        await ReadyAsync(app, record: false);
        await AssertErrorAsync(await TrySetOnlineOpenAsync(app, true), "Das Verarbeitungsverzeichnis ist freigegeben");
        // An approved record without the admission of members does not count.
        await ReadyAsync(app, information: false, title: "Kassa");
        await AssertErrorAsync(await TrySetOnlineOpenAsync(app, true), "enthält die Aufnahme von Mitgliedern");
        Assert.False((await JsonAsync(await app.Http.GetAsync("/api/applications/form"))).GetProperty("open").GetBoolean());

        // Framework resolution and test mail are missing: a warning, no refusal.
        await ReadyAsync(app, information: false, title: "Mitgliedsanträge und Aufnahme");
        var saved = await JsonAsync(await TrySetOnlineOpenAsync(app, true));
        var warnings = saved.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("Rahmenbeschluss"));
        Assert.Contains(warnings, w => w.Contains("Test-E-Mail"));
        Assert.True((await JsonAsync(await app.Http.GetAsync("/api/applications/form"))).GetProperty("open").GetBoolean());
        (await TrySetOnlineOpenAsync(app, false)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task An_open_form_stays_open_shows_what_is_missing_and_a_reset_does_not_open_it_past_the_checks()
    {
        await using var app = new App(pg); // open by configuration, as from before the checks
        await app.AddPraesidiumAsync();
        Assert.False((await ChecksAsync(app))["information"]);
        (await TrySetOnlineOpenAsync(app, true)).EnsureSuccessStatusCode();
        (await TrySetOnlineOpenAsync(app, false)).EnsureSuccessStatusCode();
        await AssertErrorAsync(await app.AsAsync("praesident", HttpMethod.Delete, "/api/settings"), "noch nicht geöffnet werden");
        await AssertErrorAsync(await TrySetOnlineOpenAsync(app, true), "noch nicht geöffnet werden");
    }

    [Fact]
    public async Task The_test_mail_goes_to_the_own_confirmed_address_and_counts_once_it_was_sent()
    {
        await using var app = new App(pg, Closed);
        async Task<HttpResponseMessage> TestAsync(string roles, string? verified = "true")
        {
            var r = new HttpRequestMessage(HttpMethod.Post, "/api/mail-outbox/test");
            r.Headers.Add("X-Test-Roles", roles);
            r.Headers.Add("X-Test-Sub", "paula");
            r.Headers.Add("X-Test-Email", "paula@example.org");
            if (verified is not null) r.Headers.Add("X-Test-Email-Verified", verified);
            return await app.Http.SendAsync(r);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await TestAsync("kassier")).StatusCode);
        await AssertErrorAsync(await TestAsync("praesident", null), "keine bestätigte E-Mail-Adresse");
        Assert.Equal("paula@example.org", (await JsonAsync(await TestAsync("praesident"))).GetProperty("to").GetString());
        await AssertErrorAsync(await TestAsync("praesident"), "warte eine Minute");
        Assert.Single(await app.MailsAsync("paula@example.org"));
        Assert.False((await ChecksAsync(app))["test-mail"]); // only queued
        await app.DbAsync(db => db.OutboxMails.ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, OutboxStatus.Sent)));
        Assert.True((await ChecksAsync(app))["test-mail"]);
    }

    [Fact]
    public void The_form_is_closed_by_default()
    {
        Assert.False(new ApplicationOptions().OnlineOpen);
        Assert.False(new ClubOptions().Application.OnlineOpen);
    }

    [Fact]
    public async Task A_closed_form_refuses_the_challenge_and_the_submission_with_a_clear_message()
    {
        await using var app = new App(pg, Closed);
        var form = await JsonAsync(await app.Http.GetAsync("/api/applications/form"));
        Assert.False(form.GetProperty("open").GetBoolean());

        var challenge = await app.Http.GetAsync("/api/applications/challenge");
        Assert.Equal(HttpStatusCode.Forbidden, challenge.StatusCode);
        Assert.Contains("nicht geöffnet", (await challenge.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        var post = await app.Http.PostAsJsonAsync("/api/applications", ApplicationForms.Adult() with { Challenge = "x", Nonce = 0 });
        Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
        Assert.Contains("nicht geöffnet", (await post.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        // Also the bot trap does not answer "saved" while closed.
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Http.PostAsJsonAsync("/api/applications", new { website = "https://spam.example" })).StatusCode);
        Assert.Equal(0, await app.DbAsync(db => db.MembershipApplications.CountAsync()));
    }

    [Fact]
    public async Task An_open_form_works_and_says_so()
    {
        await using var app = new App(pg);
        Assert.True((await JsonAsync(await app.Http.GetAsync("/api/applications/form"))).GetProperty("open").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, (await app.SubmitAsync(ApplicationForms.Adult())).StatusCode);
    }

    [Fact]
    public async Task Closing_the_form_keeps_confirmation_paper_entry_and_staff_views_working()
    {
        await using var app = new App(pg);
        await app.AddPraesidiumAsync();
        await app.SubmitAsync(ApplicationForms.Adult());
        var token = await app.TokenAsync("mia@example.org");

        await SetOnlineOpenAsync(app, false);

        Assert.False((await JsonAsync(await app.Http.GetAsync("/api/applications/form"))).GetProperty("open").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await app.Http.PostAsJsonAsync("/api/applications/confirmation", new { token })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.ConfirmAsync(token)).StatusCode);
        Assert.Equal(ApplicationStatus.Applied, (await app.SingleAsync()).Status);
        Assert.Equal(HttpStatusCode.OK, (await app.AsAsync("praesident", HttpMethod.Get, "/api/membership-applications")).StatusCode);

        // Replacing an unconfirmed application is a new submission and therefore refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Http.PostAsJsonAsync("/api/applications", ApplicationForms.Adult() with { Challenge = "x", Nonce = 0 })).StatusCode);

        // The Präsidium still enters paper applications.
        var paper = ApplicationForms.Minor();
        Assert.Equal(HttpStatusCode.Created, (await app.AsAsync("praesident", HttpMethod.Post, "/api/membership-applications", paper)).StatusCode);

        // And opening it again works.
        await ReadyAsync(app);
        await SetOnlineOpenAsync(app, true);
        Assert.Equal(HttpStatusCode.Created, (await app.SubmitAsync(ApplicationForms.Adult() with { Email = "zwei@example.org", PrivacyInformation = 1 })).StatusCode);
    }

    [Fact]
    public async Task Changing_the_switch_is_audited_and_keeps_the_other_settings()
    {
        await using var app = new App(pg, Closed);
        await app.AddPraesidiumAsync();
        await ReadyAsync(app);
        await SetOnlineOpenAsync(app, true);
        var changes = await app.DbAsync(db => db.AuditEntries.Where(a => a.Entity == nameof(ClubSettings)).OrderByDescending(a => a.Id).Select(a => a.Changes).FirstAsync());
        Assert.Contains("onlineOpen", changes);
        Assert.True(JsonDocument.Parse(await app.DbAsync(db => db.ClubSettings.Select(s => s.Application).SingleAsync())).RootElement.GetProperty("onlineOpen").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, (await app.SubmitAsync(ApplicationForms.Adult() with { PrivacyInformation = 1 })).StatusCode);
    }

    [Fact]
    public void Settings_saved_before_the_switch_exist_load_as_closed_and_lose_nothing()
    {
        var row = new ClubSettings
        {
            FeeCategories = "[]", DunningLevels = "[]",
            Application = """{"statutesUrl":"https://example.org/s","textVersion":"7","confirmationDays":9,"statutesText":"A","privacyText":"B","photoText":"C"}""",
        };
        var o = new ClubOptions { Application = { OnlineOpen = true } };
        row.ApplyTo(o);
        Assert.False(o.Application.OnlineOpen);
        Assert.Equal(("https://example.org/s", "7", 9, "A"), (o.Application.StatutesUrl, o.Application.TextVersion, o.Application.ConfirmationDays, o.Application.StatutesText));
    }
}
