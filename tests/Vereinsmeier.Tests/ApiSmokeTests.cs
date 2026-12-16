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
        var connection = pg.NewDatabase("a");
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Db", connection);
            b.UseSetting("VM_ROLE", "api");
            b.UseSetting("Db:MigrateOnStart", "false");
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
    public async Task Health_and_role_protection()
    {
        await using var f = Factory();
        var http = f.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/members")).StatusCode);

        var member = new HttpRequestMessage(HttpMethod.Get, "/api/members");
        member.Headers.Add("X-Test-Roles", "mitglied");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(member)).StatusCode);

        var list = await http.SendAsync(As(HttpMethod.Get, "/api/members", "praesident"));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(As(HttpMethod.Get, "/api/cash/years/2026/report", "kassier"))).StatusCode);
        // The role alone is not enough, see AuditorApiTests.
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, "/api/cash/years/2026/report", "rechnungspruefer"))).StatusCode);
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
            Assert.Contains("Beitrag nicht gefunden", await pay.Content.ReadAsStringAsync());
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

    /// <summary>Refusals and errors carry the same protective headers as answers with data, and nothing of them is cached.</summary>
    [Fact]
    public async Task Refusals_and_errors_carry_the_security_headers()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        var wrongInput = As(HttpMethod.Post, "/api/cash/entries", "kassier");
        wrongInput.Content = new StringContent("{", System.Text.Encoding.UTF8, "application/json");
        foreach (var (request, status) in new[]
        {
            (new HttpRequestMessage(HttpMethod.Get, "/api/members"), HttpStatusCode.Unauthorized),
            (As(HttpMethod.Get, "/api/members", "mitglied"), HttpStatusCode.Forbidden),
            (As(HttpMethod.Get, "/api/members", "praesident", amr: "pwd"), HttpStatusCode.Forbidden),
            (As(HttpMethod.Get, $"/api/members/{Guid.NewGuid()}", "praesident"), HttpStatusCode.NotFound),
            (wrongInput, HttpStatusCode.BadRequest),
        })
        {
            using var r = await http.SendAsync(request);
            var what = $"{request.Method} {request.RequestUri}";
            Assert.True(r.StatusCode == status, $"{what}: {r.StatusCode}");
            Assert.Equal("nosniff", Assert.Single(r.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal("DENY", Assert.Single(r.Headers.GetValues("X-Frame-Options")));
            Assert.Equal("no-referrer", Assert.Single(r.Headers.GetValues("Referrer-Policy")));
            Assert.Equal("default-src 'none'; frame-ancestors 'none'", Assert.Single(r.Headers.GetValues("Content-Security-Policy")));
            Assert.True(r.Headers.CacheControl?.NoStore, what + " may be cached");
            Assert.False(r.Headers.Contains("Server"), what + " names the server");
        }
    }
}
