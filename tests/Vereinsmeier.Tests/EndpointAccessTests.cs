using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;
using Vereinsmeier.Api.Tasks;

namespace Vereinsmeier.Tests;

/// <summary>An endpoint as the app registered it.</summary>
public sealed record RegisteredEndpoint(string Route, string Method, bool HasRule, bool AllowsAnonymous)
{
    public static List<RegisteredEndpoint> AllOf(IServiceProvider services) =>
        services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().SelectMany(From).Distinct().ToList();

    public static IEnumerable<RegisteredEndpoint> From(RouteEndpoint e) =>
        (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } methods ? methods : ["ANY"]).Select(method => new RegisteredEndpoint(
            RouteOf(e), method, e.Metadata.GetMetadata<IAuthorizeData>() is not null || e.Metadata.GetMetadata<AuthorizationPolicy>() is not null,
            e.Metadata.GetMetadata<IAllowAnonymous>() is not null));

    /// <summary>"/api/members/" and "/api/members" are the same route.</summary>
    public static string RouteOf(RouteEndpoint e) => "/" + e.RoutePattern.RawText!.Trim('/');
}

/// <summary>UC-S-03: the table of endpoints is complete and every endpoint has an access rule.</summary>
public class EndpointAccessTableTests
{
    private const string File = "tests/Vereinsmeier.Tests/EndpointAccessTable.cs";

    private static List<string> Problems(IReadOnlyList<RegisteredEndpoint> app, IReadOnlyList<EndpointRule> table)
    {
        var problems = new List<string>();
        foreach (var e in app)
        {
            var rule = table.FirstOrDefault(r => (r.Route, r.Method) == (e.Route, e.Method));
            if (rule is null)
                problems.Add($"{e.Method} {e.Route} is missing in {File}. Add the line: new(\"{e.Route}\", \"{e.Method}\", <who may call it>),");
            if (!e.HasRule && !e.AllowsAnonymous && rule?.Access.AllowsAnonymous != true)
                problems.Add($"{e.Method} {e.Route} has no authorization rule. Add RequireAuthorization(...) to the endpoint, or AllowAnonymous() and Public in the table if everybody may call it.");
            if (e.AllowsAnonymous && rule is { Access.AllowsAnonymous: false })
                problems.Add($"{e.Method} {e.Route} allows anonymous calls, but the table says {rule.Access}.");
        }
        problems.AddRange(table.Where(r => !app.Any(e => (e.Route, e.Method) == (r.Route, r.Method)))
            .Select(r => $"{r.Method} {r.Route} is in {File}, but the app has no such endpoint. Remove or correct the line."));
        problems.AddRange(table.GroupBy(r => (r.Route, r.Method)).Where(g => g.Count() > 1).Select(g => $"{g.Key.Method} {g.Key.Route} is in {File} more than once."));
        for (var i = 1; i < table.Count; i++)
            if (Order(table[i - 1], table[i]) > 0)
                problems.Add($"{table[i].Method} {table[i].Route} has to stand before {table[i - 1].Method} {table[i - 1].Route} in {File} (sorted by route, then method).");
        return problems;
    }

    private static int Order(EndpointRule a, EndpointRule b) =>
        string.CompareOrdinal(a.Route, b.Route) is var byRoute and not 0 ? byRoute : string.CompareOrdinal(a.Method, b.Method);

    [Fact]
    public async Task Every_endpoint_is_in_the_table_and_has_an_access_rule()
    {
        // Reads the route table only. The settings for development would connect to a local database and migrate it.
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("VM_ROLE", "api");
            b.UseSetting("Db:MigrateOnStart", "false");
            b.UseSetting("ConnectionStrings:Db", "Host=database.invalid");
        });
        var problems = Problems(RegisteredEndpoint.AllOf(app.Services), EndpointAccessTable.Rules);
        Assert.True(problems.Count == 0, $"{problems.Count} problem(s) with the access rules:\n" + string.Join("\n", problems));
    }

    [Fact]
    public void The_comparison_names_every_kind_of_problem()
    {
        RegisteredEndpoint Protected(string route) => new(route, "GET", HasRule: true, AllowsAnonymous: false);
        EndpointRule Rule(string route, Access access) => new(route, "GET", access);
        string One(RegisteredEndpoint[] app, params EndpointRule[] table) => Assert.Single(Problems(app, table));

        Assert.Empty(Problems([Protected("/a"), new("/b", "GET", false, true)], [Rule("/a", Access.Finance), Rule("/b", Access.Public)]));
        Assert.Contains("GET /a is missing", One([Protected("/a")]));
        Assert.Contains("no such endpoint", One([], Rule("/a", Access.Finance)));
        Assert.Contains("no such endpoint", One([Protected("/a")], Rule("/a", Access.Finance), new("/a", "POST", Access.Finance)));
        Assert.Contains("GET /a has no authorization rule", One([new("/a", "GET", false, false)], Rule("/a", Access.Finance)));
        Assert.Contains("allows anonymous calls", One([new("/a", "GET", true, true)], Rule("/a", Access.Finance)));
        Assert.Contains("more than once", One([Protected("/a")], Rule("/a", Access.Finance), Rule("/a", Access.Praesidium)));
        Assert.Contains("GET /a has to stand before GET /b", One([Protected("/a"), Protected("/b")], Rule("/b", Access.Finance), Rule("/a", Access.Finance)));
        // Forgotten completely: both the missing line and the missing rule are named.
        Assert.Equal(2, Problems([new("/a", "GET", false, false)], []).Count);
    }
}

