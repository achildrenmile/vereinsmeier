using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

/// <summary>The few endpoints of the Keycloak admin API the app uses, with their real status codes and permissions.</summary>
internal sealed class FakeKeycloak : HttpMessageHandler
{
    public const string Secret = "fake-secret";

    internal sealed class User
    {
        public string Id { get; } = Guid.NewGuid().ToString();
        public required string Username { get; init; }
        public required string Email { get; init; }
        public bool EmailVerified { get; init; }
        public string? MemberId { get; init; }
        public List<string> Roles { get; } = [];
        public List<string[]> Mails { get; } = [];
        public string? Query { get; set; }
    }

    public List<User> Users { get; } = [];
    public bool Down { get; set; }
    /// <summary>Path suffix of a call that answers 500.</summary>
    public string? FailOn { get; set; }
    /// <summary>The account is created, but the answer is lost.</summary>
    public bool LoseCreateAnswer { get; set; }
    public int Creations { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException(HttpRequestError.ConnectionError);
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        if (path == "/realms/musterverein/protocol/openid-connect/token")
            return body.Contains("client_secret=" + Secret) ? Json(new { access_token = "fake-token", expires_in = 60 }) : new(HttpStatusCode.Unauthorized);
        if (request.Headers.Authorization?.ToString() != "Bearer fake-token") return new(HttpStatusCode.Unauthorized);
        if (FailOn is not null && path.EndsWith(FailOn)) return new(HttpStatusCode.InternalServerError);

        const string users = "/admin/realms/musterverein/users";
        if (path == users && request.Method == HttpMethod.Get)
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            Assert.Equal("true", query["exact"]);
            return Json(Users.Where(u => query["email"] is { } e ? u.Email == e : u.Username == query["username"])
                .Select(u => new { id = u.Id, username = u.Username, attributes = u.MemberId is null ? null : new Dictionary<string, string[]> { [KeycloakAccounts.MemberAttribute] = [u.MemberId] } }));
        }
        if (path == users)
        {
            var json = JsonDocument.Parse(body).RootElement;
            var user = new User
            {
                Username = json.GetProperty("username").GetString()!, Email = json.GetProperty("email").GetString()!,
                EmailVerified = json.GetProperty("emailVerified").GetBoolean(),
                MemberId = json.GetProperty("attributes").GetProperty(KeycloakAccounts.MemberAttribute)[0].GetString(),
            };
            if (Users.Any(u => u.Username == user.Username || u.Email == user.Email)) return new(HttpStatusCode.Conflict);
            Users.Add(user);
            Creations++;
            if (LoseCreateAnswer) throw new HttpRequestException(HttpRequestError.ResponseEnded);
            return new(HttpStatusCode.Created) { Headers = { Location = new Uri($"http://keycloak.test{users}/{user.Id}") } };
        }

        var found = Users.SingleOrDefault(u => path.StartsWith($"{users}/{u.Id}/"));
        if (found is null) return new(HttpStatusCode.NotFound);
        object role = new { id = "role-1", name = "mitglied" };
        if (path.EndsWith("/role-mappings/realm/available")) return Json(found.Roles.Contains("mitglied") ? [] : new[] { role, new { id = "role-2", name = "praesident" } });
        if (path.EndsWith("/role-mappings/realm/composite")) return Json(found.Roles.Select(r => new { id = "x", name = r }));
        if (path.EndsWith("/role-mappings/realm") && request.Method == HttpMethod.Get) return Json(found.Roles.Select(r => new { id = "x", name = r }));
        if (path.EndsWith("/role-mappings/realm"))
        {
            found.Roles.AddRange(JsonDocument.Parse(body).RootElement.EnumerateArray().Select(r => r.GetProperty("name").GetString()!));
            return new(HttpStatusCode.NoContent);
        }
        if (path.EndsWith("/execute-actions-email") && request.Method == HttpMethod.Put)
        {
            found.Query = request.RequestUri.Query;
            found.Mails.Add(JsonSerializer.Deserialize<string[]>(body)!);
            return new(HttpStatusCode.NoContent);
        }
        return new(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}

[Trait("Category", "Integration")]
public class OnboardingInvitationTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static Task<InvitationRunResult> RunAsync(OnboardingApp app) =>
        app.InScopeAsync((sp, _) => sp.GetRequiredService<LoginInvitations>().InviteDueAsync());

    private static Task<HttpResponseMessage> InviteAsync(OnboardingApp app, Guid id) =>
        app.SendAsync(HttpMethod.Post, $"/api/onboarding/members/{id}/invite", "praesident", sub: "paula");

    private static async Task<string?> LoginAsync(OnboardingApp app, Guid id) =>
        (await app.JsonAsync(HttpMethod.Get, "/api/onboarding", "praesident")).EnumerateArray()
            .Single(e => e.GetProperty("memberId").GetGuid() == id).GetProperty("login").GetString();

