using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

[Trait("Category", "Integration")]
public class SelfServiceTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private WebApplicationFactory<Program> Factory()
    {
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "s" + Guid.NewGuid().ToString("N") };
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Db", csb.ConnectionString);
            b.UseSetting("VM_ROLE", "api");
            b.UseSetting("Db:MigrateOnStart", "true");
            b.UseSetting("Club:Iban", "AT611904300234573201");
            b.UseSetting("RateLimit:PerMinute", "10000");
            b.ConfigureServices(s => s.AddAuthentication(o =>
            {
                o.DefaultAuthenticateScheme = "test";
                o.DefaultChallengeScheme = "test";
            }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { }));
        });
    }

    private static HttpRequestMessage Account(HttpMethod m, string url, string sub, string? email, string verified = "true", object? body = null)
    {
        var r = new HttpRequestMessage(m, url);
        r.Headers.Add("X-Test-Roles", "mitglied");
        r.Headers.Add("X-Test-Sub", sub);
        if (email is not null) r.Headers.Add("X-Test-Email", email);
        r.Headers.Add("X-Test-Email-Verified", verified);
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    private static HttpRequestMessage Praesidium(HttpMethod m, string url, object? body = null)
    {
        var r = new HttpRequestMessage(m, url);
        r.Headers.Add("X-Test-Roles", "praesident");
        r.Headers.Add("X-Test-Sub", "praesident-1");
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    private sealed record Seed(Guid Anna, Guid Bert, Guid AnnaClaim, Guid BertClaim);

    private static async Task<Seed> SeedAsync(WebApplicationFactory<Program> f)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
        Member M(int n, string first, string last, string email) => new()
        {
            Number = n, FirstName = first, LastName = last, Email = email, Status = MemberStatus.Active, Phone = "+43 660 000000" + n,
            Street = "Teststraße " + n, PostalCode = "9020", City = "Teststadt", AppliedOn = new DateOnly(2026, 1, 1), EntryDate = new DateOnly(2026, 1, 10),
            PrivacyConsentAt = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero),
        };
        var anna = M(1, "Anna", "Musterfrau", "anna@example.org");
        var bert = M(2, "Bert", "Beispielmann", "bert@example.org");
        db.Members.AddRange(anna, bert);
        var annaClaim = new FeeClaim { MemberId = anna.Id, Year = 2026, Category = "single", Amount = 30m, PaidAmount = 30m, Status = ClaimStatus.Paid, DueDate = new DateOnly(2026, 3, 1), Reference = "MV-2026-0001" };
        var bertClaim = new FeeClaim { MemberId = bert.Id, Year = 2026, Category = "single", Amount = 30m, DueDate = new DateOnly(2026, 3, 1), Reference = "MV-2026-0002" };
        db.FeeClaims.AddRange(annaClaim, bertClaim);
        db.BankTransactions.Add(new BankTransaction { ExternalId = "T1", BookingDate = new DateOnly(2026, 2, 20), Amount = 30m, CounterpartyName = "Anna Musterfrau", RemittanceInfo = "MV-2026-0001", MatchedClaimId = annaClaim.Id });
        var radio = new InventoryItem { Number = 1, Name = "Handfunkgerät" };
        var antenna = new InventoryItem { Number = 2, Name = "Antenne" };
        db.InventoryItems.AddRange(radio, antenna);
        db.Loans.Add(new Loan { ItemId = radio.Id, MemberId = anna.Id, LentOn = new DateOnly(2026, 11, 1), DueOn = new DateOnly(2026, 11, 30) });
        db.Loans.Add(new Loan { ItemId = antenna.Id, MemberId = bert.Id, LentOn = new DateOnly(2026, 11, 1), DueOn = new DateOnly(2027, 1, 30) });
        db.SentMails.Add(new SentMail { At = DateTimeOffset.UtcNow, To = "anna@example.org", Subject = "Mitgliedsbeitrag 2026", Kind = "fee-notice", RelatedId = annaClaim.Id });
        db.SentMails.Add(new SentMail { At = DateTimeOffset.UtcNow, To = "bert@example.org", Subject = "Mitgliedsbeitrag 2026", Kind = "fee-notice", RelatedId = bertClaim.Id });
        await db.SaveChangesAsync();
        return new(anna.Id, bert.Id, annaClaim.Id, bertClaim.Id);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task LinkAsync(HttpClient http, string sub, string email, Guid? memberId = null)
    {
        Assert.Equal("Pending", (await Json(await http.SendAsync(Account(HttpMethod.Post, "/api/me/link-request", sub, email, body: new { })))).GetProperty("link").GetString());
        var pending = await Json(await http.SendAsync(Praesidium(HttpMethod.Get, "/api/account-links/pending")));
        var id = pending.EnumerateArray().Single(p => p.GetProperty("email").GetString() == email && p.GetProperty("status").GetString() == "Pending").GetProperty("id").GetGuid();
        await Json(await http.SendAsync(Praesidium(HttpMethod.Post, $"/api/account-links/{id}/confirm", new { memberId })));
    }

    [Fact]
    public async Task Linking_needs_a_matching_email_and_one_confirmation()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        var seed = await SeedAsync(f);

        // Unknown email, unverified email: no request.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await http.SendAsync(Account(HttpMethod.Post, "/api/me/link-request", "u-x", "x@example.org", body: new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await http.SendAsync(Account(HttpMethod.Post, "/api/me/link-request", "u-anna", "anna@example.org", "false", new { }))).StatusCode);

        // Requested but not confirmed: still no member data.
        await Json(await http.SendAsync(Account(HttpMethod.Post, "/api/me/link-request", "u-anna", "Anna@Example.org", body: new { })));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Account(HttpMethod.Get, "/api/me/claims", "u-anna", "anna@example.org"))).StatusCode);
        var status = await Json(await http.SendAsync(Account(HttpMethod.Get, "/api/me", "u-anna", "anna@example.org")));
        Assert.Equal("Pending", status.GetProperty("link").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("member").ValueKind);

        var pending = await Json(await http.SendAsync(Praesidium(HttpMethod.Get, "/api/account-links/pending")));
        var request = Assert.Single(pending.EnumerateArray());
        Assert.Equal(seed.Anna, request.GetProperty("candidates").EnumerateArray().Single().GetProperty("id").GetGuid());
        var id = request.GetProperty("id").GetGuid();

        // Bert's record does not match Anna's email.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await http.SendAsync(Praesidium(HttpMethod.Post, $"/api/account-links/{id}/confirm", new { memberId = seed.Bert }))).StatusCode);
        await Json(await http.SendAsync(Praesidium(HttpMethod.Post, $"/api/account-links/{id}/confirm", new { memberId = (Guid?)null })));
        // Confirmed once; a second decision is refused.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await http.SendAsync(Praesidium(HttpMethod.Post, $"/api/account-links/{id}/reject"))).StatusCode);

        status = await Json(await http.SendAsync(Account(HttpMethod.Get, "/api/me", "u-anna", "anna@example.org")));
        Assert.Equal("Confirmed", status.GetProperty("link").GetString());
        Assert.Equal("Musterfrau", status.GetProperty("member").GetProperty("lastName").GetString());

        // A second account with the same email cannot take over the linked member.
        await Json(await http.SendAsync(Account(HttpMethod.Post, "/api/me/link-request", "u-other", "anna@example.org", body: new { })));
        pending = await Json(await http.SendAsync(Praesidium(HttpMethod.Get, "/api/account-links/pending")));
        var other = pending.EnumerateArray().Single(p => p.GetProperty("username").GetString() == "u-other").GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await http.SendAsync(Praesidium(HttpMethod.Post, $"/api/account-links/{other}/confirm", new { }))).StatusCode);
        await Json(await http.SendAsync(Praesidium(HttpMethod.Post, $"/api/account-links/{other}/reject")));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Account(HttpMethod.Get, "/api/me/claims", "u-other", "anna@example.org"))).StatusCode);

        // Every change is audited.
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
        Assert.True(await db.AuditEntries.CountAsync(a => a.Entity == nameof(AccountLink)) >= 4);
        Assert.Null(await AuditChain.FirstBrokenAsync(db));
    }

    [Fact]
    public async Task A_member_sees_and_changes_only_own_data()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        var seed = await SeedAsync(f);
        await LinkAsync(http, "u-anna", "anna@example.org");
        await LinkAsync(http, "u-bert", "bert@example.org");

        var claims = await Json(await http.SendAsync(Account(HttpMethod.Get, "/api/me/claims", "u-anna", "anna@example.org")));
        var claim = Assert.Single(claims.EnumerateArray());
        Assert.Equal(seed.AnnaClaim, claim.GetProperty("id").GetGuid());
        Assert.Equal("Paid", claim.GetProperty("status").GetString());

        var own = await http.SendAsync(Account(HttpMethod.Get, $"/api/me/claims/{seed.AnnaClaim}/notice.pdf", "u-anna", "anna@example.org"));
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal("application/pdf", own.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Account(HttpMethod.Get, $"/api/me/claims/{seed.BertClaim}/notice.pdf", "u-anna", "anna@example.org"))).StatusCode);

        var loans = await Json(await http.SendAsync(Account(HttpMethod.Get, "/api/me/loans", "u-anna", "anna@example.org")));
        var loan = Assert.Single(loans.EnumerateArray());
        Assert.Equal("Handfunkgerät", loan.GetProperty("item").GetString());
        Assert.True(loan.GetProperty("overdue").GetBoolean());

        // Contact correction, audited with the account as actor.
        var updated = await Json(await http.SendAsync(Account(HttpMethod.Put, "/api/me/contact", "u-anna", "anna@example.org",
            body: new { phone = "+43 664 1234567", street = "Neue Gasse 2", postalCode = "9500", city = "Neustadt" })));
        Assert.Equal("Neustadt", updated.GetProperty("city").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await http.SendAsync(Account(HttpMethod.Put, "/api/me/contact", "u-anna", "anna@example.org",
            body: new { phone = "<script>", street = (string?)null, postalCode = (string?)null, city = (string?)null }))).StatusCode);
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            var audit = await db.AuditEntries.Where(a => a.EntityId == seed.Anna && a.Actor == "u-anna").ToListAsync();
            Assert.Contains(audit, a => a.Changes.Contains("Neustadt"));
            Assert.Equal("Beispielmann", (await db.Members.SingleAsync(m => m.Id == seed.Bert)).LastName);
            Assert.Equal("Teststadt", (await db.Members.SingleAsync(m => m.Id == seed.Bert)).City);
        }

        // Email change waits for the Präsidium; the link survives it.
        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(Account(HttpMethod.Post, "/api/me/email-change", "u-anna", "anna@example.org", body: new { email = "anna.neu@example.org" }))).StatusCode);
        var me = await Json(await http.SendAsync(Account(HttpMethod.Get, "/api/me", "u-anna", "anna@example.org")));
        Assert.Equal("anna@example.org", me.GetProperty("member").GetProperty("email").GetString());
        Assert.Equal("anna.neu@example.org", me.GetProperty("member").GetProperty("requestedEmail").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await http.SendAsync(Account(HttpMethod.Post, "/api/me/email-change", "u-anna", "anna@example.org", body: new { email = "kaputt" }))).StatusCode);
        var pending = await Json(await http.SendAsync(Praesidium(HttpMethod.Get, "/api/account-links/pending")));
        var change = pending.EnumerateArray().Single(p => p.GetProperty("requestedEmail").GetString() == "anna.neu@example.org").GetProperty("id").GetGuid();
        await Json(await http.SendAsync(Praesidium(HttpMethod.Post, $"/api/account-links/{change}/email-change/confirm")));
        me = await Json(await http.SendAsync(Account(HttpMethod.Get, "/api/me", "u-anna", "anna.neu@example.org")));
        Assert.Equal("anna.neu@example.org", me.GetProperty("member").GetProperty("email").GetString());

        // Bert sees only his own claim and loan.
        claims = await Json(await http.SendAsync(Account(HttpMethod.Get, "/api/me/claims", "u-bert", "bert@example.org")));
        Assert.Equal(seed.BertClaim, Assert.Single(claims.EnumerateArray()).GetProperty("id").GetGuid());
        loans = await Json(await http.SendAsync(Account(HttpMethod.Get, "/api/me/loans", "u-bert", "bert@example.org")));
        Assert.Equal("Antenne", Assert.Single(loans.EnumerateArray()).GetProperty("item").GetString());
    }

    [Fact]
    public async Task Gdpr_export_contains_all_own_data_and_nothing_else()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        await SeedAsync(f);
        await LinkAsync(http, "u-anna", "anna@example.org");

        var r = await http.SendAsync(Account(HttpMethod.Get, "/api/me/export", "u-anna", "anna@example.org"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("application/json", r.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("datenauskunft-", r.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        var text = await r.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(text).RootElement;

        Assert.Equal("Musterfrau", json.GetProperty("member").GetProperty("lastName").GetString());
        Assert.Equal("Teststadt", json.GetProperty("member").GetProperty("city").GetString());
        Assert.NotEqual(JsonValueKind.Null, json.GetProperty("consents").GetProperty("privacyPolicy").ValueKind);
        Assert.Equal("MV-2026-0001", Assert.Single(json.GetProperty("feeClaims").EnumerateArray()).GetProperty("reference").GetString());
        Assert.Equal("Anna Musterfrau", Assert.Single(json.GetProperty("payments").GetProperty("bankTransactions").EnumerateArray()).GetProperty("counterpartyName").GetString());
        Assert.Equal("Handfunkgerät", Assert.Single(json.GetProperty("loans").EnumerateArray()).GetProperty("item").GetString());
        Assert.Equal("anna@example.org", Assert.Single(json.GetProperty("sentMails").EnumerateArray()).GetProperty("to").GetString());
        Assert.Contains(json.GetProperty("history").EnumerateArray(), h => h.GetProperty("entity").GetString() == nameof(Member));
        Assert.Single(json.GetProperty("accountLinks").EnumerateArray());

        Assert.DoesNotContain("Beispielmann", text);
        Assert.DoesNotContain("bert@example.org", text);
        Assert.DoesNotContain("MV-2026-0002", text);
        Assert.DoesNotContain("Antenne", text);
    }
}
