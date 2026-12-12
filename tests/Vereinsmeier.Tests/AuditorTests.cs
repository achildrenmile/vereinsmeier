using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

public class AuditorRuleTests
{
    private static AuditorTerm Term(int start, int end, AuditorAppointment how = AuditorAppointment.Elected, string email = "a@example.org") => new()
    {
        Name = "A", Email = email, Appointment = how, AppointedOn = new(start, 3, 1), StartsOn = new(start, 3, 1), PlannedEnd = new(end, 3, 1),
        FirstFiscalYear = start, LastFiscalYear = end - 1,
    };

    [Fact]
    public void Provisional_selection_lasts_until_the_next_general_assembly()
    {
        var t = Term(2026, 2031, AuditorAppointment.Provisional);
        Assert.Equal(new DateOnly(2031, 3, 1), AuditorRules.LastDay(t, []));
        DateOnly[] assemblies = [new(2025, 5, 1), new(2028, 4, 10), new(2029, 4, 10)];
        Assert.Equal(new DateOnly(2028, 4, 10), AuditorRules.LastDay(t, assemblies));
        Assert.Equal(2027, AuditorRules.LastYear(t, assemblies));
        Assert.True(AuditorRules.InForce(t, new(2028, 4, 10), assemblies));
        Assert.False(AuditorRules.InForce(t, new(2028, 4, 11), assemblies));
        // An elected term is not ended by an assembly.
        Assert.Equal(new DateOnly(2031, 3, 1), AuditorRules.LastDay(Term(2026, 2031), assemblies));
    }

    [Fact]
    public void Consecutive_terms_count_elections_without_a_long_gap()
    {
        var (first, second, third) = (Term(2016, 2021), Term(2021, 2026), Term(2026, 2031));
        Assert.Equal(3, AuditorRules.ConsecutiveTerms(third, [first, second, third], []));
        Assert.Equal(1, AuditorRules.ConsecutiveTerms(third, [first, third, Term(2021, 2026, email: "b@example.org")], []));
        Assert.Equal(2, AuditorRules.ConsecutiveTerms(third, [first, Term(2021, 2026, AuditorAppointment.Provisional), third], []));
        Assert.Null(AuditorService.ChangeHint(2, 2));
        Assert.NotNull(AuditorService.ChangeHint(2, 2, endsSoon: true));
        Assert.NotNull(AuditorService.ChangeHint(3, 2));
        Assert.Null(AuditorService.ChangeHint(9, 0));
    }

    [Fact]
    public void Deadlines_follow_the_associations_act()
    {
        var d = AuditDeadlines.For(2026, null, null);
        Assert.Equal((new DateOnly(2027, 5, 31), new DateOnly(2027, 9, 30)), (d.StatementDue, d.AuditDue));
        Assert.False(d.StatementOverdue(new(2027, 5, 31)));
        Assert.True(d.StatementOverdue(new(2027, 6, 1)));
        d = AuditDeadlines.For(2026, new(2027, 2, 10), null);
        Assert.Equal(new DateOnly(2027, 6, 10), d.AuditDue);
        Assert.True(d.AuditOverdue(new(2027, 6, 11)));
        Assert.False(AuditDeadlines.For(2026, new(2027, 2, 10), new(2027, 3, 1)).AuditOverdue(new(2028, 1, 1)));
    }
}