    [Fact]
    public async Task The_list_tells_who_cannot_get_a_login_and_rejected_input_is_not_logged_as_an_error()
    {
        await using var app = new OnboardingApp(pg, new FakeKeycloak());
        var (_, anna, bert) = await app.AdmitAsync(household: true);
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == bert!.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Email, "")));

        var list = (await app.JsonAsync(HttpMethod.Get, "/api/onboarding", "praesident")).EnumerateArray()
            .ToDictionary(e => e.GetProperty("memberId").GetGuid(), e => e.GetProperty("hasEmail").GetBoolean());
        Assert.True(list[anna.Id]);
        Assert.False(list[bert!.Id]);

        app.Errors.Entries.Clear(); // the start logs that the test database does not exist yet
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await InviteAsync(app, bert.Id)).StatusCode);
        Assert.Empty(app.Errors.Entries);
    }

    [Fact]
    public async Task New_members_are_invited_once_with_the_member_role_only()
    {
        var kc = new FakeKeycloak();
        await using var app = new OnboardingApp(pg, kc);
        var (_, anna, bert) = await app.AdmitAsync(household: true);
        Assert.Empty(kc.Users); // the admission itself does not call Keycloak
        Assert.Equal("None", await LoginAsync(app, anna.Id));

        Assert.Equal(2, (await RunAsync(app)).Invited);
        Assert.Equal(0, (await RunAsync(app)).Invited);

        Assert.Equal(2, kc.Users.Count); // not the Präsidentin: she has no application
        var a = kc.Users.Single(u => u.Email == "anna@example.org");
        Assert.True(a.EmailVerified);
        Assert.Equal(new[] { "mitglied" }, a.Roles);
        Assert.Equal(new[] { "UPDATE_PASSWORD" }, Assert.Single(a.Mails));
        Assert.Contains("client_id=web-app&redirect_uri=https%3A%2F%2Fapp.example.org%2F", a.Query);
        // The household member's address was never confirmed.
        var b = kc.Users.Single(u => u.Email == "bert@example.org");
        Assert.False(b.EmailVerified);
        Assert.Equal(new[] { "VERIFY_EMAIL", "UPDATE_PASSWORD" }, Assert.Single(b.Mails));

        Assert.Equal("Invited", await LoginAsync(app, anna.Id));
        await app.InScopeAsync(async (_, db) =>
        {
            var link = await db.AccountLinks.SingleAsync(l => l.MemberId == anna.Id);
            Assert.Equal((a.Id, LinkStatus.Confirmed), (link.Subject, link.Status));
            Assert.True(await db.AuditEntries.AnyAsync(e => e.EntityId == link.Id));
        });
        // The account works for self-service without a further confirmation.
        var me = await app.JsonAsync(HttpMethod.Get, "/api/me", "mitglied", sub: b.Id);
        Assert.Equal(bert!.Id, me.GetProperty("member").GetProperty("id").GetGuid());

        // Manual endpoint: resend, no second account.
        Assert.Equal(HttpStatusCode.OK, (await InviteAsync(app, anna.Id)).StatusCode);
        Assert.Equal(2, a.Mails.Count);
        Assert.Equal(2, kc.Creations);
    }

    [Fact]
    public async Task An_address_from_a_paper_form_must_be_verified()
    {
        var kc = new FakeKeycloak();
        await using var app = new OnboardingApp(pg, kc);
        var (_, anna, _) = await app.AdmitAsync(paper: true);
        Assert.Equal(HttpStatusCode.OK, (await InviteAsync(app, anna.Id)).StatusCode);
        Assert.False(Assert.Single(kc.Users).EmailVerified);
        Assert.Contains("VERIFY_EMAIL", kc.Users[0].Mails[0]);
    }

    [Theory]
    [InlineData("anna@example.org", "anna@example.org")]
    [InlineData("anna@example.org", "other@example.org")] // the address is only the username
    [InlineData("someone", "anna@example.org")]
    public async Task An_existing_account_is_neither_linked_nor_changed(string username, string email)
    {
        var kc = new FakeKeycloak();
        kc.Users.Add(new FakeKeycloak.User { Username = username, Email = email });
        await using var app = new OnboardingApp(pg, kc);
        var (_, anna, _) = await app.AdmitAsync();

        Assert.Equal(1, (await RunAsync(app)).AddressTaken);
        Assert.Equal(0, (await RunAsync(app)).AddressTaken); // reported once, not tried again
        Assert.Equal("paula@example.org", Assert.Single(await app.MailsAsync(LoginInvitations.AddressTakenKind)).To);

        var error = await OnboardingApp.ErrorAsync(await InviteAsync(app, anna.Id));
        Assert.Contains("bereits einen Zugang", error);
        Assert.Contains("Verknüpfung anfragen", error);
        var user = Assert.Single(kc.Users);
        Assert.Empty(user.Roles);
        Assert.Empty(user.Mails);
        Assert.Equal("None", await LoginAsync(app, anna.Id));
        await app.InScopeAsync(async (_, db) => Assert.Empty(await db.AccountLinks.ToListAsync()));
    }

    [Theory]
    [InlineData("down")]
    [InlineData("lost-answer")]
    [InlineData("/role-mappings/realm")]
    [InlineData("/execute-actions-email")]
    public async Task A_failed_invitation_continues_later_without_a_duplicate(string failure)
    {
        var kc = new FakeKeycloak { Down = failure == "down", LoseCreateAnswer = failure == "lost-answer", FailOn = failure };
        await using var app = new OnboardingApp(pg, kc);
        var (_, anna, _) = await app.AdmitAsync();

        Assert.Equal(anna.Id, Assert.Single((await RunAsync(app)).Failed));
        if (failure != "lost-answer") Assert.Contains("später", await OnboardingApp.ErrorAsync(await InviteAsync(app, anna.Id)));
        Assert.Equal("None", await LoginAsync(app, anna.Id));

        (kc.Down, kc.LoseCreateAnswer, kc.FailOn) = (false, false, null);
        Assert.Equal(1, (await RunAsync(app)).Invited);
        Assert.Equal(0, (await RunAsync(app)).Invited);
        Assert.Equal(1, kc.Creations);
        var user = Assert.Single(kc.Users);
        Assert.Equal(new[] { "mitglied" }, user.Roles);
        Assert.Single(user.Mails);
        Assert.Equal("Invited", await LoginAsync(app, anna.Id));
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(user.Id, (await db.AccountLinks.SingleAsync()).Subject);
            Assert.Null((await db.SentMails.SingleAsync(s => s.Kind == LoginInvitations.InvitationKind)).Error);
        });
    }

    [Fact]
    public async Task Parallel_invitations_create_one_account()
    {
        var kc = new FakeKeycloak();
        await using var app = new OnboardingApp(pg, kc);
        var (_, anna, _) = await app.AdmitAsync();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => InviteAsync(app, anna.Id)));
        Assert.Equal(1, kc.Creations);
        await app.InScopeAsync(async (_, db) => Assert.Single(await db.AccountLinks.ToListAsync()));
    }

    [Fact]
    public async Task Only_active_members_with_an_address_and_without_a_login_are_invited()
    {
        var kc = new FakeKeycloak();
        await using var app = new OnboardingApp(pg, kc);
        var left = OnboardingApp.Member(10, "Lea", "Weg", "lea@example.org", MemberStatus.Left);
        var noMail = OnboardingApp.Member(11, "Nina", "Ohne", "");
        var linked = OnboardingApp.Member(12, "Vera", "Verknüpft", "vera@example.org");
        var asking = OnboardingApp.Member(13, "Anton", "Anfrage", "anton@example.org");
        await app.InScopeAsync(async (_, db) =>
        {
            db.Members.AddRange(left, noMail, linked, asking);
            db.MembershipApplications.AddRange(new[] { left, noMail, linked, asking }.Select(m =>
                new MembershipApplication { Status = ApplicationStatus.Completed, Email = m.Email, MemberId = m.Id }));
            db.OnboardingItems.Add(new OnboardingItem { MemberId = linked.Id, CreatedAt = app.Clock.Now });
            db.AccountLinks.Add(new AccountLink { Subject = "own", MemberId = linked.Id, Status = LinkStatus.Confirmed });
            db.AccountLinks.Add(new AccountLink { Subject = "asks", MemberId = asking.Id, Status = LinkStatus.Pending });
            await db.SaveChangesAsync();
        });
        var r = await RunAsync(app);
        Assert.Equal((0, 0, 0), (r.Invited, r.AddressTaken, r.Failed.Count));
        Assert.Contains("aktive", await OnboardingApp.ErrorAsync(await InviteAsync(app, left.Id)));
        Assert.Contains("E-Mail", await OnboardingApp.ErrorAsync(await InviteAsync(app, noMail.Id)));
        Assert.Contains("verknüpften Zugang", await OnboardingApp.ErrorAsync(await InviteAsync(app, linked.Id)));
        Assert.Contains("angefragt", await OnboardingApp.ErrorAsync(await InviteAsync(app, asking.Id)));
        Assert.Contains("nicht gefunden", await OnboardingApp.ErrorAsync(await InviteAsync(app, Guid.NewGuid())));
        Assert.Equal("Linked", await LoginAsync(app, linked.Id));
        Assert.Empty(kc.Users);
    }

    [Fact]
    public async Task Without_configuration_the_invitation_is_unavailable_and_nothing_fails()
    {
        await using var app = new OnboardingApp(pg);
        var (_, anna, _) = await app.AdmitAsync();
        Assert.Equal(0, (await RunAsync(app)).Invited);
        Assert.Equal("Unavailable", await LoginAsync(app, anna.Id));
        Assert.Contains("nicht eingerichtet", await OnboardingApp.ErrorAsync(await InviteAsync(app, anna.Id)));
    }
}
