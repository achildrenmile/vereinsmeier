using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Vereinsmeier.Tests;

/// <summary>
/// Every endpoint below /api must carry an authorization policy (or roles). An endpoint without one is only allowed
/// if it is on one of the two reviewed lists below, each with the reason. A new endpoint without policy fails the test:
/// give it a policy, or add it here after a review.
/// </summary>
public class EndpointAuthorizationTests
{
    /// <summary>Open to everyone on purpose (AllowAnonymous). Key: "METHOD /pattern".</summary>
    private static readonly Dictionary<string, string> Anonymous = new()
    {
        ["GET /api/applications/form"] = "public application form: club name and member types for the form",
        ["GET /api/applications/challenge"] = "proof-of-work challenge, needed before anyone can apply",
        ["POST /api/applications"] = "public application; honeypot, proof of work, strict rate limit, double opt-in",
        ["POST /api/applications/confirmation"] = "applicant reads the pending application with the mailed single-use token",
        ["POST /api/applications/confirm"] = "double opt-in; the mailed single-use token is the credential",
        ["GET /api/privacy-information"] = "privacy notice must be readable without login (GDPR information duty)",
        ["GET /api/privacy-information/link"] = "link to the current privacy notice for the public form",
        ["GET /api/privacy-information/{number:int}"] = "an earlier version of the published privacy notice",
        ["POST /api/takeover-completion/open"] = "takeover: the invited member opens the form with the mailed single-use token; rate limited",
        ["POST /api/takeover-completion/submit"] = "takeover: the invited member submits the data; rate limited, size limited",
        ["POST /api/takeover-completion/confirm"] = "takeover: the invited member confirms with the mailed single-use token; rate limited",
    };

    /// <summary>Requires a login but no role or policy: everybody authenticated may call it, data is scoped to the caller.</summary>
    private static readonly Dictionary<string, string> AuthenticatedOnly = new()
    {
        ["GET /api/me"] = "link status of the own account; works on the caller's token subject only",
        ["POST /api/me/link-request"] = "a signed-in account asks for the link to a member record; a person in the Praesidium confirms it",
    };

    private static WebApplicationFactory<Program> Factory() => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        // Only the route table is read; the database is never contacted.
        b.UseSetting("ConnectionStrings:Db", "Host=127.0.0.1;Port=1;Database=unused;Username=u;Password=p;Timeout=1");
        b.UseSetting("VM_ROLE", "api");
        b.UseSetting("Db:MigrateOnStart", "false");
        b.UseSetting("Club:Iban", "AT611904300234573201");
    });

    private static List<(string Key, RouteEndpoint Endpoint)> ApiEndpoints(IServiceProvider services) =>
        services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText is { } t && t.TrimStart('/').StartsWith("api/", StringComparison.OrdinalIgnoreCase))
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"]).Select(m => ($"{m} /{e.RoutePattern.RawText!.Trim('/')}", e)))
            .ToList();

    [Fact]
    public void Every_api_endpoint_has_an_authorization_policy_or_a_reviewed_exception()
    {
        using var f = Factory();
        var endpoints = ApiEndpoints(f.Services);
        Assert.True(endpoints.Count > 50, $"only {endpoints.Count} /api endpoints found; is the route table complete?");

        var problems = new List<string>();
        foreach (var (key, e) in endpoints)
        {
            var anonymous = e.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            var data = e.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var hasPolicy = data.Any(d => !string.IsNullOrEmpty(d.Policy) || !string.IsNullOrEmpty(d.Roles));
            if (anonymous)
            {
                if (!Anonymous.ContainsKey(key)) problems.Add($"{key}: anonymous, but not on the reviewed list");
            }
            else if (hasPolicy)
            {
                if (Anonymous.ContainsKey(key) || AuthenticatedOnly.ContainsKey(key)) problems.Add($"{key}: has a policy but is on an exception list; remove the entry");
            }
            else if (data.Count > 0)
            {
                if (!AuthenticatedOnly.ContainsKey(key)) problems.Add($"{key}: login only, no policy, and not on the reviewed list");
            }
            else problems.Add($"{key}: NO authorization at all");
        }
        Assert.True(problems.Count == 0, "Endpoints without an authorization policy:\n" + string.Join("\n", problems));
    }

    [Fact]
    public void Exception_lists_contain_no_stale_entries_and_every_entry_has_a_reason()
    {
        using var f = Factory();
        var keys = ApiEndpoints(f.Services).Select(e => e.Key).ToHashSet();
        var all = Anonymous.Concat(AuthenticatedOnly).ToList();
        Assert.All(all, kv => Assert.False(string.IsNullOrWhiteSpace(kv.Value), $"{kv.Key} has no reason"));
        var stale = all.Select(kv => kv.Key).Where(k => !keys.Contains(k)).ToList();
        Assert.True(stale.Count == 0, "Entries without a matching endpoint (remove them):\n" + string.Join("\n", stale));
    }
}
