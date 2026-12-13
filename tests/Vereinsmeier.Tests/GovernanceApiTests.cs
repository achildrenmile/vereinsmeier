using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>Like <see cref="TestAuthHandler"/>, plus "X-Test-Email" for the email claim; "X-Test-User" is also the account id.</summary>
public sealed class TestAuthWithEmailHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
    : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Test-Roles", out var roles)) return Task.FromResult(AuthenticateResult.NoResult());
        var id = new ClaimsIdentity("test", "preferred_username", "role");
        var user = Request.Headers["X-Test-User"].FirstOrDefault() ?? "tester";
        id.AddClaim(new Claim("preferred_username", user));
        id.AddClaim(new Claim("sub", user));
        if (Request.Headers.TryGetValue("X-Test-Email", out var email)) id.AddClaim(new Claim("email", email.ToString()));
        foreach (var r in roles.ToString().Split(',')) id.AddClaim(new Claim("role", r));
        id.AddClaim(new Claim("amr", "pwd"));
        id.AddClaim(new Claim("amr", "otp"));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "test")));
    }
}

[Trait("Category", "Integration")]
public class GovernanceApiTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static HttpRequestMessage As(HttpMethod m, string url, string roles, string? email = null, object? body = null)
    {
        var r = new HttpRequestMessage(m, url);
        r.Headers.Add("X-Test-Roles", roles);
        if (email is not null)
        {
            r.Headers.Add("X-Test-Email", email);
            r.Headers.Add("X-Test-User", email.Split('@')[0].ToLowerInvariant());
        }
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    private WebApplicationFactory<Program> Factory(FakeMail mail)
    {
        var connection = pg.NewDatabase("ga");
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Db", connection);
            b.UseSetting("VM_ROLE", "api");
            b.UseSetting("Db:MigrateOnStart", "false");
            b.UseSetting("Auth:RequireMfa", "true");
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IMailSender>();
                s.AddSingleton<IMailSender>(mail);
                s.AddAuthentication(o =>
                {
                    o.DefaultAuthenticateScheme = "test";
                    o.DefaultChallengeScheme = "test";
                }).AddScheme<AuthenticationSchemeOptions, TestAuthWithEmailHandler>("test", _ => { });
            });
        });
    }

    [Fact]
    public async Task Governance_endpoints_need_the_Praesidium_role()
    {
        await using var f = Factory(new FakeMail());
        var http = f.CreateClient();
        string[] urls = ["/api/resolutions/search", "/api/resolutions/export.pdf", "/api/circulars", "/api/praesidium", "/api/meetings/rules"];
        foreach (var url in urls)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, url, "mitglied"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, url, "rechnungspruefer"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(As(HttpMethod.Get, url, "vizepraesident"))).StatusCode);
        }
        var rules = await (await http.SendAsync(As(HttpMethod.Get, "/api/meetings/rules", "praesident"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(f.Services.GetRequiredService<IOptions<ClubOptions>>().Value.GeneralAssemblyNoticeDays, rules.GetProperty("generalAssemblyNoticeDays").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden,
            (await http.SendAsync(As(HttpMethod.Post, "/api/circulars", "kassier", body: new { title = "x", text = "y", deadline = DateTimeOffset.UtcNow.AddDays(1) }))).StatusCode);
    }

    [Fact]
    public async Task Circular_resolution_and_register_over_the_api()
    {
        var mail = new FakeMail();
        await using var f = Factory(mail);
        var http = f.CreateClient();
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            Member[] members =
            [
                new Member { Number = 1, FirstName = "Paula", LastName = "Test", Email = "praes@example.org", Status = MemberStatus.Active, Type = MemberType.Ordinary, PraesidiumFunction = "Präsident" },
                new Member { Number = 2, FirstName = "Viktor", LastName = "Test", Email = "vize@example.org", Status = MemberStatus.Active, Type = MemberType.Ordinary, PraesidiumFunction = "Vizepräsident" },
            ];
            db.Members.AddRange(members);
            db.AccountLinks.AddRange(members.Select(m => new AccountLink { Subject = m.Email.Split('@')[0], Username = m.Email, Email = m.Email, MemberId = m.Id, Status = LinkStatus.Confirmed }));
            await db.SaveChangesAsync();
        }

        var notLinked = await http.SendAsync(As(HttpMethod.Post, "/api/circulars", "praesident", "unknown@example.org",
            new { title = "Test", text = "Text", deadline = DateTimeOffset.UtcNow.AddDays(3) }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, notLinked.StatusCode);

        var start = await http.SendAsync(As(HttpMethod.Post, "/api/circulars", "praesident", "praes@example.org",
            new { title = "Ankauf Mast", text = "Ankauf eines Antennenmasts.", deadline = DateTimeOffset.UtcNow.AddDays(3) }));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var id = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(2, mail.Sent.Count);

        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(As(HttpMethod.Post, $"/api/circulars/{id}/votes", "praesident", "praes@example.org", new { choice = "Yes" }))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await http.SendAsync(As(HttpMethod.Post, $"/api/circulars/{id}/votes", "praesident", "praes@example.org", new { choice = "No" }))).StatusCode);
        var last = await http.SendAsync(As(HttpMethod.Post, $"/api/circulars/{id}/votes", "vizepraesident", "VIZE@example.org", new { choice = "Yes" }));
        var decided = await last.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Decided", decided.GetProperty("status").GetString());
        Assert.StartsWith("P-", decided.GetProperty("resolutionLabel").GetString());
        Assert.Equal("vize", decided.GetProperty("votes")[1].GetProperty("actor").GetString());

        var list = await (await http.SendAsync(As(HttpMethod.Get, "/api/circulars", "praesident", "praes@example.org"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(list.GetProperty("rule").GetProperty("requireAllToTakePart").GetBoolean());
        Assert.Equal(1, list.GetProperty("items").GetArrayLength());

        var search = await (await http.SendAsync(As(HttpMethod.Get, "/api/resolutions/search?q=mast&body=Praesidium", "praesident"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, search.GetArrayLength());
        var resolutionId = search[0].GetProperty("id").GetGuid();
        Assert.Equal(id, search[0].GetProperty("circularId").GetGuid());

        var pdf = await http.SendAsync(As(HttpMethod.Get, $"/api/resolutions/{resolutionId}/pdf", "praesident"));
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        var register = await http.SendAsync(As(HttpMethod.Get, "/api/resolutions/export.pdf?year=2020", "praesident"));
        Assert.Equal("application/pdf", register.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await http.SendAsync(As(HttpMethod.Get, "/api/resolutions/search?year=0", "praesident"))).StatusCode);
    }
}