/// <summary>UC-K-05 through the API. Today is 12 December 2026; all persons are invented.</summary>
[Trait("Category", "Integration")]
public class AuditorApiTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string Role = "rechnungspruefer";

    private static Task<Guid> ResolutionAsync(OnboardingApp app, ResolutionBody body, DateOnly? date = null, bool adopted = true) => app.InScopeAsync(async (_, db) =>
    {
        var r = new Resolution
        {
            Body = body, Date = date ?? new(2026, 12, 12), Title = "Rechnungsprüfung", Yes = 3, Number = await db.Resolutions.CountAsync() + 1,
            Outcome = adopted ? ResolutionOutcome.Adopted : ResolutionOutcome.Rejected,
        };
        db.Resolutions.Add(r);
        await db.SaveChangesAsync();
        return r.Id;
    });

    private static AuditorTermInput Input(Guid? resolution, Guid? member = null, string name = "Erika Extern", string email = "Erika@Example.org") => new(
        member, member is null ? name : null, member is null ? email : null, AuditorAppointment.Elected, resolution, false, null,
        new(2026, 12, 12), new(2031, 12, 12), 2026, 2030, ConfirmedIndependence: true);

    private static Task<HttpResponseMessage> PostAsync(OnboardingApp app, AuditorTermInput input) => app.SendAsync(HttpMethod.Post, "/api/auditors", "praesident", input);

    private static async Task<Guid> CreateAsync(OnboardingApp app, AuditorTermInput input)
    {
        var res = await PostAsync(app, input);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    /// <summary>Stores a term without the checks, e.g. one that lies in the past.</summary>
    private static Task<AuditorTerm> StoreAsync(OnboardingApp app, Action<AuditorTerm>? change = null) => app.InScopeAsync(async (_, db) =>
    {
        var t = new AuditorTerm
        {
            Name = "Erika Extern", Email = "erika@example.org", RecordedLater = true, AppointedOn = new(2026, 1, 10), StartsOn = new(2026, 1, 10), PlannedEnd = new(2031, 1, 10),
            FirstFiscalYear = 2025, LastFiscalYear = 2029, RecordedAt = app.Clock.Now,
        };
        change?.Invoke(t);
        db.AuditorTerms.Add(t);
        await db.SaveChangesAsync();
        return t;
    });

    private static async Task<Member> MemberAsync(OnboardingApp app, int number, string first, string? function = null, string? linkedSub = null)
    {
        var m = OnboardingApp.Member(number, first, "Musterfrau", first.ToLowerInvariant() + "@example.org");
        m.PraesidiumFunction = function;
        await app.InScopeAsync((_, db) =>
        {
            db.Members.Add(m);
            if (linkedSub is not null)
                db.AccountLinks.Add(new AccountLink { Subject = linkedSub, Username = linkedSub, Email = m.Email, MemberId = m.Id, Status = LinkStatus.Confirmed, RequestedAt = app.Clock.Now });
            return db.SaveChangesAsync();
        });
        return m;
    }

    private static Task<HttpResponseMessage> AsAuditorAsync(OnboardingApp app, HttpMethod method, string url, string? email = "erika@example.org", string? verified = "true",
        string? sub = null, string roles = Role, object? body = null)
    {
        var r = new HttpRequestMessage(method, url);
        r.Headers.Add("X-Test-Roles", roles);
        if (email is not null) r.Headers.Add("X-Test-Email", email);
        if (verified is not null) r.Headers.Add("X-Test-Email-Verified", verified);
        if (sub is not null) r.Headers.Add("X-Test-Sub", sub);
        if (body is not null) r.Content = JsonContent.Create(body);
        return app.CreateClient().SendAsync(r);
    }

    private static async Task<string> RefusalAsync(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("auditor_term", json.GetProperty("code").GetString());
        return json.GetProperty("error").GetString()!;
    }

    private static Task<JsonElement> OverviewAsync(OnboardingApp app) => app.JsonAsync(HttpMethod.Get, "/api/auditors", "praesident");

    private static string Text(JsonElement list) => string.Join("\n", list.EnumerateArray().Select(x => x.GetString()));

    [Fact]
    public async Task Election_needs_an_adopted_resolution_of_the_right_body_and_real_dates()
    {
        await using var app = new OnboardingApp(pg);
        var assembly = await ResolutionAsync(app, ResolutionBody.GeneralAssembly);
        var praesidium = await ResolutionAsync(app, ResolutionBody.Praesidium);
        var ok = Input(assembly);

        Assert.Contains("Generalversammlung", await OnboardingApp.ErrorAsync(await PostAsync(app, ok with { ResolutionId = praesidium })));
        Assert.Contains("Generalversammlung", await OnboardingApp.ErrorAsync(await PostAsync(app, ok with { ResolutionId = await ResolutionAsync(app, ResolutionBody.GeneralAssembly, adopted: false) })));
        Assert.Contains("Beschluss", await OnboardingApp.ErrorAsync(await PostAsync(app, ok with { ResolutionId = null })));
        Assert.Contains("Präsidiumsbeschluss", await OnboardingApp.ErrorAsync(await PostAsync(app, ok with { Appointment = AuditorAppointment.Provisional })));
        Assert.Contains("vor der Bestellung", await OnboardingApp.ErrorAsync(await PostAsync(app, ok with { StartsOn = new(2026, 12, 1) })));
        Assert.Contains("frühestens 2025", await OnboardingApp.ErrorAsync(await PostAsync(app, ok with { FirstFiscalYear = 2024 })));
        Assert.Contains("spätestens 2031", await OnboardingApp.ErrorAsync(await PostAsync(app, ok with { LastFiscalYear = 2032 })));
        Assert.Contains("Unabhängigkeit", await OnboardingApp.ErrorAsync(await PostAsync(app, ok with { ConfirmedIndependence = false })));
        Assert.Contains("E-Mail", await OnboardingApp.ErrorAsync(await PostAsync(app, ok with { Email = "keine" })));
        // Longer than the statutes allow: a hint that has to be confirmed.
        Assert.Contains("länger", await OnboardingApp.ErrorAsync(await PostAsync(app, ok with { PlannedEnd = new(2033, 1, 1) })));
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Post, "/api/auditors", "kassier", ok)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/auditors", Role)).StatusCode);

        var id = await CreateAsync(app, ok);
        Assert.Contains("bereits eine Funktionsperiode", await OnboardingApp.ErrorAsync(await PostAsync(app, ok)));
        await CreateAsync(app, Input(praesidium, name: "Pia Provisorisch", email: "pia@example.org") with { Appointment = AuditorAppointment.Provisional });

        await app.InScopeAsync(async (_, db) =>
        {
            var t = await db.AuditorTerms.SingleAsync(x => x.Id == id);
            Assert.Equal((AuditorAppointment.Elected, new DateOnly(2026, 12, 12), assembly, false, "erika@example.org"), (t.Appointment, t.AppointedOn, t.ResolutionId!.Value, t.RecordedLater, t.Email));
            var log = await db.AuditEntries.SingleAsync(a => a.EntityId == id);
            Assert.DoesNotContain("Erika", log.Changes);
            Assert.DoesNotContain("example.org", log.Changes);
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }

    [Fact]
    public async Task Election_from_before_the_register_is_recorded_with_its_real_date_and_marked()
    {
        await using var app = new OnboardingApp(pg);
        await ResolutionAsync(app, ResolutionBody.Praesidium, new(2026, 11, 1));
        var old = Input(null) with { RecordedLater = true, AppointedOn = new(2024, 3, 5), StartsOn = new(2024, 3, 5), PlannedEnd = new(2029, 3, 5), FirstFiscalYear = 2024, LastFiscalYear = 2028 };
        Assert.Contains("Beschlussregister", await OnboardingApp.ErrorAsync(await PostAsync(app, old with { AppointedOn = new(2026, 11, 2), StartsOn = new(2026, 11, 2) })));
        Assert.Contains("Zukunft", await OnboardingApp.ErrorAsync(await PostAsync(app, old with { AppointedOn = new(2027, 1, 1), StartsOn = new(2027, 1, 1) })));
        Assert.Contains("Datum", await OnboardingApp.ErrorAsync(await PostAsync(app, old with { AppointedOn = null })));
        await CreateAsync(app, old);
        var term = (await OverviewAsync(app)).GetProperty("terms")[0];
        Assert.True(term.GetProperty("recordedLater").GetBoolean());
        Assert.Equal("2024-03-05", term.GetProperty("appointedOn").GetString());
    }

    [Fact]
    public async Task Praesidium_and_Kassier_are_refused_and_traces_are_shown()
    {
        var keycloak = new FakeKeycloak();
        await using var app = new OnboardingApp(pg, keycloak);
        var resolution = await ResolutionAsync(app, ResolutionBody.GeneralAssembly);
        var function = await MemberAsync(app, 2, "Paula", "Schriftführerin");
        Assert.Contains("Schriftführerin", await OnboardingApp.ErrorAsync(await PostAsync(app, Input(resolution, function.Id) with { ConfirmWarnings = true })));
        Assert.Contains("Präsidiumsmitglied", await OnboardingApp.ErrorAsync(await PostAsync(app, Input(resolution, email: "paula@example.org") with { ConfirmWarnings = true })));

        // The role in the identity provider counts as well, also for an external person.
        var kassier = new FakeKeycloak.User { Username = "extern", Email = "erika@example.org" };
        kassier.Roles.Add("kassier");
        keycloak.Users.Add(kassier);
        Assert.Contains("Kassier-Rolle", await OnboardingApp.ErrorAsync(await PostAsync(app, Input(resolution))));
        kassier.Roles.Clear();
        Assert.True((await app.JsonAsync(HttpMethod.Post, "/api/auditors/check", "praesident", Input(resolution))).GetProperty("rolesChecked").GetBoolean());
        keycloak.Down = true;
        var unknown = await app.JsonAsync(HttpMethod.Post, "/api/auditors/check", "praesident", Input(resolution));
        Assert.False(unknown.GetProperty("rolesChecked").GetBoolean());
        Assert.Empty(unknown.GetProperty("errors").EnumerateArray());

        // A function given up in the year to be audited is a warning, not a block.
        await app.InScopeAsync(async (_, db) =>
        {
            (await db.Members.SingleAsync(m => m.Id == function.Id)).PraesidiumFunction = null;
            await db.SaveChangesAsync();
        });
        Assert.Contains("Schriftführerin", await OnboardingApp.ErrorAsync(await PostAsync(app, Input(resolution, function.Id))));
        await CreateAsync(app, Input(resolution, function.Id) with { ConfirmWarnings = true });
    }

    [Fact]
    public async Task Auditor_sees_only_years_up_to_the_end_of_the_term_and_writes_only_within_it()
    {
        await using var app = new OnboardingApp(pg);
        await StoreAsync(app, t => (t.PlannedEnd, t.LastFiscalYear) = (new(2026, 6, 30), 2025)); // ended in June
        foreach (var year in new[] { 2024, 2025 })
            Assert.Equal(HttpStatusCode.OK, (await AsAuditorAsync(app, HttpMethod.Get, $"/api/cash/years/{year}/report")).StatusCode);
        Assert.Contains("bis 2025", await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, "/api/cash/years/2026/report")));
        Assert.Equal(HttpStatusCode.OK, (await AsAuditorAsync(app, HttpMethod.Get, "/api/cash/entries?year=2025")).StatusCode);
        foreach (var query in new[] { "?year=2026", "?year=2025&year=2026", "" })
            await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, "/api/cash/entries" + query));

        Assert.Equal(HttpStatusCode.OK, (await AsAuditorAsync(app, HttpMethod.Post, "/api/audit/years/2025/findings", body: new { text = "Beleg fehlt." })).StatusCode);
        await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Post, "/api/audit/years/2024/findings", body: new { text = "Beleg fehlt." }));
        // The overview says so before somebody fills in a form.
        async Task<string?> RefusedAsync(int year, string roles = Role) =>
            (await (await AsAuditorAsync(app, HttpMethod.Get, $"/api/audit/years/{year}/overview", roles: roles)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("writeRefusal").GetString();
        Assert.Null(await RefusedAsync(2025));
        Assert.Contains("gehört nicht zu deiner Funktionsperiode", await RefusedAsync(2024));
        Assert.Contains("unabhängig", await RefusedAsync(2025, Role + ",kassier"));
        Assert.Null(await RefusedAsync(2024, "kassier"));
        // Not together with a finance role, which itself keeps its full view.
        Assert.Contains("unabhängig", await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Post, "/api/audit/years/2025/findings", roles: Role + ",kassier", body: new { text = "x" })));
        Assert.Equal(HttpStatusCode.OK, (await AsAuditorAsync(app, HttpMethod.Get, "/api/cash/years/2026/report", roles: Role + ",kassier")).StatusCode);

        // Findings, receipts and accounts of a later year.
        var ids = await app.InScopeAsync(async (_, db) =>
        {
            var account = new CashAccount { Name = "Altes Konto", Kind = AccountKind.Bank, OpeningDate = new(2025, 1, 1) };
            var late = new CashAccount { Name = "Neues Konto", Kind = AccountKind.Bank, OpeningDate = new(2026, 7, 1) };
            var finding = new AuditFinding { Year = 2026, Text = "Später", CreatedAt = app.Clock.Now, CreatedBy = "x" };
            Receipt Receipt(string n) => new() { OriginalFileName = n, ContentType = "application/pdf", StorageKey = "missing/" + n, Sha256 = n };
            var (own, later) = (Receipt("a.pdf"), Receipt("b.pdf"));
            db.AddRange(account, late, finding, own, later);
            db.AddRange(
                new CashEntry { AccountId = account.Id, Date = new(2025, 5, 1), Amount = -1, Category = "Material", Text = "a", ReceiptId = own.Id, CreatedBy = "x" },
                new CashEntry { AccountId = account.Id, Date = new(2026, 5, 1), Amount = -1, Category = "Material", Text = "b", ReceiptId = later.Id, CreatedBy = "x" });
            await db.SaveChangesAsync();
            return (Finding: finding.Id, Own: own.Id, Later: later.Id);
        });
        await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Put, $"/api/audit/findings/{ids.Finding}", body: new { text = "x" }));
        await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, $"/api/audit/receipts/{ids.Later}/file"));
        Assert.Equal(HttpStatusCode.NotFound, (await AsAuditorAsync(app, HttpMethod.Get, $"/api/audit/receipts/{ids.Own}/file")).StatusCode); // allowed, file missing
        var accounts = await (await AsAuditorAsync(app, HttpMethod.Get, "/api/cash/accounts")).Content.ReadAsStringAsync();
        Assert.Contains("Altes Konto", accounts);
        Assert.DoesNotContain("Neues Konto", accounts);
        Assert.Contains("Neues Konto", await (await app.SendAsync(HttpMethod.Get, "/api/cash/accounts", "kassier")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Audit_log_check_is_open_to_finance_and_auditors_with_a_term_and_names_the_changed_entry()
    {
        await using var app = new OnboardingApp(pg);
        const string url = "/api/audit/verify";
        Assert.Equal(HttpStatusCode.Forbidden, (await AsAuditorAsync(app, HttpMethod.Get, url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, url, "mitglied")).StatusCode);
        await StoreAsync(app);
        async Task AssertResultAsync(long? expected)
        {
            foreach (var res in new[] { await AsAuditorAsync(app, HttpMethod.Get, url), await app.SendAsync(HttpMethod.Get, url, "praesident"), await app.SendAsync(HttpMethod.Get, url, "kassier") })
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                var broken = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("firstBroken");
                Assert.Equal(expected, broken.ValueKind == JsonValueKind.Null ? null : broken.GetInt64());
            }
        }
        await AssertResultAsync(null);
        var id = await app.InScopeAsync(async (_, db) =>
        {
            var first = await db.AuditEntries.MinAsync(a => a.Id);
            pg.AsOwner(db.Database.GetDbConnection().Database, $"UPDATE audit_entries SET actor = 'mallory' WHERE id = {first}");
            return first;
        });
        await AssertResultAsync(id);
    }

    /// <summary>Goes through the registered endpoints, so a new one cannot be forgotten.</summary>
    [Fact]
    public async Task Every_finance_endpoint_refuses_an_auditor_without_a_term_or_for_a_later_year()
    {
        await using var app = new OnboardingApp(pg);
        _ = app.CreateClient();
        var endpoints = app.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.Policy is Policies.FinanceRead or Policies.Audit))
            .Select(e => (Method: e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods[0], Path: "/" + e.RoutePattern.RawText!.TrimStart('/'),
                AnyTerm: e.Metadata.GetMetadata<FiscalYearSource>()?.From == FiscalYearFrom.AnyTerm)).ToList();
        Assert.True(endpoints.Count >= 18, $"only {endpoints.Count} endpoints found");
        string Url(string path) => path.Replace("{year:int}", "2030").Replace("{id:guid}", Guid.NewGuid().ToString()).Replace("{accountId:guid}", Guid.NewGuid().ToString())
            + (path.EndsWith("/entries") ? "?year=2030" : "");

        foreach (var e in endpoints)
            Assert.Equal(HttpStatusCode.Forbidden, (await AsAuditorAsync(app, new(e.Method), Url(e.Path))).StatusCode);
        await StoreAsync(app);
        foreach (var e in endpoints.Where(e => !e.AnyTerm))
            Assert.Equal(HttpStatusCode.Forbidden, (await AsAuditorAsync(app, new(e.Method), Url(e.Path))).StatusCode);
        Assert.Equal(["/api/audit/verify", "/api/cash/accounts"], endpoints.Where(e => e.AnyTerm).Select(e => e.Path).Order());
        // All other financial data is closed to the role itself.
        foreach (var url in new[] { "/api/receipts", "/api/fees/claims", "/api/fees/runs/notices" })
            Assert.Equal(HttpStatusCode.Forbidden, (await AsAuditorAsync(app, HttpMethod.Get, url)).StatusCode);
    }

    [Fact]
    public async Task Account_matches_by_confirmed_link_or_verified_address_only()
    {
        await using var app = new OnboardingApp(pg);
        const string url = "/api/cash/years/2026/report";
        Assert.Contains("keine Funktionsperiode", await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, url)));
        await StoreAsync(app);
        Assert.Equal(HttpStatusCode.OK, (await AsAuditorAsync(app, HttpMethod.Get, url, email: "ERIKA@example.org")).StatusCode);
        Assert.Contains("nicht bestätigt", await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, url, verified: "false")));
        Assert.Contains("nicht bestätigt", await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, url, verified: null)));

        // A member: the address alone does not match, the confirmed link does.
        var anna = await MemberAsync(app, 2, "Anna", linkedSub: "anna-sub");
        await StoreAsync(app, t => (t.MemberId, t.Name, t.Email) = (anna.Id, null, null));
        await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, url, email: "anna@example.org"));
        Assert.Equal(HttpStatusCode.OK, (await AsAuditorAsync(app, HttpMethod.Get, url, email: null, verified: null, sub: "anna-sub")).StatusCode);
        // Link not confirmed (any more).
        await app.InScopeAsync((_, db) => db.AccountLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.Status, LinkStatus.Pending)));
        await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, url, email: null, verified: null, sub: "anna-sub"));
        await app.InScopeAsync((_, db) => db.AccountLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.Status, LinkStatus.Confirmed)));

        // A function taken on later ends the independence: no access, not counted.
        Assert.Equal(2, (await OverviewAsync(app)).GetProperty("valid").GetInt32());
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == anna.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.PraesidiumFunction, "Kassier")));
        Assert.Contains("unabhängig", await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, url, email: null, verified: null, sub: "anna-sub")));
        Assert.Equal(1, (await OverviewAsync(app)).GetProperty("valid").GetInt32());

        // A term that has not started yet.
        await app.InScopeAsync((_, db) => db.AuditorTerms.ExecuteUpdateAsync(s => s.SetProperty(t => t.StartsOn, new DateOnly(2027, 1, 1))));
        Assert.Contains("noch nicht begonnen", await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, url)));
    }

    [Fact]
    public async Task Overview_warns_suggests_roles_and_keeps_the_old_term_after_a_re_election()
    {
        await using var app = new OnboardingApp(pg);
        var warnings = Text((await OverviewAsync(app)).GetProperty("warnings"));
        Assert.Contains("mindestens zwei", warnings);
        Assert.DoesNotContain("§ 21", warnings); // 2025 was not kept in the app
        var first = await StoreAsync(app, t => (t.AppointedOn, t.StartsOn, t.PlannedEnd, t.FirstFiscalYear, t.LastFiscalYear) = (new(2021, 12, 1), new(2021, 12, 1), new(2026, 12, 1), 2021, 2025));
        await StoreAsync(app, t => (t.Name, t.Email) = ("Max Extern", "max@example.org"));

        JsonElement Find(JsonElement o, Guid id) => o.GetProperty("terms").EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == id);
        var o = await OverviewAsync(app);
        Assert.Equal(1, o.GetProperty("valid").GetInt32());
        Assert.Equal(("Ended", "withdraw"), (Find(o, first.Id).GetProperty("state").GetString(), Find(o, first.Id).GetProperty("roleSuggestion").GetString()));

        var second = await CreateAsync(app, Input(await ResolutionAsync(app, ResolutionBody.GeneralAssembly)));
        o = await OverviewAsync(app);
        Assert.Equal(2, o.GetProperty("valid").GetInt32());
        Assert.DoesNotContain("mindestens zwei", Text(o.GetProperty("warnings")));
        Assert.Equal(3, o.GetProperty("terms").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, Find(o, first.Id).GetProperty("roleSuggestion").ValueKind);
        Assert.Equal("grant", Find(o, second).GetProperty("roleSuggestion").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(HttpMethod.Post, $"/api/auditors/{second}/role-granted", "praesident", sub: "paula")).StatusCode);
        Assert.Equal("paula", Find(await OverviewAsync(app), second).GetProperty("roleGrantedBy").GetString());

        // Drop-out: real day only; the year of the drop-out is not covered any more.
        Assert.Contains("Zukunft", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, $"/api/auditors/{second}/end", "praesident", new { endedOn = "2026-12-13" })));
        app.Clock.Now = app.Clock.Now.AddDays(39);
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(HttpMethod.Post, $"/api/auditors/{second}/end", "praesident", new { endedOn = "2027-01-20", note = "Umzug" })).StatusCode);
        o = await OverviewAsync(app);
        Assert.Equal((2, 2026), (o.GetProperty("valid").GetInt32(), Find(o, second).GetProperty("lastFiscalYear").GetInt32()));
        Assert.Equal("Current", Find(o, second).GetProperty("state").GetString()); // the last day itself
        app.Clock.Now = app.Clock.Now.AddDays(1);
        o = await OverviewAsync(app);
        Assert.Equal(1, o.GetProperty("valid").GetInt32());
        Assert.Equal("withdraw", Find(o, second).GetProperty("roleSuggestion").GetString());
        Assert.Equal(HttpStatusCode.OK, (await AsAuditorAsync(app, HttpMethod.Get, "/api/cash/years/2026/report")).StatusCode);
        await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, "/api/cash/years/2027/report"));
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(HttpMethod.Post, $"/api/auditors/{second}/role-withdrawn", "praesident")).StatusCode);
        Assert.Equal(JsonValueKind.Null, Find(await OverviewAsync(app), second).GetProperty("roleSuggestion").ValueKind);
    }

    [Fact]
    public async Task A_year_without_bookings_is_never_overdue()
    {
        await using var app = new OnboardingApp(pg);
        async Task AssertOverdueAsync(bool expected)
        {
            // 2025: statement due by 31 May 2026, long gone at the fixed time in December 2026.
            foreach (var o in new[] { await app.JsonAsync(HttpMethod.Get, "/api/audit/years/2025/overview", "kassier"), (await OverviewAsync(app)).GetProperty("lastYear") })
            {
                Assert.Equal((2025, "2026-05-31"), (o.GetProperty("year").GetInt32(), o.GetProperty("statementDue").GetString()));
                Assert.Equal((expected, expected), (o.GetProperty("statementOverdue").GetBoolean(), o.GetProperty("auditOverdue").GetBoolean()));
            }
        }
        Task BookAsync(DateOnly date) => app.InScopeAsync((_, db) =>
        {
            var account = new CashAccount { Name = "Konto " + date.Year, Kind = AccountKind.Bank, OpeningDate = new(2025, 1, 1) };
            db.AddRange(account, new CashEntry { AccountId = account.Id, Date = date, Amount = -1, Category = "Material", Text = "a", CreatedBy = "x" });
            return db.SaveChangesAsync();
        });

        await AssertOverdueAsync(false);
        await BookAsync(new(2026, 1, 1)); // another year does not count
        await AssertOverdueAsync(false);
        await BookAsync(new(2025, 12, 31));
        await AssertOverdueAsync(true);
    }

    [Fact]
    public async Task A_report_on_an_open_year_is_possible_and_carries_a_note_until_it_is_saved_after_the_closing()
    {
        await using var app = new OnboardingApp(pg);
        await StoreAsync(app, t => t.FirstFiscalYear = 2025);
        var account = new CashAccount { Name = "Konto", Kind = AccountKind.Bank, OpeningDate = new(2025, 1, 1) };
        await app.InScopeAsync((_, db) =>
        {
            db.AddRange(account, new CashEntry { AccountId = account.Id, Date = new(2025, 6, 1), Amount = -1, Category = "Material", Text = "a", CreatedBy = "x" });
            return db.SaveChangesAsync();
        });
        async Task<JsonElement> OverviewOfYearAsync() => await app.JsonAsync(HttpMethod.Get, "/api/audit/years/2025/overview", "kassier");
        async Task SaveAsync() => Assert.Equal(HttpStatusCode.OK, (await AsAuditorAsync(app, HttpMethod.Put, "/api/audit/years/2025/report",
            body: new { date = "2026-12-12", result = "In Ordnung", recommendation = "Recommended" })).StatusCode);
        Assert.Null((await OverviewOfYearAsync()).GetProperty("reportNote").GetString());

        await SaveAsync();
        var o = await OverviewOfYearAsync();
        Assert.True(o.GetProperty("statementOverdue").GetBoolean());
        Assert.Equal("2026-12-12", o.GetProperty("auditedOn").GetString());
        Assert.Contains("2025 ist noch nicht abgeschlossen", o.GetProperty("reportNote").GetString());
        Assert.Equal(HttpStatusCode.OK, (await AsAuditorAsync(app, HttpMethod.Get, "/api/audit/years/2025/report.pdf")).StatusCode);

        // Closing does not turn the earlier report into one about the final bookings.
        app.Clock.Now = app.Clock.Now.AddHours(1);
        await app.InScopeAsync((_, db) => { db.FiscalYears.Add(new FiscalYear { Year = 2025, ClosedAt = app.Clock.Now }); return db.SaveChangesAsync(); });
        Assert.Contains("gespeichert, das Rechnungsjahr 2025 aber erst am", (await OverviewOfYearAsync()).GetProperty("reportNote").GetString());
        app.Clock.Now = app.Clock.Now.AddHours(1);
        await SaveAsync();
        Assert.Null((await OverviewOfYearAsync()).GetProperty("reportNote").GetString());
    }

    [Fact]
    public async Task Every_recorded_year_stays_in_the_warnings_until_it_is_done()
    {
        await using var app = new OnboardingApp(pg);
        async Task AssertWarningsAsync(params string[] expected)
        {
            var all = (await OverviewAsync(app)).GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).Where(w => w.Contains("§ 21")).ToList();
            Assert.Equal(expected.Length, all.Count);
            Assert.All(expected.Zip(all), x => Assert.StartsWith(x.First, x.Second));
        }
        Task AddAsync(params object[] rows) => app.InScopeAsync((_, db) => { db.AddRange(rows); return db.SaveChangesAsync(); });

        var account = new CashAccount { Name = "Konto", Kind = AccountKind.Bank, OpeningDate = new(2023, 1, 1) };
        // 2024 was kept outside the app; 2026 is not over.
        await AddAsync([account, .. new[] { 2023, 2025, 2026 }.Select(y =>
            new CashEntry { AccountId = account.Id, Date = new(y, 6, 1), Amount = -1, Category = "Material", Text = "a", CreatedBy = "x" })]);
        await AssertWarningsAsync("Die Einnahmen-Ausgaben-Rechnung 2023", "Die Rechnungsprüfung 2023", "Die Einnahmen-Ausgaben-Rechnung 2025", "Die Rechnungsprüfung 2025");

        await AddAsync(new FiscalYear { Year = 2023, ClosedAt = new(2024, 2, 1, 12, 0, 0, TimeSpan.Zero) });
        await AssertWarningsAsync("Die Rechnungsprüfung 2023", "Die Einnahmen-Ausgaben-Rechnung 2025", "Die Rechnungsprüfung 2025");
        await AddAsync(new AuditReport { Year = 2023, Date = new(2026, 12, 1), Result = "In Ordnung" });
        await AssertWarningsAsync("Die Einnahmen-Ausgaben-Rechnung 2025", "Die Rechnungsprüfung 2025");
    }

    [Fact]
    public async Task Reminder_goes_to_the_Praesidium_once_per_term()
    {
        await using var app = new OnboardingApp(pg);
        Task<int> RunAsync() => app.InScopeAsync((sp, _) => sp.GetServices<IDailyMemberJob>().OfType<AuditorReminderJob>().Single().RunAsync());
        var t = await StoreAsync(app, t => (t.StartsOn, t.PlannedEnd) = (new(2022, 4, 12), new(2027, 4, 12)));
        await StoreAsync(app, t => (t.Name, t.Email) = ("Max Extern", "max@example.org")); // runs until 2031
        app.Clock.Now = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero); // 120 days before
        Assert.Equal(0, await RunAsync()); // nobody to write to yet, so it stays due
        await MemberAsync(app, 2, "Paula", "Präsidentin");
        Assert.Equal(1, await RunAsync());
        Assert.Equal(0, await RunAsync());
        await app.InScopeAsync(async (_, db) =>
        {
            var mail = await db.OutboxMails.SingleAsync();
            Assert.Equal((t.Id, "paula@example.org"), (mail.RelatedId, mail.To));
            Assert.Contains("12.04.2027", mail.Body);
            Assert.Contains("Erika Extern", mail.Body);
            Assert.DoesNotContain("Erika", mail.Subject);
            Assert.Equal(AuditorReminderJob.Kind, (await db.SentMails.SingleAsync()).Kind);
        });
    }

    [Fact]
    public async Task Retention_and_export_cover_the_terms()
    {
        await using var app = new OnboardingApp(pg);
        var months = new ClubOptions().PersonalDataRetentionMonths;
        var t = await StoreAsync(app, t => (t.PlannedEnd, t.EndedOn, t.EndNote) = (new(2031, 1, 10), new(2026, 12, 1), "Umzug"));
        var anna = await MemberAsync(app, 2, "Anna");
        await StoreAsync(app, x => (x.MemberId, x.Name, x.Email) = (anna.Id, null, null));

        var export = JsonSerializer.Serialize(await app.JsonAsync(HttpMethod.Get, $"/api/auditors/{t.Id}/export", "praesident"));
        Assert.Contains("Erika Extern", export);
        Assert.Contains("Umzug", export);
        var own = JsonSerializer.Serialize(await app.InScopeAsync((sp, _) => sp.GetRequiredService<SelfService>().ExportAsync(anna)));
        Assert.Contains("\"auditorTerms\":[{", own);

        Task<RetentionRunResult> RunAsync() => app.InScopeAsync((sp, _) => sp.GetRequiredService<RetentionService>().RunAsync());
        app.Clock.Now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero).AddMonths(months).AddDays(-1);
        Assert.Equal(0, (await RunAsync()).AuditorsAnonymised);
        app.Clock.Now = app.Clock.Now.AddDays(1);
        Assert.Equal(1, (await RunAsync()).AuditorsAnonymised);
        Assert.Equal(0, (await RunAsync()).AuditorsAnonymised);
        await app.InScopeAsync(async (_, db) =>
        {
            var gone = await db.AuditorTerms.SingleAsync(x => x.Id == t.Id);
            Assert.Equal((null, null, null, 2025), (gone.Name, gone.Email, gone.EndNote, gone.FirstFiscalYear));
            Assert.DoesNotContain("Erika", string.Concat(await db.AuditEntries.Select(a => a.Changes).ToListAsync()));
            // A former member who still audits is not anonymised before the term ends.
            await db.Members.Where(m => m.Id == anna.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MemberStatus.Left).SetProperty(m => m.ExitDate, new DateOnly(2026, 12, 12)));
        });
        app.Clock.Now = new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.Zero).AddMonths(months);
        Assert.Equal(1, (await RunAsync()).Blocked);
        app.Clock.Now = new DateTimeOffset(2031, 1, 11, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, (await RunAsync()).MembersAnonymised);
        Assert.Contains("Anonymisiert", JsonSerializer.Serialize(await OverviewAsync(app)));
    }

    [Fact]
    public async Task Wrong_entry_can_be_deleted_only_before_a_report_and_contact_moves_the_access()
    {
        await using var app = new OnboardingApp(pg);
        var t = await StoreAsync(app);
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(HttpMethod.Put, $"/api/auditors/{t.Id}/contact", "praesident", new { name = "Erika Neu", email = "neu@example.org" })).StatusCode);
        await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, "/api/cash/years/2026/report"));
        Assert.Equal(HttpStatusCode.OK, (await AsAuditorAsync(app, HttpMethod.Get, "/api/cash/years/2026/report", email: "neu@example.org")).StatusCode);

        await app.InScopeAsync((_, db) => { db.AuditReports.Add(new AuditReport { Year = 2025, Date = new(2026, 3, 1), Auditors = "Erika Extern", Result = "ok", UpdatedBy = "x" }); return db.SaveChangesAsync(); });
        Assert.Contains("Prüfbericht", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Delete, $"/api/auditors/{t.Id}", "praesident")));
        await app.InScopeAsync((_, db) => db.AuditReports.ExecuteDeleteAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(HttpMethod.Delete, $"/api/auditors/{t.Id}", "praesident")).StatusCode);
        Assert.Empty((await OverviewAsync(app)).GetProperty("terms").EnumerateArray());
    }

    [Fact]
    public async Task External_auditor_whose_address_belongs_to_a_function_loses_the_access()
    {
        await using var app = new OnboardingApp(pg);
        const string url = "/api/cash/years/2026/report";
        await StoreAsync(app);
        var erika = await MemberAsync(app, 2, "Erika"); // the same address as the external term
        Assert.Equal(HttpStatusCode.OK, (await AsAuditorAsync(app, HttpMethod.Get, url)).StatusCode);
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == erika.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.PraesidiumFunction, "Kassierin")));

        var term = (await OverviewAsync(app)).GetProperty("terms")[0];
        Assert.Contains("keinen Zugriff", Text(term.GetProperty("hints")));
        Assert.Contains("unabhängig", await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Get, url)));
        await RefusalAsync(await AsAuditorAsync(app, HttpMethod.Post, "/api/audit/years/2026/findings", body: new { text = "Beleg fehlt." }));
    }

    [Fact]
    public async Task Traces_of_a_former_member_are_shown_for_an_external_auditor()
    {
        await using var app = new OnboardingApp(pg);
        var resolution = await ResolutionAsync(app, ResolutionBody.GeneralAssembly);
        var paula = await MemberAsync(app, 2, "Paula", "Kassierin");
        await app.InScopeAsync(async (_, db) =>
        {
            var m = await db.Members.SingleAsync(x => x.Id == paula.Id);
            (m.PraesidiumFunction, m.Status, m.ExitDate) = (null, MemberStatus.Left, new(2026, 12, 1));
            await db.SaveChangesAsync();
        });
        foreach (var input in new[] { Input(resolution, name: "Paula Musterfrau", email: "neu@example.org"), Input(resolution, name: "P. M.", email: "paula@example.org") })
        {
            var check = await app.JsonAsync(HttpMethod.Post, "/api/auditors/check", "praesident", input);
            Assert.Empty(check.GetProperty("errors").EnumerateArray());
            Assert.Contains("Kassierin", Text(check.GetProperty("warnings")));
        }
    }

    [Fact]
    public async Task Terms_of_one_person_may_meet_on_the_election_day_in_any_order_of_entry()
    {
        await using var app = new OnboardingApp(pg);
        await StoreAsync(app); // from 10 January 2026
        var before = Input(null) with { RecordedLater = true, AppointedOn = new(2021, 1, 10), StartsOn = new(2021, 1, 10), PlannedEnd = new(2026, 1, 10), FirstFiscalYear = 2020, LastFiscalYear = 2024 };
        Assert.Contains("bereits eine Funktionsperiode", await OnboardingApp.ErrorAsync(await PostAsync(app, before with { PlannedEnd = new(2026, 1, 11), ConfirmWarnings = true })));
        await CreateAsync(app, before);
    }
}
