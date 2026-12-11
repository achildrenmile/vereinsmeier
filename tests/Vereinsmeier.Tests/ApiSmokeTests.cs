using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Vereinsmeier.Tests;

/// <summary>
/// Test authentication: header "X-Test-Roles: praesident,kassier" authenticates with these roles.
/// Optional "X-Test-Sub" (account id and username), "X-Test-Email" and "X-Test-Email-Verified" add the identity claims.
/// </summary>
public sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
    : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Test-Roles", out var roles)) return Task.FromResult(AuthenticateResult.NoResult());
        var id = new ClaimsIdentity("test", "preferred_username", "role");
        var sub = Request.Headers["X-Test-Sub"].FirstOrDefault();
        id.AddClaim(new Claim("preferred_username", sub ?? "tester"));
        if (sub is not null) id.AddClaim(new Claim("sub", sub));
        if (Request.Headers["X-Test-Email"].FirstOrDefault() is { } email) id.AddClaim(new Claim("email", email));
        if (Request.Headers["X-Test-Email-Verified"].FirstOrDefault() is { } verified) id.AddClaim(new Claim("email_verified", verified));
        foreach (var r in roles.ToString().Split(',')) id.AddClaim(new Claim("role", r));
        if (Request.Headers.TryGetValue("X-Test-Amr", out var amr))
            foreach (var a in amr.ToString().Split(',')) id.AddClaim(new Claim("amr", a));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "test")));
    }
}

