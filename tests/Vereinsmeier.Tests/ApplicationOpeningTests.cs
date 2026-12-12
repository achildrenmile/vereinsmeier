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
        await SetOnlineOpenAsync(app, true);
        Assert.Equal(HttpStatusCode.Created, (await app.SubmitAsync(ApplicationForms.Adult() with { Email = "zwei@example.org" })).StatusCode);
    }

    [Fact]
    public async Task Changing_the_switch_is_audited_and_keeps_the_other_settings()
    {
        await using var app = new App(pg, Closed);
        await app.AddPraesidiumAsync();
        await SetOnlineOpenAsync(app, true);
        var changes = await app.DbAsync(db => db.AuditEntries.Where(a => a.Entity == nameof(ClubSettings)).OrderByDescending(a => a.Id).Select(a => a.Changes).FirstAsync());
        Assert.Contains("onlineOpen", changes);
        Assert.True(JsonDocument.Parse(await app.DbAsync(db => db.ClubSettings.Select(s => s.Application).SingleAsync())).RootElement.GetProperty("onlineOpen").GetBoolean());
        Assert.Equal(HttpStatusCode.Created, (await app.SubmitAsync(ApplicationForms.Adult())).StatusCode);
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
