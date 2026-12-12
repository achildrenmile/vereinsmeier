using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

[Trait("Category", "Integration")]
public class AuditTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly ClubOptions Club = new() { Name = "Musterverein", Iban = "AT611904300234573201" };

    [Fact]
    public async Task Findings_workflow_and_report_on_a_closed_year()
    {
        var clock = new FixedClock(new DateTimeOffset(2027, 2, 15, 10, 0, 0, TimeSpan.Zero));
        var actor = new SwitchableActor("kassier");
        var db = await YearEndIntegrationTests.NewDbAsync(pg, actor, clock);
        var box = new CashAccount { Name = "Handkassa", Kind = AccountKind.Cash, OpeningBalance = 50m, OpeningDate = new DateOnly(2026, 1, 1) };
        db.CashAccounts.Add(box);
        await db.SaveChangesAsync();
        var cash = new CashService(db, actor, clock, Options.Create(Club));
        var entry = await cash.AddAsync(new(box.Id, new DateOnly(2026, 5, 1), -30m, "Material", "Baumarkt", "Kabel", null));
        var other = await cash.AddAsync(new(box.Id, new DateOnly(2027, 1, 5), -5m, "Material", null, "Klebeband", null));
        actor.Name = "praesident";
        await cash.CloseAsync(2026);

        var audit = new AuditService(db, actor, clock);
        actor.Name = "pruefer";
        await Assert.ThrowsAsync<DomainException>(() => audit.AddFindingAsync(2026, new("", null)));
        await Assert.ThrowsAsync<DomainException>(() => audit.AddFindingAsync(2026, new("Falsches Jahr", other.Id)));
        var f = await audit.AddFindingAsync(2026, new("Beleg fehlt.", entry.Id));
        Assert.Equal(FindingStatus.Open, f.Status);
        Assert.Equal("Kabel", f.Entry!.Text);
        f = await audit.EditFindingAsync(f.Id, new("Beleg für Kabel fehlt.", entry.Id));

        actor.Name = "kassier";
        f = await audit.RespondAsync(f.Id, "Beleg liegt im Ordner, wird nachgereicht.");
        Assert.Equal("kassier", f.RespondedBy);
        Assert.Equal("Beleg für Kabel fehlt.", f.Text);

        actor.Name = "pruefer";
        f = await audit.SetStatusAsync(f.Id, FindingStatus.Resolved);
        Assert.Equal("pruefer", f.ResolvedBy);
        await Assert.ThrowsAsync<DomainException>(() => audit.EditFindingAsync(f.Id, new("geändert", null)));
        actor.Name = "kassier";
        await Assert.ThrowsAsync<DomainException>(() => audit.RespondAsync(f.Id, "noch etwas"));

        actor.Name = "pruefer";
        await Assert.ThrowsAsync<DomainException>(() => audit.SaveReportAsync(2026, new(new DateOnly(2027, 3, 1), "ok", DischargeRecommendation.Recommended, null)));
        await Assert.ThrowsAsync<DomainException>(() => audit.SaveReportAsync(2026, new(new DateOnly(2026, 12, 20), "ok", DischargeRecommendation.Recommended, null)));
        // The names come from the terms that cover the year; without one there is no report.
        var none = await Assert.ThrowsAsync<DomainException>(() => audit.SaveReportAsync(2026, new(new DateOnly(2027, 2, 14), "ok", DischargeRecommendation.Recommended, null)));
        Assert.Contains("Funktionsperiode", none.Message);
        var terms = new[] { "Erika Prüferin", "Max Prüfer" }.Select(n => new AuditorTerm
        {
            Name = n, Email = n[..3].ToLowerInvariant() + "@example.org", AppointedOn = new(2026, 11, 1), StartsOn = new(2026, 11, 1), PlannedEnd = new(2031, 10, 31),
            FirstFiscalYear = 2026, LastFiscalYear = 2030, RecordedLater = true, RecordedAt = clock.Now,
        }).ToList();
        db.AuditorTerms.AddRange(terms);
        await db.SaveChangesAsync();
        var report = await audit.SaveReportAsync(2026, new(new DateOnly(2027, 2, 14), "Ordnungsgemäß.", DischargeRecommendation.Recommended, null));
        report = await audit.SaveReportAsync(2026, new(new DateOnly(2027, 2, 15), "Ordnungsgemäß geführt.", DischargeRecommendation.Recommended, " "));
        Assert.Equal("pruefer", report.UpdatedBy);
        Assert.Equal("Erika Prüferin, Max Prüfer", report.Auditors);
        // A changed term leaves a stored report alone until somebody asks for the current names.
        terms[1].Name = "Moritz Prüfer";
        await db.SaveChangesAsync();
        report = await audit.SaveReportAsync(2026, new(new DateOnly(2027, 2, 15), "Ordnungsgemäß geführt.", DischargeRecommendation.Recommended, null));
        Assert.Equal("Erika Prüferin, Max Prüfer", report.Auditors);
        report = await audit.SaveReportAsync(2026, new(new DateOnly(2027, 2, 15), "Ordnungsgemäß geführt.", DischargeRecommendation.Recommended, null, RefreshAuditors: true));
        Assert.Equal("Erika Prüferin, Moritz Prüfer", report.Auditors);
        Assert.Null(report.Remarks);
        Assert.Single(await db.AuditReports.ToListAsync());

        var findings = await audit.FindingsAsync(2026);
        Assert.Equal(FindingStatus.Resolved, Assert.Single(findings).Status);
        Assert.Empty(await audit.FindingsAsync(2027));
        var trail = await db.AuditEntries.Where(a => a.Entity == nameof(AuditFinding)).ToListAsync();
        Assert.Equal(4, trail.Count); // created, edited, answered, resolved
        Assert.Null(await AuditChain.FirstBrokenAsync(db));
    }
}