[Trait("Category", "Integration")]
public class ApiSmokeTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static HttpRequestMessage As(HttpMethod m, string url, string roles, string? amr = "pwd,otp")
    {
        var r = new HttpRequestMessage(m, url);
        r.Headers.Add("X-Test-Roles", roles);
        if (amr is not null) r.Headers.Add("X-Test-Amr", amr);
        return r;
    }

    private WebApplicationFactory<Program> Factory()
    {
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "a" + Guid.NewGuid().ToString("N") };
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Db", csb.ConnectionString);
            b.UseSetting("VM_ROLE", "api");
            b.UseSetting("Db:MigrateOnStart", "true");
            b.UseSetting("Club:Iban", "AT611904300234573201");
            b.UseSetting("Auth:RequireMfa", "true");
            b.ConfigureServices(s => s.AddAuthentication(o =>
            {
                o.DefaultAuthenticateScheme = "test";
                o.DefaultChallengeScheme = "test";
            }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { }));
        });
    }

    [Fact]
    public async Task Health_public_application_and_role_protection()
    {
        await using var f = Factory();
        var http = f.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/members")).StatusCode);

        var apply = await http.PostAsJsonAsync("/api/applications", new
        {
            firstName = "Anna", lastName = "Musterfrau", email = "anna@example.org", feeCategory = "single", privacyConsent = true,
        });
        Assert.Equal(HttpStatusCode.Created, apply.StatusCode);

        var bad = await http.PostAsJsonAsync("/api/applications", new { firstName = "X", lastName = "Y", email = "x@example.org", feeCategory = "single", privacyConsent = false });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.Contains("Datenschutz", await bad.Content.ReadAsStringAsync());

        var member = new HttpRequestMessage(HttpMethod.Get, "/api/members");
        member.Headers.Add("X-Test-Roles", "mitglied");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(member)).StatusCode);

        var list = await http.SendAsync(As(HttpMethod.Get, "/api/members", "praesident"));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains("Musterfrau", await list.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(As(HttpMethod.Get, "/api/cash/years/2026/report", "rechnungspruefer"))).StatusCode);
        var auditorWrite = As(HttpMethod.Post, "/api/cash/entries", "rechnungspruefer");
        auditorWrite.Content = JsonContent.Create(new { });
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(auditorWrite)).StatusCode);
    }

    [Fact]
    public async Task Member_lifecycle_endpoints_are_Praesidium_only()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        var id = Guid.NewGuid();
        HttpRequestMessage TypeChange(string roles)
        {
            var r = As(HttpMethod.Post, $"/api/members/{id}/type", roles);
            r.Content = JsonContent.Create(new { type = "Ordinary", resolutionId = Guid.NewGuid() });
            return r;
        }

        foreach (var roles in new[] { "kassier", "mitglied", "rechnungspruefer" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, $"/api/members/{id}/lifecycle", roles))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, $"/api/members/{id}/termination-letter.pdf", roles))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(TypeChange(roles))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync($"/api/members/{id}/lifecycle")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(As(HttpMethod.Get, $"/api/members/{id}/lifecycle", "praesident"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(As(HttpMethod.Get, $"/api/members/{id}/termination-letter.pdf", "vizepraesident"))).StatusCode);
        var change = await http.SendAsync(TypeChange("praesident"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, change.StatusCode);
        Assert.Contains("nicht gefunden", await change.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Payment_endpoints_are_for_finance_roles_only()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        var claim = Guid.NewGuid();

        HttpRequestMessage Pay(string roles)
        {
            var r = As(HttpMethod.Post, $"/api/fees/claims/{claim}/payments", roles);
            r.Content = JsonContent.Create(new { kind = "Cash", date = "2026-12-01", amount = 30m });
            return r;
        }
        HttpRequestMessage Upload(string roles)
        {
            var r = As(HttpMethod.Post, "/api/fees/bank-import/csv/preview", roles);
            var form = new MultipartFormDataContent
            {
                { new ByteArrayContent("Buchungsdatum;Betrag\n01.12.2026;30,00\n"u8.ToArray()), "file", "auszug.csv" },
                { new StringContent("""{"dateColumn":"Buchungsdatum","amountColumn":"Betrag","encoding":"utf-8"}"""), "format" },
            };
            r.Content = form;
            return r;
        }

        foreach (var role in new[] { "mitglied", "rechnungspruefer" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Pay(role))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Upload(role))).StatusCode);
        }
        foreach (var role in new[] { "kassier", "praesident", "vizepraesident" })
        {
            // Allowed; the unknown claim is a domain error, not an authorization failure.
            var pay = await http.SendAsync(Pay(role));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, pay.StatusCode);
            Assert.Contains("Forderung nicht gefunden", await pay.Content.ReadAsStringAsync());
            var preview = await http.SendAsync(Upload(role));
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            Assert.Contains("\"total\":1", await preview.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(As(HttpMethod.Get, "/api/fees/bank-import/csv-formats", "kassier"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, "/api/fees/claims/" + claim + "/payments", "rechnungspruefer"))).StatusCode);
    }

    [Fact]
    public async Task Self_service_and_retention_role_protection()
    {
        await using var f = Factory();
        var http = f.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/me/export")).StatusCode);

        var unlinked = As(HttpMethod.Get, "/api/me", "mitglied", amr: null);
        unlinked.Headers.Add("X-Test-Sub", "nobody");
        var status = await http.SendAsync(unlinked);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Contains("\"link\":null", await status.Content.ReadAsStringAsync());
        foreach (var url in new[] { "/api/me/claims", "/api/me/loans", "/api/me/export" })
        {
            var r = As(HttpMethod.Get, url, "mitglied", amr: null);
            r.Headers.Add("X-Test-Sub", "nobody");
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(r)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, "/api/account-links/pending", "mitglied"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, "/api/retention/preview", "kassier"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, "/api/retention/preview", "praesident", amr: "pwd"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(As(HttpMethod.Get, "/api/retention/preview", "praesident"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(As(HttpMethod.Get, "/api/account-links/pending", "vizepraesident"))).StatusCode);
    }

    [Fact]
    public async Task Privileged_roles_need_a_second_factor()
    {
        await using var f = Factory();
        var http = f.CreateClient();

        var pwdOnly = await http.SendAsync(As(HttpMethod.Get, "/api/members", "praesident", amr: "pwd"));
        Assert.Equal(HttpStatusCode.Forbidden, pwdOnly.StatusCode);
        Assert.Contains("mfa_required", await pwdOnly.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, "/api/fees/claims?year=2027", "kassier", amr: null))).StatusCode);

        var withOtp = await http.SendAsync(As(HttpMethod.Get, "/api/members", "praesident"));
        Assert.Equal(HttpStatusCode.OK, withOtp.StatusCode);
        Assert.Equal("nosniff", withOtp.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-store", withOtp.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Application_form_is_rate_limited_and_has_a_honeypot()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        object App(int i, string? website = null) => new
        {
            firstName = "Bot", lastName = "Test" + i, email = $"t{i}@example.org", feeCategory = "single", privacyConsent = true, website,
        };

        var trap = await http.PostAsJsonAsync("/api/applications", App(0, "https://spam.example"));
        Assert.Equal(HttpStatusCode.Created, trap.StatusCode);
        var list = await http.SendAsync(As(HttpMethod.Get, "/api/members", "praesident"));
        Assert.DoesNotContain("Test0", await list.Content.ReadAsStringAsync());

        // Limit 5 per IP and hour; the honeypot request above counts as well.
        for (var i = 1; i <= 4; i++)
            Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/applications", App(i))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.PostAsJsonAsync("/api/applications", App(5))).StatusCode);
    }
}
