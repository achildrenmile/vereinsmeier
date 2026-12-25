using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Fees;

namespace Vereinsmeier.Tests;

[Trait("Category", "Integration")]
public class SettingsFallbackTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";

    [Fact]
    public async Task Going_back_to_the_configuration_keeps_categories_that_are_in_use()
    {
        await using var app = new OnboardingApp(pg);
        var settings = System.Text.Json.Nodes.JsonNode.Parse((await app.JsonAsync(HttpMethod.Get, "/api/settings", P)).GetRawText())!.AsObject();
        settings["feeCategories"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["key"] = "patron", ["label"] = "Förderer", ["amount"] = 100 });
        await app.JsonAsync(HttpMethod.Put, "/api/settings", P, settings);
        await app.InScopeAsync((_, db) => { var m = OnboardingApp.Member(1, "Anna", "Muster", "anna@example.org"); m.FeeCategory = "patron"; db.Members.Add(m); return db.SaveChangesAsync(); });
        Assert.Contains("patron", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Delete, "/api/settings", P)));
        await app.InScopeAsync((_, db) => db.Members.ExecuteUpdateAsync(s => s.SetProperty(m => m.FeeCategory, "single")));
        Assert.True((await app.SendAsync(HttpMethod.Delete, "/api/settings", P)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task An_invalid_configured_iban_is_shown_to_Praesidium_and_Kassier()
    {
        await using var app = new OnboardingApp(pg);
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/fees/runs/notices", "kassier")).GetProperty("problems").EnumerateArray());
        await using var broken = app.WithWebHostBuilder(b => b.UseSetting("Club:Iban", "AT611904300234573202"));
        async Task<string> Body(string url, string role)
        {
            var r = new HttpRequestMessage(HttpMethod.Get, url);
            r.Headers.Add("X-Test-Roles", role);
            return System.Text.RegularExpressions.Regex.Unescape(await (await broken.CreateClient().SendAsync(r)).Content.ReadAsStringAsync());
        }
        Assert.Contains("IBAN des Vereins ist ungültig", await Body("/api/fees/runs/notices", "kassier"));
        Assert.Contains("IBAN des Vereins ist ungültig", await Body("/api/settings", P));
    }
}
