using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>ADR 0002: an account acts for a member only through the confirmed link. All persons are invented.</summary>
[Trait("Category", "Integration")]
public class AccountIdentityTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static Task<HttpResponseMessage> CallAsync(OnboardingApp app, HttpMethod method, string url, string roles, string sub, string? email = null,
        string? verified = "true", object? body = null)
    {
        var r = new HttpRequestMessage(method, url);
        r.Headers.Add("X-Test-Roles", roles);
        r.Headers.Add("X-Test-Sub", sub);
        if (email is not null) r.Headers.Add("X-Test-Email", email);
        if (verified is not null) r.Headers.Add("X-Test-Email-Verified", verified);
        if (body is not null) r.Content = JsonContent.Create(body);
        return app.CreateClient().SendAsync(r);
    }

    private static async Task<JsonElement> JsonAsync(Task<HttpResponseMessage> call)
    {
        var res = await call;
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Member Person(int number, string first, string email, string? function)
    {
        var m = OnboardingApp.Member(number, first, "Muster", email);
        m.PraesidiumFunction = function;
        return m;
    }

    private static AccountLink Link(string sub, Member m, LinkStatus status = LinkStatus.Confirmed) =>
        new() { Subject = sub, Username = sub, Email = m.Email, MemberId = status == LinkStatus.Rejected ? null : m.Id, Status = status };

    private static object Motion(OnboardingApp app) => new { title = "Ankauf Mast", text = "Ankauf eines Antennenmasts.", deadline = app.Clock.Now.AddDays(3) };

    [Fact]
    public async Task Votes_in_writing_belong_to_the_linked_member_whatever_address_the_account_has()
    {
        await using var app = new OnboardingApp(pg);
        var (paula, viktor) = (Person(1, "Paula", "paula@example.org", "Präsident"), Person(2, "Viktor", "viktor@example.org", "Vizepräsident"));
        await app.InScopeAsync(async (_, db) =>
        {
            db.AddRange(paula, viktor, Link("acc-paula", paula), Link("acc-viktor", viktor));
            await db.SaveChangesAsync();
        });

        // The address of the account is another one since the link was confirmed, or missing.
        var circular = await JsonAsync(CallAsync(app, HttpMethod.Post, "/api/circulars", "praesident", "acc-paula", "new-address@example.org", "false", Motion(app)));
        var votes = $"/api/circulars/{circular.GetProperty("id").GetGuid()}/votes";
        await JsonAsync(CallAsync(app, HttpMethod.Post, votes, "praesident", "acc-paula", body: new { choice = "Yes" }));

        // An account with the address of a Präsidium member, but without a link, does not vote for this member.
        var refused = await OnboardingApp.ErrorAsync(await CallAsync(app, HttpMethod.Post, votes, "vizepraesident", "acc-other", "viktor@example.org", body: new { choice = "No" }));
        Assert.Contains("Mein Bereich", refused);
        Assert.Equal(1, await app.InScopeAsync((_, db) => db.CircularVotes.CountAsync()));

        // Linked to Paula, with Viktor's address: the vote counts for Paula, who has voted already.
        Assert.Contains("bereits abgestimmt", await OnboardingApp.ErrorAsync(
            await CallAsync(app, HttpMethod.Post, votes, "praesident", "acc-paula", "viktor@example.org", body: new { choice = "No" })));

        var decided = await JsonAsync(CallAsync(app, HttpMethod.Post, votes, "vizepraesident", "acc-viktor", body: new { choice = "Yes" }));
        Assert.Equal("Decided", decided.GetProperty("status").GetString());
        Assert.Equal([paula.Id, viktor.Id], decided.GetProperty("votes").EnumerateArray().Select(v => v.GetProperty("memberId").GetGuid()));
    }

    [Fact]
    public async Task Without_a_confirmed_link_the_page_says_what_to_do()
    {
        await using var app = new OnboardingApp(pg);
        var paula = Person(1, "Paula", "paula@example.org", "Präsident");
        var (former, plain) = (Person(2, "Frieda", "frieda@example.org", "Vizepräsident"), Person(3, "Max", "max@example.org", null));
        former.Status = MemberStatus.Left;
        await app.InScopeAsync(async (_, db) =>
        {
            db.AddRange(paula, former, plain, Link("pending", paula, LinkStatus.Pending), Link("rejected", paula, LinkStatus.Rejected), Link("former", former), Link("plain", plain));
            await db.SaveChangesAsync();
        });
        foreach (var (sub, expected) in new[] { ("nobody", "Verknüpfung anfragen"), ("rejected", "Verknüpfung anfragen"), ("pending", "noch nicht bestätigt"), ("former", "Funktion im Präsidium"), ("plain", "Funktion im Präsidium") })
        {
            var list = await JsonAsync(CallAsync(app, HttpMethod.Get, "/api/circulars", "praesident", sub, "paula@example.org"));
            Assert.Equal(JsonValueKind.Null, list.GetProperty("me").ValueKind);
            Assert.Contains(expected, list.GetProperty("notice").GetString());
            Assert.Contains(expected, await OnboardingApp.ErrorAsync(await CallAsync(app, HttpMethod.Post, "/api/circulars", "praesident", sub, "paula@example.org", body: Motion(app))));
        }
    }

    /// <summary>A new installation has no link yet: the first one is requested and confirmed by the same person, in the audit log.</summary>
    [Fact]
    public async Task The_first_Praesidium_member_links_the_own_account_and_then_the_others()
    {
        await using var app = new OnboardingApp(pg);
        // Addresses of records from before the app may contain capital letters.
        var (paula, viktor) = (Person(1, "Paula", "Paula@Example.org", "Präsident"), Person(2, "Viktor", "viktor@example.org", "Vizepräsident"));
        await app.InScopeAsync(async (_, db) =>
        {
            db.AddRange(paula, viktor);
            await db.SaveChangesAsync();
        });
        foreach (var (sub, email, role, member) in new[] { ("acc-paula", "paula@example.org", "praesident", paula), ("acc-viktor", "viktor@example.org", "vizepraesident,kassier", viktor) })
        {
            await JsonAsync(CallAsync(app, HttpMethod.Post, "/api/me/link-request", role, sub, email));
            var request = Assert.Single((await JsonAsync(CallAsync(app, HttpMethod.Get, "/api/account-links/pending", "praesident", "acc-paula", "paula@example.org"))).EnumerateArray());
            await JsonAsync(CallAsync(app, HttpMethod.Post, $"/api/account-links/{request.GetProperty("id").GetGuid()}/confirm", "praesident", "acc-paula", body: new { memberId = (Guid?)null }));
            var list = await JsonAsync(CallAsync(app, HttpMethod.Get, "/api/circulars", role, sub));
            Assert.Equal(member.Id, list.GetProperty("me").GetGuid());
            Assert.Equal(JsonValueKind.Null, list.GetProperty("notice").ValueKind);
        }
        Assert.Equal(2, await app.InScopeAsync((_, db) => db.AccountLinks.CountAsync(l => l.DecidedBy == "acc-paula")));
        Assert.True(await app.InScopeAsync((_, db) => db.AuditEntries.CountAsync(a => a.Entity == nameof(AccountLink) && a.Actor == "acc-paula")) >= 3);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void An_address_counts_only_if_the_login_confirmed_it(string? claim, bool verified)
    {
        var claims = new List<Claim> { new("sub", "s"), new("email", "Anna@Example.org") };
        if (claim is not null) claims.Add(new("email_verified", claim));
        Assert.Equal(verified, AccountIdentity.From(new(new ClaimsIdentity(claims, "test")))!.EmailVerified);
    }

    [Fact]
    public async Task A_link_is_requested_only_with_a_confirmed_address()
    {
        await using var app = new OnboardingApp(pg);
        await app.InScopeAsync(async (_, db) =>
        {
            db.Add(Person(1, "Anna", "anna@example.org", null));
            await db.SaveChangesAsync();
        });
        foreach (var verified in new[] { null, "false" })
            Assert.Contains("bestätigt", await OnboardingApp.ErrorAsync(await CallAsync(app, HttpMethod.Post, "/api/me/link-request", "mitglied", "acc-anna", "anna@example.org", verified)));
        Assert.Equal(0, await app.InScopeAsync((_, db) => db.AccountLinks.CountAsync()));
        await JsonAsync(CallAsync(app, HttpMethod.Post, "/api/me/link-request", "mitglied", "acc-anna", "anna@example.org"));
    }

    [Fact]
    public async Task Mails_about_an_application_go_only_to_a_confirmed_address_of_the_decider()
    {
        await using var app = new OnboardingApp(pg);
        foreach (var (verified, stored) in new[] { (null, null), ("false", null), ("true", "vize@example.org") })
        {
            var a = new MembershipApplication
            {
                Status = ApplicationStatus.Applied, FirstName = "Anna", LastName = "Musterfrau", Email = $"anna-{verified}@example.org", BirthDate = new DateOnly(1990, 1, 1),
                FeeCategory = "single", SubmittedAt = app.Clock.Now,
            };
            await app.InScopeAsync(async (_, db) =>
            {
                db.Add(a);
                await db.SaveChangesAsync();
            });
            var res = await CallAsync(app, HttpMethod.Post, $"/api/membership-applications/{a.Id}/reject", "vizepraesident", "acc-vize", "vize@example.org", verified,
                new { internalNote = "Notiz", subject = "Betreff", body = "Text" });
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
            Assert.Equal(stored, await app.InScopeAsync((_, db) => db.MembershipApplications.Where(x => x.Id == a.Id).Select(x => x.DecidedByEmail).SingleAsync()));
        }
    }

    [Fact]
    public async Task An_expired_circular_is_closed_by_the_background_job_and_not_by_reading()
    {
        await using var app = new OnboardingApp(pg);
        var paula = Person(1, "Paula", "paula@example.org", "Präsident");
        await app.InScopeAsync(async (_, db) =>
        {
            db.AddRange(paula, Link("acc-paula", paula));
            await db.SaveChangesAsync();
        });
        await JsonAsync(CallAsync(app, HttpMethod.Post, "/api/circulars", "praesident", "acc-paula", body: Motion(app)));
        app.Clock.Now = app.Clock.Now.AddDays(4);
        async Task<string?> StatusAsync() => (await JsonAsync(CallAsync(app, HttpMethod.Get, "/api/circulars", "praesident", "acc-paula"))).GetProperty("items")[0].GetProperty("status").GetString();
        Assert.Equal("Open", await StatusAsync());
        Assert.Equal(1, await app.InScopeAsync((sp, _) => sp.GetRequiredService<GovernanceService>().CloseExpiredCircularsAsync(sp.GetRequiredService<ResolutionService>())));
        Assert.Equal("Failed", await StatusAsync());
    }

    [Fact]
    public async Task Exit_and_rejection_are_not_backdated_and_need_the_right_resolution()
    {
        await using var app = new OnboardingApp(pg);
        var (active, applied, other) = (Person(1, "Anna", "anna@example.org", null), Person(2, "Bert", "bert@example.org", null), Person(3, "Carla", "carla@example.org", null));
        active.EntryDate = new DateOnly(2026, 1, 10);
        (applied.Status, applied.Number, applied.EntryDate) = (MemberStatus.Applied, null, null);
        var day = new DateOnly(2026, 12, 12);
        Resolution Decision(ResolutionBody body, int number, ResolutionOutcome outcome, params Guid[] members) =>
            new() { Body = body, Number = number, Date = day, Title = "Beschluss", Outcome = outcome, MemberIds = [.. members] };
        var (assembly, elsewhere, refusal) = (Decision(ResolutionBody.GeneralAssembly, 1, ResolutionOutcome.Adopted), Decision(ResolutionBody.Praesidium, 1, ResolutionOutcome.Adopted, other.Id),
            Decision(ResolutionBody.Praesidium, 2, ResolutionOutcome.Rejected, applied.Id));
        await app.InScopeAsync(async (_, db) =>
        {
            db.AddRange(active, applied, other, assembly, elsewhere, refusal);
            await db.SaveChangesAsync();
        });
        Task<HttpResponseMessage> Exit(string date) => CallAsync(app, HttpMethod.Post, $"/api/members/{active.Id}/exit", "praesident", "acc", body: new { reason = "Voluntary", date });
        Assert.Contains("Vergangenheit", await OnboardingApp.ErrorAsync(await Exit("2026-12-11")));
        Assert.Contains("31.12.2027", await OnboardingApp.ErrorAsync(await Exit("2028-01-01")));
        Assert.Equal("2026-12-31", (await JsonAsync(Exit("2026-12-31"))).GetProperty("exitDate").GetString());

        Task<HttpResponseMessage> Reject(Guid resolution) => CallAsync(app, HttpMethod.Post, $"/api/members/{applied.Id}/reject", "praesident", "acc", body: new { resolutionId = resolution });
        Assert.Contains("Präsidium", await OnboardingApp.ErrorAsync(await Reject(assembly.Id)));
        Assert.Contains("andere", await OnboardingApp.ErrorAsync(await Reject(elsewhere.Id)));
        // Both ways to write it down are valid: "Ablehnung" adopted, or "Aufnahme" voted down.
        Assert.Equal("Rejected", (await JsonAsync(Reject(refusal.Id))).GetProperty("status").GetString());
    }
}