[Trait("Category", "Integration")]
public class AuditApiTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static HttpRequestMessage As(HttpMethod m, string url, string roles, object? body = null)
    {
        var r = new HttpRequestMessage(m, url);
        r.Headers.Add("X-Test-Roles", roles);
        r.Headers.Add("X-Test-Amr", "pwd,otp");
        r.Headers.Add("X-Test-Email", "erika@example.org");
        r.Headers.Add("X-Test-Email-Verified", "true");
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    private WebApplicationFactory<Program> Factory()
    {
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "p" + Guid.NewGuid().ToString("N") };
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Db", csb.ConnectionString);
            b.UseSetting("VM_ROLE", "api");
            b.UseSetting("Db:MigrateOnStart", "true");
            b.UseSetting("Auth:RequireMfa", "true");
            b.ConfigureServices(s => s.AddAuthentication(o =>
            {
                o.DefaultAuthenticateScheme = "test";
                o.DefaultChallengeScheme = "test";
            }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { }));
        });
    }

    [Fact]
    public async Task Only_a_bank_account_can_be_the_main_account()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        Task<HttpResponseMessage> Create(string name, string kind, bool main) => http.SendAsync(As(HttpMethod.Post, "/api/cash/accounts", "kassier",
            new { name, kind, openingBalance = 0m, openingDate = "2026-01-01", isMainBank = main }));

        // Otherwise the bank import would book into the cash box, and no bank account could become the main one.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Create("Handkassa", "Cash", true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Create("Handkassa", "Cash", false)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Create("Girokonto", "Bank", true)).StatusCode);
    }

    [Fact]
    public async Task Auditors_write_findings_and_report_kassier_only_answers()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        var year = DateTime.Today.Year - 1;

        await using (var scope = f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            db.AuditorTerms.Add(new AuditorTerm
            {
                Name = "Erika Prüferin", Email = "erika@example.org", RecordedLater = true, AppointedOn = new(year, 1, 1), StartsOn = new(year, 1, 1),
                PlannedEnd = new(year + 4, 12, 31), FirstFiscalYear = year, LastFiscalYear = year + 3,
            });
            await db.SaveChangesAsync();
        }

        var account = await http.SendAsync(As(HttpMethod.Post, "/api/cash/accounts", "kassier",
            new { name = "Girokonto", kind = "Bank", openingBalance = 100m, openingDate = $"{year}-01-01", isMainBank = true }));
        Assert.Equal(HttpStatusCode.OK, account.StatusCode);
        var accountId = (await account.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        // Year-end: everyone in finance reads, only Kassier/Präsidium record the balance.
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(As(HttpMethod.Get, $"/api/cash/years/{year}/balance-check", "rechnungspruefer"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Put, $"/api/cash/years/{year}/balance-check/{accountId}", "rechnungspruefer",
            new { statementBalance = 100m, useImported = false }))).StatusCode);
        var balance = await http.SendAsync(As(HttpMethod.Put, $"/api/cash/years/{year}/balance-check/{accountId}", "kassier",
            new { statementBalance = 100m, useImported = false }));
        Assert.Equal(HttpStatusCode.OK, balance.StatusCode);
        Assert.Equal(0m, (await balance.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("difference").GetDecimal());

        var pdf = await http.SendAsync(As(HttpMethod.Get, $"/api/cash/years/{year}/statement.pdf", "rechnungspruefer"));
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(await pdf.Content.ReadAsByteArrayAsync())[..4]);

        // Auditors cannot book.
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Post, "/api/cash/entries", "rechnungspruefer",
            new { accountId, date = $"{year}-05-01", amount = -5m, category = "Material", text = "x" }))).StatusCode);

        // Findings: auditors write, Kassier answers but cannot write or edit them.
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Post, $"/api/audit/years/{year}/findings", "kassier",
            new { text = "Selbst geprüft", cashEntryId = (Guid?)null }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Post, $"/api/audit/years/{year}/findings", "praesident",
            new { text = "Selbst geprüft", cashEntryId = (Guid?)null }))).StatusCode);
        var created = await http.SendAsync(As(HttpMethod.Post, $"/api/audit/years/{year}/findings", "rechnungspruefer",
            new { text = "Kassabuch nicht unterschrieben.", cashEntryId = (Guid?)null }));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Put, $"/api/audit/findings/{id}", "kassier",
            new { text = "Alles bestens.", cashEntryId = (Guid?)null }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Post, $"/api/audit/findings/{id}/resolve", "kassier"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Post, $"/api/audit/findings/{id}/respond", "rechnungspruefer",
            new { response = "selbst beantwortet" }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(As(HttpMethod.Post, $"/api/audit/findings/{id}/respond", "kassier",
            new { response = "Wird bei der nächsten Sitzung unterschrieben." }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(As(HttpMethod.Post, $"/api/audit/findings/{id}/resolve", "rechnungspruefer"))).StatusCode);

        var list = await http.SendAsync(As(HttpMethod.Get, $"/api/audit/years/{year}/findings", "praesident"));
        var findings = await list.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Kassabuch nicht unterschrieben.", findings[0].GetProperty("text").GetString());
        Assert.Equal("Resolved", findings[0].GetProperty("status").GetString());

        // Report: auditors only; read and PDF for all finance roles.
        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(As(HttpMethod.Get, $"/api/audit/years/{year}/report", "kassier"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(As(HttpMethod.Get, $"/api/audit/years/{year}/report.pdf", "kassier"))).StatusCode);
        var input = new { date = DateTime.Today.ToString("yyyy-MM-dd"), result = "Ordnungsgemäß.", recommendation = "Recommended", remarks = (string?)null };
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Put, $"/api/audit/years/{year}/report", "kassier", input))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(As(HttpMethod.Put, $"/api/audit/years/{year}/report", "rechnungspruefer", input))).StatusCode);
        var reportPdf = await http.SendAsync(As(HttpMethod.Get, $"/api/audit/years/{year}/report.pdf", "kassier"));
        Assert.Equal(HttpStatusCode.OK, reportPdf.StatusCode);
        Assert.Equal("application/pdf", reportPdf.Content.Headers.ContentType?.MediaType);

        // Members see nothing of it.
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, $"/api/audit/years/{year}/findings", "mitglied"))).StatusCode);
    }
}
