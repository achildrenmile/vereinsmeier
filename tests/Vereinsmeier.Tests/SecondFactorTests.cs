using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Tests;

/// <summary>Auth:SecondFactor with really signed tokens: who is refused, reported or not affected. No database is needed.</summary>
public sealed class SecondFactorTests : IDisposable
{
    private const string Subject = "00000000-0000-0000-0000-000000000001";

    private static readonly Dictionary<string, string[]> PrivilegedPolicies = new()
    {
        [Policies.Praesidium] = ["praesident", "vizepraesident"],
        [Policies.Finance] = ["praesident", "vizepraesident", "kassier"],
        [Policies.FinanceRead] = ["praesident", "vizepraesident", "kassier", "rechnungspruefer"],
        [Policies.Audit] = ["rechnungspruefer"],
        [PrivacyEndpoints.BreachPolicy] = ["praesident", "vizepraesident", "kassier"],
    };

    private readonly TestIdentityProvider provider = new();
    private readonly List<IDisposable> started = [];

    public void Dispose()
    {
        foreach (var d in Enumerable.Reverse(started)) d.Dispose();
        provider.Dispose();
    }

    /// <summary>One endpoint per policy below /test/. They answer without a database.</summary>
    private sealed class PolicyEndpoints : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => builder =>
        {
            builder.Use((c, run) =>
            {
                if (c.Request.Path.StartsWithSegments("/test", out var policy))
                    c.SetEndpoint(new RouteEndpoint(x => x.Response.WriteAsync("reached"), RoutePatternFactory.Parse("/test/{policy}"), 0,
                        new EndpointMetadataCollection(policy == "/signed-in" ? new AuthorizeAttribute() : new AuthorizeAttribute(policy.Value![1..])), "test"));
                return run(c);
            });
            next(builder);
        };
    }

    /// <summary>The term of an auditor is in the database and has its own tests.</summary>
    private sealed class AnyTerm : AuthorizationHandler<AuditorTermRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, AuditorTermRequirement requirement)
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Lines : ILoggerProvider, ILogger
    {
        private readonly List<string> lines = [];
        public List<string> Missing { get { lock (lines) return lines.Where(l => l.Contains("Second factor missing")).ToList(); } }
        public List<string> All { get { lock (lines) return [.. lines]; } }
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (lines) lines.Add($"{logLevel}: {formatter(state, exception)}");
        }
        public void Dispose() { }
    }

    private (HttpClient Http, Lines Log, Clock Clock) Start(params (string Key, string Value)[] settings)
    {
        var (log, clock) = (new Lines(), new Clock());
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            provider.Configure(b);
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            b.ConfigureLogging(l => l.AddProvider(log));
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IStartupFilter, PolicyEndpoints>();
                s.AddSingleton<TimeProvider>(clock);
                s.Remove(s.Single(d => d.ImplementationType == typeof(AuditorTermHandler)));
                s.AddSingleton<IAuthorizationHandler, AnyTerm>();
            });
        });
        started.Add(app);
        var http = app.CreateClient();
        started.Add(http);
        return (http, log, clock);
    }

    /// <param name="change">What differs from a token of the web app, e.g. the claims that tell how the person signed in.</param>
    private HttpRequestMessage Request(string policy, string role, string? acr, Action<Dictionary<string, object>>? change = null)
    {
        var claims = TestIdentityProvider.Claims();
        claims["realm_access"] = new { roles = new[] { role, "offline_access" } };
        if (acr is not null) claims["acr"] = acr;
        change?.Invoke(claims);
        var r = new HttpRequestMessage(HttpMethod.Get, "/test/" + policy);
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TestIdentityProvider.Sign(claims, provider.Key));
        return r;
    }

    private async Task<HttpStatusCode> StatusAsync(HttpClient http, string policy, string role, string? acr, Action<Dictionary<string, object>>? change = null)
    {
        using var res = await http.SendAsync(Request(policy, role, acr, change));
        return res.StatusCode;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Off")]
    [InlineData("Report")]
    public async Task Off_and_Report_refuse_nobody(string? mode)
    {
        var (http, log, _) = Start(mode is null ? [] : [("Auth:SecondFactor", mode)]);
        foreach (var (policy, roles) in PrivilegedPolicies)
            foreach (var role in roles)
                foreach (var acr in new[] { null, "0", "1", "mfa" })
                    Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, policy, role, acr));
        Assert.Equal(mode == "Report", log.Missing.Count > 0);
    }

    [Fact]
    public async Task Enforce_lets_privileged_roles_in_only_with_the_second_factor()
    {
        var (http, _, _) = Start(("Auth:SecondFactor", "Enforce"));
        foreach (var (policy, roles) in PrivilegedPolicies)
            foreach (var role in roles)
            {
                Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, policy, role, "mfa"));
                // "1" after a password, "0" after a single sign-on, none without the scope "acr"; the number of the level is not its name.
                foreach (var acr in new[] { null, "0", "1", "2", "MFA", "" })
                {
                    using var res = await http.SendAsync(Request(policy, role, acr));
                    Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
                    var body = await res.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal("mfa_required", body.GetProperty("code").GetString());
                    Assert.Equal(MfaHandler.FailureMessage, body.GetProperty("error").GetString());
                }
            }
    }

    [Fact]
    public async Task Enforce_believes_only_the_level_not_other_claims()
    {
        var (http, _, _) = Start(("Auth:SecondFactor", "Enforce"));
        Task<HttpStatusCode> With(string name, object value) => StatusAsync(http, Policies.Praesidium, "praesident", null, c => c[name] = value);
        Assert.Equal(HttpStatusCode.Forbidden, await With("amr", new[] { "pwd", "otp" }));
        Assert.Equal(HttpStatusCode.Forbidden, await With("acr_values", "mfa"));
        Assert.Equal(HttpStatusCode.Forbidden, await With("realm_access", new { roles = new[] { "praesident", "mfa-pflicht" } }));
        // Password grant and service account: Keycloak gives both the level "1".
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(http, Policies.Praesidium, "praesident", "1", c => c["azp"] = "vereinsmeier-invitations"));
    }

    [Theory]
    [InlineData("Off")]
    [InlineData("Report")]
    [InlineData("Enforce")]
    public async Task Members_and_open_pages_are_not_affected(string mode)
    {
        var (http, log, _) = Start(("Auth:SecondFactor", mode));
        foreach (var role in new[] { "mitglied", "praesident", "kassier" })
            Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, "signed-in", role, "1"));
        // Without the role it is an ordinary refusal: a new login would not help.
        foreach (var (policy, role) in new[] { (Policies.Praesidium, "mitglied"), (Policies.Praesidium, "kassier"), (Policies.Finance, "rechnungspruefer"), (Policies.Audit, "praesident"), (Policies.Praesidium, "admin") })
        {
            using var res = await http.SendAsync(Request(policy, role, "1"));
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.DoesNotContain("mfa_required", await res.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/test/" + Policies.Praesidium)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/healthz")).StatusCode);
        Assert.Empty(log.Missing);
    }

    [Fact]
    public async Task The_log_gets_one_line_per_account_and_hour_without_personal_data()
    {
        var (http, log, clock) = Start(("Auth:SecondFactor", "Report"));
        void Person(Dictionary<string, object> c) => (c["email"], c["name"]) = ("paula@example.org", "Paula Muster");
        for (var i = 0; i < 5; i++) await StatusAsync(http, Policies.Praesidium, "praesident", "1", Person);
        await StatusAsync(http, Policies.Praesidium, "praesident", "mfa", Person);
        Assert.Contains("1 privileged request(s)", Assert.Single(log.Missing));

        await StatusAsync(http, Policies.Finance, "kassier", "0", c => c["sub"] = "00000000-0000-0000-0000-000000000002");
        Assert.Equal(2, log.Missing.Count);

        clock.Now += TimeSpan.FromMinutes(61);
        await StatusAsync(http, Policies.Praesidium, "praesident", "1", Person);
        Assert.Equal(3, log.Missing.Count);
        Assert.Contains("5 privileged request(s)", log.Missing[2]);

        Assert.All(log.Missing, l => Assert.StartsWith("Warning:", l));
        Assert.Contains($"account {Subject}, client vereinsmeier-web, acr 1", log.Missing[0]);
        foreach (var personal in new[] { "paula", "Muster", "@" })
            Assert.DoesNotContain(log.Missing, l => l.Contains(personal, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The old setting keeps its meaning where it works today; the new one always wins, so it is also the way out.</summary>
    [Fact]
    public async Task RequireMfa_still_works_and_gives_way_to_the_new_setting()
    {
        static void Otp(Dictionary<string, object> c) => c["amr"] = new[] { "pwd", "otp" };
        var (http, log, _) = Start(("Auth:RequireMfa", "true"));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, Policies.Praesidium, "praesident", "1", Otp));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, Policies.Praesidium, "praesident", "mfa"));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(http, Policies.Praesidium, "praesident", "1"));
        Assert.Contains(log.All, l => l.StartsWith("Warning: Auth:RequireMfa is deprecated"));

        foreach (var mode in new[] { "Off", "Report" })
            Assert.Equal(HttpStatusCode.OK, await StatusAsync(Start(("Auth:RequireMfa", "true"), ("Auth:SecondFactor", mode)).Http, Policies.Praesidium, "praesident", "1"));
        Assert.Equal(HttpStatusCode.Forbidden,
            await StatusAsync(Start(("Auth:RequireMfa", "true"), ("Auth:SecondFactor", "Enforce")).Http, Policies.Praesidium, "praesident", "1", Otp));
    }

    private static SecondFactorSettings Settings(string? value, string? legacy = null) => SecondFactorSettings.From(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:SecondFactor"] = value, ["Auth:RequireMfa"] = legacy }).Build());

    [Fact]
    public void Settings_are_read_without_guessing()
    {
        Assert.Equal(new(SecondFactorMode.Off), Settings(null));
        Assert.Equal(new(SecondFactorMode.Off), Settings(" ", "false"));
        Assert.Equal(new(SecondFactorMode.Report), Settings("report"));
        Assert.Equal(new(SecondFactorMode.Enforce), Settings(" ENFORCE "));
        Assert.Equal(new(SecondFactorMode.Enforce, Legacy: true), Settings(null, "true"));
        foreach (var wrong in new[] { "enforced", "true", "2", "on" })
            Assert.Contains("Off, Report, Enforce", Assert.Throws<InvalidOperationException>(() => Settings(wrong)).Message);
    }

    private sealed class Environment(string name) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "vereinsmeier";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    /// <summary>A switched-off check is easy to forget after the rollout; outside development the start says so as a warning.</summary>
    [Theory]
    [InlineData(null, "Production", "Warning: Second factor check of the API: Off")]
    [InlineData(null, "Development", "Information: Second factor check of the API: Off")]
    [InlineData("Report", "Production", "Information: Second factor check of the API: Report")]
    [InlineData("Enforce", "Production", "Information: Second factor check of the API: Enforce")]
    public async Task The_start_names_the_check_and_warns_if_it_is_off(string? mode, string environment, string line)
    {
        var log = new Lines();
        using var factory = LoggerFactory.Create(b => b.AddProvider(log));
        await new SecondFactorStartup(Settings(mode), new Environment(environment), factory.CreateLogger<SecondFactorStartup>()).StartAsync(default);
        Assert.StartsWith(line, Assert.Single(log.All));
    }

    /// <summary>A new policy for a privileged role must not forget the second factor.</summary>
    [Fact]
    public async Task Every_endpoint_for_privileged_roles_asks_for_the_second_factor()
    {
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(provider.Configure);
        var policies = app.Services.GetRequiredService<IAuthorizationPolicyProvider>();
        var endpoints = app.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToList();
        var (checks, wrong) = (0, new List<string>());
        foreach (var e in endpoints)
        {
            var policy = await AuthorizationPolicy.CombineAsync(policies, e.Metadata.GetOrderedMetadata<IAuthorizeData>(), e.Metadata.GetOrderedMetadata<AuthorizationPolicy>());
            if (policy is null || !policy.Requirements.OfType<RolesAuthorizationRequirement>().SelectMany(r => r.AllowedRoles).Intersect(MfaRequirement.PrivilegedRoles).Any()) continue;
            checks++;
            if (!policy.Requirements.OfType<MfaRequirement>().Any()) wrong.Add(e.DisplayName ?? e.RoutePattern.RawText!);
        }
        Assert.Empty(wrong);
        var privileged = EndpointAccessTable.Rules.Count(r => !r.Access.Roles.Contains("mitglied"));
        Assert.Equal(privileged, checks);
    }
}
