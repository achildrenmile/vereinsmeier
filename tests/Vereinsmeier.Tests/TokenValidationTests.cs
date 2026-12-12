using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using static Vereinsmeier.Tests.TestIdentityProvider;

namespace Vereinsmeier.Tests;

/// <summary>
/// ADR 0002: the real validation of access tokens, with keys made for the test. Only the identity provider is replaced:
/// its metadata and public key come from <see cref="TestIdentityProvider"/>. No database is needed.
/// </summary>
public sealed class TokenValidationTests : IDisposable
{
    /// <summary>For Präsident and Vizepräsident only; answers without a database.</summary>
    private const string PraesidiumUrl = "/api/member-types";
    private const string WithoutRuleUrl = "/api/test-without-rule";

    private readonly TestIdentityProvider provider = new();
    private readonly WebApplicationFactory<Program> app;
    private readonly HttpClient http;

    private RSA rsa => provider.Rsa;
    private RsaSecurityKey key => provider.Key;

    public TokenValidationTests()
    {
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            provider.Configure(b);
            b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, EndpointWithoutRule>());
        });
        http = app.CreateClient();
    }

    public void Dispose()
    {
        http.Dispose();
        app.Dispose();
        provider.Dispose();
    }

    /// <summary>An endpoint somebody added without RequireAuthorization or AllowAnonymous.</summary>
    private sealed class EndpointWithoutRule : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => builder =>
        {
            var endpoint = new RouteEndpoint(c => c.Response.WriteAsync("reached"), RoutePatternFactory.Parse(WithoutRuleUrl), 0, EndpointMetadataCollection.Empty, "without rule");
            builder.Use((c, run) =>
            {
                if (c.Request.Path == WithoutRuleUrl) c.SetEndpoint(endpoint);
                return run(c);
            });
            next(builder);
        };
    }

    private string Token(Action<Dictionary<string, object>>? change = null)
    {
        var claims = Claims();
        change?.Invoke(claims);
        return Sign(claims, key);
    }

    private async Task<HttpStatusCode> CallAsync(string? token, string url = PraesidiumUrl, HttpMethod? method = null)
    {
        var r = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        if (token is not null) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await http.SendAsync(r);
        return res.StatusCode;
    }

    [Fact]
    public async Task A_token_of_the_web_app_is_accepted()
    {
        Assert.Equal(HttpStatusCode.OK, await CallAsync(Token()));
        Assert.Equal(HttpStatusCode.OK, await CallAsync(Token(c => c["aud"] = Audience)));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(null));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync("no-token"));
    }

    [Fact]
    public async Task A_token_without_the_audience_of_the_api_is_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Token(c => c["aud"] = "other-api")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Token(c => c.Remove("aud"))));
        // Other clients of the same realm, such as Keycloak's own admin-cli and account, with a valid signature and the same roles.
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Token(c => (c["azp"], c["aud"]) = ("admin-cli", "account"))));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Token(c => { c["azp"] = "admin-cli"; c.Remove("aud"); })));
        // The ID token is made for the web app, not for the API.
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Token(c => (c["typ"], c["aud"]) = ("ID", "vereinsmeier-web"))));
    }

    [Fact]
    public async Task A_token_of_another_issuer_is_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Token(c => c["iss"] = "https://login.example.org/realms/master")));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Token(c => c.Remove("iss"))));
    }

    [Fact]
    public async Task A_token_signed_by_another_key_or_changed_afterwards_is_refused()
    {
        using var other = RSA.Create(2048);
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Sign(Claims(), new RsaSecurityKey(other) { KeyId = key.KeyId })));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Sign(Claims(), new RsaSecurityKey(other) { KeyId = "key-2" })));

        var parts = Token(c => c["realm_access"] = new { roles = new[] { "mitglied" } }).Split('.');
        var changed = string.Join('.', parts[0], Base64UrlEncoder.Encode(JsonSerializer.Serialize(Claims())), parts[2]);
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(changed));
    }

    [Fact]
    public async Task A_token_with_another_algorithm_is_refused()
    {
        var payload = Base64UrlEncoder.Encode(JsonSerializer.Serialize(Claims()));
        foreach (var alg in new[] { "none", "None" })
            Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync($"{Base64UrlEncoder.Encode($$"""{"alg":"{{alg}}","typ":"JWT"}""")}.{payload}."));

        // The public key is known to everybody; used as a shared secret it must prove nothing.
        foreach (var secret in new[] { Encoding.ASCII.GetBytes(rsa.ExportSubjectPublicKeyInfoPem()), rsa.ExportSubjectPublicKeyInfo(), rsa.ExportParameters(false).Modulus! })
            Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Sign(Claims(), new SymmetricSecurityKey(secret) { KeyId = key.KeyId }, SecurityAlgorithms.HmacSha256)));
    }

    [Fact]
    public async Task A_token_outside_its_validity_is_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Token(c => (c["iat"], c["exp"]) = (At(-20), At(-10)))));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Token(c => (c["nbf"], c["exp"]) = (At(10), At(20)))));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(Token(c => c.Remove("exp"))));
    }

    [Fact]
    public async Task Only_roles_of_the_realm_count()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await CallAsync(Token(c => c.Remove("realm_access"))));
        Assert.Equal(HttpStatusCode.Forbidden, await CallAsync(Token(c => c["realm_access"] = new { })));
        Assert.Equal(HttpStatusCode.Forbidden, await CallAsync(Token(c => c["realm_access"] = new { roles = new[] { "mitglied", "Praesident", "admin" } })));
        Assert.Equal(HttpStatusCode.Forbidden, await CallAsync(Token(c =>
        {
            c.Remove("realm_access");
            c["resource_access"] = new Dictionary<string, object> { ["vereinsmeier-web"] = new { roles = new[] { "praesident" } } };
            c["roles"] = new[] { "praesident" };
        })));
        Assert.Equal(HttpStatusCode.OK, await CallAsync(Token(c => c["realm_access"] = new { roles = new[] { "kassier", "vizepraesident" } })));
    }

    /// <summary>UC-S-03: forgetting the rule closes an endpoint, it does not open it.</summary>
    [Fact]
    public async Task An_endpoint_without_a_rule_is_refused_for_everybody()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await CallAsync(null, WithoutRuleUrl));
        Assert.Equal(HttpStatusCode.Forbidden, await CallAsync(Token(), WithoutRuleUrl));
    }

    [Fact]
    public async Task Public_and_unknown_addresses_answer_as_before()
    {
        Assert.Equal(HttpStatusCode.OK, await CallAsync(null, "/healthz"));
        Assert.Equal(HttpStatusCode.OK, await CallAsync(null, "/api/applications/challenge"));
        foreach (var token in new[] { null, Token() })
        {
            Assert.Equal(HttpStatusCode.NotFound, await CallAsync(token, "/api/unknown"));
            Assert.Equal(HttpStatusCode.MethodNotAllowed, await CallAsync(token, "/healthz", HttpMethod.Delete));
        }
    }
}
