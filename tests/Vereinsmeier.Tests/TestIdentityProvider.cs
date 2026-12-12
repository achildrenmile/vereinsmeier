using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Vereinsmeier.Tests;

/// <summary>Signs access tokens with a key made for the test. The app checks them as in operation; only the metadata and the public key come from here.</summary>
public sealed class TestIdentityProvider : IDisposable
{
    public const string Issuer = "https://login.example.org/realms/musterverein";
    public const string Audience = "vereinsmeier-api";

    public RSA Rsa { get; } = RSA.Create(2048);
    public RsaSecurityKey Key { get; }

    public TestIdentityProvider() => Key = new RsaSecurityKey(Rsa) { KeyId = "key-1" };

    public void Dispose() => Rsa.Dispose();

    /// <summary>App without a database that trusts this provider.</summary>
    public void Configure(IWebHostBuilder b)
    {
        b.UseSetting("VM_ROLE", "api");
        b.UseSetting("Db:MigrateOnStart", "false");
        b.UseSetting("ConnectionStrings:Db", "Host=database.invalid");
        b.UseSetting("Auth:Authority", Issuer);
        b.UseSetting("Auth:Audience", Audience);
        b.ConfigureTestServices(s => s.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme,
            o => o.BackchannelHttpHandler = new FakeProvider(Rsa.ExportParameters(false), Key.KeyId)));
    }

    private sealed class FakeProvider(RSAParameters publicKey, string keyId) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            object? body = request.RequestUri!.AbsoluteUri switch
            {
                Issuer + "/.well-known/openid-configuration" => new { issuer = Issuer, jwks_uri = Issuer + "/certs" },
                Issuer + "/certs" => new
                {
                    keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = keyId, n = Base64UrlEncoder.Encode(publicKey.Modulus), e = Base64UrlEncoder.Encode(publicKey.Exponent) } },
                },
                _ => null,
            };
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") });
        }
    }

    /// <summary>The claims Keycloak puts into an access token of the web app for a Präsident.</summary>
    public static Dictionary<string, object> Claims() => new()
    {
        ["iss"] = Issuer,
        ["aud"] = new[] { Audience, "account" },
        ["azp"] = "vereinsmeier-web",
        ["typ"] = "Bearer",
        ["sub"] = "00000000-0000-0000-0000-000000000001",
        ["preferred_username"] = "paula",
        ["iat"] = At(-1),
        ["exp"] = At(5),
        ["realm_access"] = new { roles = new[] { "praesident", "offline_access" } },
    };

    public static long At(int minutes) => DateTimeOffset.UtcNow.AddMinutes(minutes).ToUnixTimeSeconds();

    public static string Sign(Dictionary<string, object> claims, SecurityKey with, string algorithm = SecurityAlgorithms.RsaSha256) =>
        new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(JsonSerializer.Serialize(claims), new SigningCredentials(with, algorithm));
}