/// <summary>UC-S-03: every endpoint, called once with every role and without login. All persons are invented.</summary>
[Trait("Category", "Integration")]
public partial class EndpointAccessTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    /// <summary>Fiscal year the auditor audits; the app's clock stands in December 2026.</summary>
    private const int Year = 2026;
    private const string EndpointHeader = "X-Test-Endpoint";

    private sealed record Records(Guid Finding, Guid EarlierFinding, Guid Receipt, Guid LaterReceipt);

    /// <summary>Writes the endpoint that answered into a header, so that a call that ended somewhere else is noticed.</summary>
    private sealed class EndpointHeaderFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, run) =>
            {
                http.Response.OnStarting(() =>
                {
                    // The exception handler takes the endpoint out of the context and keeps it in its feature.
                    if ((http.GetEndpoint() ?? http.Features.Get<IExceptionHandlerFeature>()?.Endpoint) is RouteEndpoint e)
                        http.Response.Headers[EndpointHeader] = RegisteredEndpoint.RouteOf(e);
                    return Task.CompletedTask;
                });
                await run(http);
            });
            next(app);
        };
    }

    private WebApplicationFactory<Program> App(OnboardingApp app) => app.WithWebHostBuilder(b =>
    {
        foreach (var limit in new[] { "PerMinute", "ApplicationsPerHour", "ConfirmationsPerHour" }) b.UseSetting("RateLimit:" + limit, "1000000");
        b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, EndpointHeaderFilter>());
    });

    private static string Linked(string role) => "linked-" + role;

    /// <summary>One member with a confirmed account per role, and a term for the one of the auditor.</summary>
    private static async Task<Records> SeedAsync(WebApplicationFactory<Program> app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
        var number = 1;
        foreach (var role in Access.AllRoles)
        {
            var m = OnboardingApp.Member(number, "Test" + number++, "Muster", role + "@example.org");
            db.Members.Add(m);
            db.AccountLinks.Add(new AccountLink { Subject = Linked(role), Username = Linked(role), Email = m.Email, MemberId = m.Id, Status = LinkStatus.Confirmed });
            if (role == "rechnungspruefer")
                db.AuditorTerms.Add(new AuditorTerm
                {
                    MemberId = m.Id, RecordedLater = true, AppointedOn = new(Year, 1, 10), StartsOn = new(Year, 1, 10), PlannedEnd = new(Year + 1, 1, 10),
                    FirstFiscalYear = Year, LastFiscalYear = Year,
                });
        }
        AuditFinding Finding(int year) => new() { Year = year, Text = $"Befund {year}", CreatedBy = "x" };
        Receipt Receipt(string name) => new() { OriginalFileName = name, ContentType = "application/pdf", StorageKey = "missing/" + name, Sha256 = name };
        var account = new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningDate = new(Year - 1, 1, 1) };
        CashEntry Entry(int year, Receipt r) => new() { AccountId = account.Id, Date = new(year, 5, 1), Amount = -1, Category = "Material", Text = $"Einkauf {year}", ReceiptId = r.Id, CreatedBy = "x" };
        var (finding, earlier) = (Finding(Year), Finding(Year - 1));
        var (receipt, later) = (Receipt("a.pdf"), Receipt("b.pdf"));
        db.AddRange(finding, earlier, receipt, later, account);
        db.AddRange(Entry(Year, receipt), Entry(Year + 1, later));
        await db.SaveChangesAsync();
        return new(finding.Id, earlier.Id, receipt.Id, later.Id);
    }

    /// <summary>A URL that matches the route. Only the records that decide about the access of auditors have to exist.</summary>
    private static string Url(string route, Records records, int year = Year)
    {
        var id = route.StartsWith("/api/audit/findings/") ? records.Finding : route.StartsWith("/api/audit/receipts/") ? records.Receipt : Guid.NewGuid();
        return Placeholder().Replace(route, p => p.Groups["constraint"].Value switch
        {
            "guid" => p.Groups["name"].Value == "id" ? id.ToString() : Guid.NewGuid().ToString(),
            "int" => p.Groups["name"].Value == "year" ? year.ToString() : "1",
            _ => "x",
        }) + "?year=" + year;
    }

    [GeneratedRegex(@"\{(?<name>\w+)(:(?<constraint>\w+))?\}")]
    private static partial Regex Placeholder();

    /// <summary>Without a body: the access is decided before the input is read, so an allowed call ends with 400 or 422.</summary>
    private static async Task<(HttpStatusCode Status, string? Endpoint)> CallAsync(HttpClient http, string method, string url, string? role, string? sub)
    {
        var r = new HttpRequestMessage(new(method), url);
        if (role is not null) r.Headers.Add("X-Test-Roles", role);
        if (sub is not null) r.Headers.Add("X-Test-Sub", sub);
        using var res = await http.SendAsync(r);
        return (res.StatusCode, res.Headers.TryGetValues(EndpointHeader, out var e) ? e.Single() : null);
    }

    /// <summary>Null if the answer fits, else the sentence for the failure message.</summary>
    private static string? Check(EndpointRule rule, string who, bool allowed, HttpStatusCode refusal, (HttpStatusCode Status, string? Endpoint) answer)
    {
        var what = $"{rule.Method} {rule.Route} ({rule.Access}) {who}: ";
        if (answer.Endpoint != rule.Route) return what + $"answered by {answer.Endpoint ?? "no endpoint"} with {(int)answer.Status}; the test needs another URL";
        if (!allowed) return answer.Status == refusal ? null : what + $"must be refused with {(int)refusal}, got {(int)answer.Status}";
        return answer.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? what + $"must be allowed, got {(int)answer.Status}"
            : (int)answer.Status is 429 or >= 500 ? what + $"unexpected {(int)answer.Status}" : null;
    }

    private static void AssertNone(IEnumerable<string?> problems)
    {
        var list = problems.OfType<string>().ToList();
        Assert.True(list.Count == 0, $"{list.Count} call(s) do not follow the table:\n" + string.Join("\n", list));
    }

    [Fact]
    public async Task Every_role_gets_exactly_what_the_table_says()
    {
        await using var app = new OnboardingApp(pg);
        await using var f = App(app);
        var http = f.CreateClient();
        var records = await SeedAsync(f);
        var problems = new List<string?>();
        foreach (var rule in EndpointAccessTable.Rules)
        {
            var url = Url(rule.Route, records);
            problems.Add(Check(rule, "without login", rule.Access.AllowsAnonymous, HttpStatusCode.Unauthorized, await CallAsync(http, rule.Method, url, null, null)));
            foreach (var role in Access.AllRoles)
                problems.Add(Check(rule, role, rule.Access.Roles.Contains(role), HttpStatusCode.Forbidden, await CallAsync(http, rule.Method, url, role, Linked(role))));
        }
        AssertNone(problems);
    }

    /// <summary>UC-M-06, UC-K-05: these roles alone open nothing.</summary>
    [Fact]
    public async Task Without_a_link_or_a_term_nothing_is_open()
    {
        await using var app = new OnboardingApp(pg);
        await using var f = App(app);
        var http = f.CreateClient();
        var records = await SeedAsync(f);
        var problems = new List<string?>();
        foreach (var rule in EndpointAccessTable.Rules)
        {
            var roles = rule.Access == Access.LinkedMember ? Access.AllRoles : rule.Access == Access.FinanceAndAuditors || rule.Access == Access.AuditorsOnly ? ["rechnungspruefer"] : [];
            foreach (var role in roles)
                problems.Add(Check(rule, role + " without link or term", false, HttpStatusCode.Forbidden, await CallAsync(http, rule.Method, Url(rule.Route, records), role, "stranger")));
        }
        Assert.NotEmpty(problems);
        AssertNone(problems);
    }

    /// <summary>UC-K-05, ADR 0009: later years are closed, earlier ones can be read; findings and report only within the term.</summary>
    [Fact]
    public async Task Auditors_stay_within_the_fiscal_years_of_their_term()
    {
        await using var app = new OnboardingApp(pg);
        await using var f = App(app);
        var http = f.CreateClient();
        var records = await SeedAsync(f);
        const string role = "rechnungspruefer";
        var problems = new List<string?>();
        foreach (var rule in EndpointAccessTable.Rules.Where(r => r.Access == Access.FinanceAndAuditors || r.Access == Access.AuditorsOnly))
        {
            // These two belong to no year; the list of accounts leaves out later ones (AuditorTests).
            if (rule.Route is "/api/audit/verify" or "/api/cash/accounts") continue;
            var byRecord = rule.Route.Contains("{id:guid}");
            var read = rule.Access == Access.FinanceAndAuditors;
            if (!byRecord)
                problems.Add(Check(rule, "auditor, later year", false, HttpStatusCode.Forbidden, await CallAsync(http, rule.Method, Url(rule.Route, records, Year + 1), role, Linked(role))));
            var earlier = Url(rule.Route, records with { Finding = records.EarlierFinding }, Year - 1);
            problems.Add(Check(rule, "auditor, earlier year", read, HttpStatusCode.Forbidden, await CallAsync(http, rule.Method, earlier, role, Linked(role))));
        }
        var file = EndpointAccessTable.Rules.Single(r => r.Route == "/api/audit/receipts/{id:guid}/file");
        problems.Add(Check(file, "auditor, receipt of a later year", false, HttpStatusCode.Forbidden,
            await CallAsync(http, file.Method, Url(file.Route, records with { Receipt = records.LaterReceipt }), role, Linked(role))));
        AssertNone(problems);

        // The lists of a year hold nothing of another one.
        foreach (var (url, own, other) in new[]
        {
            ("/api/cash/entries?year=2026", "Einkauf 2026", "Einkauf 2027"), ("/api/audit/years/2026/receipts", "a.pdf", "b.pdf"), ("/api/audit/years/2026/findings", "Befund 2026", "Befund 2025"),
        })
        {
            var r = new HttpRequestMessage(HttpMethod.Get, url);
            r.Headers.Add("X-Test-Roles", role);
            r.Headers.Add("X-Test-Sub", Linked(role));
            var text = await (await http.SendAsync(r)).Content.ReadAsStringAsync();
            Assert.Contains(own, text);
            Assert.DoesNotContain(other, text);
        }
    }

    /// <summary>Several roles in one account add up. Only the audit itself stays closed to auditors who also run the finances (UC-K-05).</summary>
    [Theory]
    [InlineData("praesident", "kassier")]
    [InlineData("vizepraesident", "kassier")]
    [InlineData("rechnungspruefer", "kassier")]
    [InlineData("rechnungspruefer", "praesident")]
    public async Task Combined_roles_get_the_sum_of_their_rights(string first, string second)
    {
        await using var app = new OnboardingApp(pg);
        await using var f = App(app);
        var http = f.CreateClient();
        var records = await SeedAsync(f);
        var roles = $"{first},{second}";
        var problems = new List<string?>();
        foreach (var rule in EndpointAccessTable.Rules)
        {
            var allowed = rule.Access != Access.AuditorsOnly && (rule.Access.Roles.Contains(first) || rule.Access.Roles.Contains(second));
            problems.Add(Check(rule, roles, allowed, HttpStatusCode.Forbidden, await CallAsync(http, rule.Method, Url(rule.Route, records), roles, Linked(first))));
        }
        Assert.Equal(EndpointAccessTable.Rules.Count, problems.Count);
        AssertNone(problems);
    }

    /// <summary>A GET request may be repeated, prefetched or opened from a link, so it only reads.</summary>
    [Fact]
    public async Task Reading_changes_nothing()
    {
        var log = new SqlWriteLog();
        await using var app = new OnboardingApp(pg);
        await using var f = App(app).WithWebHostBuilder(b => b.ConfigureTestServices(s => s.ConfigureDbContext<VereinsDb>(o => o.AddInterceptors(log))));
        var http = f.CreateClient();
        var records = await SeedAsync(f);
        await using (var scope = f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            var member = await db.Members.FirstAsync();
            db.CircularResolutions.Add(new CircularResolution
            {
                Title = "Frist vorbei", Text = "Text", StartedAt = app.Clock.Now.AddDays(-5), Deadline = app.Clock.Now.AddDays(-1), StartedBy = "x",
                StartedByMemberId = member.Id, PraesidiumMemberIds = [member.Id], Status = CircularStatus.Open,
            });
            await db.SaveChangesAsync();
        }
        Assert.NotEmpty(log.Writes); // the log sees the records saved above
        log.Writes.Clear();
        var problems = new List<string?>();
        foreach (var rule in EndpointAccessTable.Rules.Where(r => r.Method == "GET"))
        {
            var role = rule.Access.Roles[0];
            problems.Add(Check(rule, role, true, default, await CallAsync(http, rule.Method, Url(rule.Route, records), role, Linked(role))));
            problems.AddRange(log.Take().Select(sql => $"GET {rule.Route} writes: {sql}"));
        }
        AssertNone(problems);
    }

    /// <summary>
    /// UC-M-06: the endpoints for the own data show nothing of another member, and the id of another member's record
    /// opens and changes nothing. New endpoints below /api/me are included by the table.
    /// </summary>
    [Fact]
    public async Task Own_data_endpoints_never_reach_the_records_of_another_member()
    {
        var log = new SqlWriteLog();
        await using var app = new OnboardingApp(pg);
        await using var f = App(app).WithWebHostBuilder(b => b.ConfigureTestServices(s => s.ConfigureDbContext<VereinsDb>(o => o.AddInterceptors(log))));
        var http = f.CreateClient();
        Guid claim, declaration, task;
        await using (var scope = f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            Member Linked(int number, string first)
            {
                var m = OnboardingApp.Member(number, first, "Muster", first.ToLowerInvariant() + "@example.org");
                db.Members.Add(m);
                db.AccountLinks.Add(new AccountLink { Subject = "u-" + first, Username = "u-" + first, Email = m.Email, MemberId = m.Id, Status = LinkStatus.Confirmed });
                return m;
            }
            var (anna, bert) = (Linked(1, "Anna"), Linked(2, "Berthold"));
            FeeClaim Claim(Member m, string reference) => new() { MemberId = m.Id, Year = Year, Category = "single", Amount = 30, DueDate = new(Year, 12, 31), Reference = reference };
            var bertClaim = Claim(bert, "MV-2026-BERT");
            var bertPhotos = new Declaration { MemberId = bert.Id, Kind = DeclarationKind.Photo, Text = "Fotos", TextVersion = "1", GivenAt = app.Clock.Now };
            var bertTask = new ClubTask { Title = "Aufgabe von Berthold", ResponsibleId = bert.Id, DueOn = new(Year, 12, 31), AssignedOn = new(Year, 12, 1) };
            db.AddRange(Claim(anna, "MV-2026-ANNA"), bertClaim, bertPhotos, bertTask);
            await db.SaveChangesAsync();
            (claim, declaration, task) = (bertClaim.Id, bertPhotos.Id, bertTask.Id);
        }
        log.Take();

        string IdFor(string route) => (route.Contains("/declarations/") ? declaration : route.Contains("/tasks/") ? task : claim).ToString();
        var own = EndpointAccessTable.Rules.Where(r => r.Route.StartsWith("/api/me") && (r.Access == Access.LinkedMember || r.Access == Access.SignedIn)).ToList();
        Assert.Contains(own, r => r.Route.Contains("{id:guid}") && r.Method == "POST");
        var problems = new List<string>();
        foreach (var rule in own)
        {
            var byRecord = rule.Route.Contains("{id:guid}");
            // Without an id an endpoint that changes something works on the own record only.
            if (rule.Method != "GET" && !byRecord) continue;
            var r = new HttpRequestMessage(new(rule.Method), Placeholder().Replace(rule.Route, _ => IdFor(rule.Route)));
            r.Headers.Add("X-Test-Roles", "mitglied");
            r.Headers.Add("X-Test-Sub", "u-Anna");
            if (rule.Method != "GET") r.Content = JsonContent.Create(new { revision = 1, text = "Erledigt" });
            using var res = await http.SendAsync(r);
            var what = $"{rule.Method} {rule.Route}";
            if (byRecord && (res.IsSuccessStatusCode || (int)res.StatusCode >= 500)) problems.Add($"{what} answers {(int)res.StatusCode} for a record of another member");
            if (!byRecord && !res.IsSuccessStatusCode) problems.Add($"{what} refuses the own data with {(int)res.StatusCode}");
            var text = await res.Content.ReadAsStringAsync();
            problems.AddRange(new[] { "Berthold", "berthold@example.org", "MV-2026-BERT" }.Where(text.Contains).Select(m => $"{what} shows {m}"));
            problems.AddRange(log.Take().Select(sql => $"{what} writes: {sql}"));
        }
        Assert.True(problems.Count == 0, $"{problems.Count} problem(s):\n" + string.Join("\n", problems));
    }
}
