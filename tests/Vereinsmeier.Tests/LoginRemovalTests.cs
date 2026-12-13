using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Tests;

/// <summary>UC-M-07: the app never deletes a login, but nobody can forget it either. All persons are invented.</summary>
[Trait("Category", "Integration")]
public class LoginRemovalTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident", Url = "/api/account-links";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post;

    private static async Task<(Member Member, Guid Link)> FormerAsync(OnboardingApp app, string subject, MemberStatus status = MemberStatus.Left)
    {
        var m = OnboardingApp.Member(7, "Gerda", "Gegangen", "gerda@example.org", status);
        m.EntryDate = new(2020, 1, 1);
        if (status == MemberStatus.Left) (m.ExitDate, m.ExitReason) = (new(2026, 12, 1), ExitReason.Voluntary);
        var link = new AccountLink { Subject = subject, Username = "gerda@example.org", Email = m.Email, MemberId = m.Id, Status = LinkStatus.Confirmed, RequestedAt = app.Clock.Now };
        await app.InScopeAsync((_, db) =>
        {
            db.Members.Add(m);
            db.AccountLinks.Add(link);
            return db.SaveChangesAsync();
        });
        return (m, link.Id);
    }

    private static async Task<List<JsonElement>> ListAsync(OnboardingApp app) => (await app.JsonAsync(Get, $"{Url}/former", P)).EnumerateArray().ToList();
    private static async Task RefusedAsync(OnboardingApp app, string url, string part) => Assert.Contains(part, await OnboardingApp.ErrorAsync(await app.SendAsync(Post, url, P)));

    [Fact]
    public async Task After_an_exit_the_roles_and_after_the_anonymisation_the_account_stay_open_until_a_person_confirms()
    {
        var keycloak = new FakeKeycloak();
        var user = new FakeKeycloak.User { Username = "gerda@example.org", Email = "gerda@example.org" };
        user.Roles.AddRange(["mitglied", "offline_access"]);
        keycloak.Users.Add(user);
        await using var app = new OnboardingApp(pg, keycloak);
        var (member, link) = await FormerAsync(app, user.Id);

        foreach (var (method, path) in new[] { (Get, "former"), (Post, $"{link}/roles-removed"), (Post, $"{link}/deleted"), (Post, $"removals/{link}/confirm") })
            Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(method, $"{Url}/{path}", "kassier")).StatusCode);

        var open = Assert.Single(await ListAsync(app));
        Assert.True(open.GetProperty("open").GetBoolean());
        Assert.Contains("Rollen entziehen", open.GetProperty("text").GetString());
        Assert.Contains("Login „gerda@example.org“", (await app.JsonAsync(Get, $"/api/members/{member.Id}/lifecycle", P)).GetProperty("afterExit")[0].GetString());

        // The login service is only read: as long as it still shows roles, nobody can confirm by mistake.
        await RefusedAsync(app, $"{Url}/{link}/roles-removed", "noch diese Rollen: mitglied");
        await RefusedAsync(app, $"{Url}/{link}/deleted", "gibt es im Anmeldedienst noch");
        user.Roles.Remove("mitglied");
        (await app.SendAsync(Post, $"{Url}/{link}/roles-removed", P)).EnsureSuccessStatusCode();
        await RefusedAsync(app, $"{Url}/{link}/roles-removed", "schon bestätigt");
        var done = Assert.Single(await ListAsync(app));
        Assert.Equal((false, "2026-12-12", "tester"), (done.GetProperty("open").GetBoolean(), done.GetProperty("rolesRemovedOn").GetString(), done.GetProperty("rolesRemovedBy").GetString()));
        Assert.Empty((await app.JsonAsync(Get, $"/api/members/{member.Id}/lifecycle", P)).GetProperty("afterExit").EnumerateArray());

        // The preview says it before the link goes; afterwards the account is an open point without the person.
        app.Clock.Now = new(2035, 1, 1, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal("gerda@example.org", Assert.Single((await app.JsonAsync(Get, "/api/retention/preview", P)).EnumerateArray()).GetProperty("login").GetString());
        await app.InScopeAsync((sp, _) => sp.GetRequiredService<RetentionService>().RunAsync());
        var kept = Assert.Single(await ListAsync(app));
        Assert.Equal((true, false, "gerda@example.org"), (kept.GetProperty("open").GetBoolean(), kept.GetProperty("linked").GetBoolean(), kept.GetProperty("username").GetString()));
        Assert.Equal(JsonValueKind.Null, kept.GetProperty("name").ValueKind);
        Assert.Single(keycloak.Users); // the app deleted nothing there

        var confirm = $"{Url}/removals/{kept.GetProperty("id").GetGuid()}/confirm";
        await RefusedAsync(app, confirm, "gibt es im Anmeldedienst noch");
        keycloak.Users.Clear();
        (await app.SendAsync(Post, confirm, P)).EnsureSuccessStatusCode();
        await RefusedAsync(app, confirm, "schon bestätigt");
        Assert.Empty(await ListAsync(app));
        await app.InScopeAsync(async (sp, db) =>
        {
            var r = await db.LoginRemovals.SingleAsync();
            Assert.Equal((null, null, new DateOnly(2035, 1, 1), "tester"), (r.Subject, r.Username, r.ConfirmedOn!.Value, r.ConfirmedBy));
            var audit = await db.AuditEntries.Where(a => a.Entity == nameof(LoginRemoval)).ToListAsync();
            Assert.Equal(["Added", "Modified"], audit.OrderBy(a => a.Id).Select(a => a.Action));
            Assert.All(audit, a => { Assert.DoesNotContain("gerda", a.Changes); Assert.DoesNotContain(user.Id, a.Changes); });

            app.Clock.Now = app.Clock.Now.AddMonths((await PrivacySettingsService.LoadAsync(db)).RequestRetentionMonths);
            Assert.Equal(1, await sp.GetServices<IDailyMemberJob>().OfType<DataRequestDeletionJob>().Single().RunAsync());
            Assert.Empty(await db.LoginRemovals.ToListAsync());
        });
    }

    [Fact]
    public async Task An_erasure_names_the_login_first_and_keeps_it_as_an_open_point()
    {
        await using var app = new OnboardingApp(pg); // no access to a login service: the word of the person counts
        var (member, _) = await FormerAsync(app, "u-gerda");
        var request = await app.InScopeAsync(async (_, db) =>
        {
            var r = new DataSubjectRequest { Kind = RequestKind.Erasure, ReceivedOn = new(2026, 12, 10), MemberId = member.Id, Name = "Gerda Gegangen", Email = member.Email, IdentityCheckedOn = new(2026, 12, 11), IdentityCheckedBy = "tester", IdentityMethod = "Ausweis" };
            db.DataSubjectRequests.Add(r);
            await db.SaveChangesAsync();
            return r.Id;
        });
        var manual = (await app.JsonAsync(Get, $"/api/privacy/requests/{request}/erasure", P)).GetProperty("manual").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Contains(manual, x => x.StartsWith("Login „gerda@example.org“ im Anmeldedienst löschen"));
        await app.JsonAsync(Post, $"/api/privacy/requests/{request}/erasure", P, new { member = true });
        var kept = Assert.Single(await ListAsync(app));
        Assert.Equal("Anonymised", kept.GetProperty("reason").GetString());
        (await app.SendAsync(Post, $"{Url}/removals/{kept.GetProperty("id").GetGuid()}/confirm", P)).EnsureSuccessStatusCode();
        Assert.Empty(await ListAsync(app));
    }

    [Fact]
    public async Task An_account_deleted_right_after_the_exit_is_done_and_the_one_of_an_active_member_is_not_listed()
    {
        await using var app = new OnboardingApp(pg);
        var (member, link) = await FormerAsync(app, "u-gerda", MemberStatus.Active);
        Assert.Empty(await ListAsync(app));
        await RefusedAsync(app, $"{Url}/{link}/deleted", "keinen Login eines ehemaligen Mitglieds");
        await RefusedAsync(app, $"{Url}/{link}/roles-removed", "keinen Login eines ehemaligen Mitglieds");
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == member.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MemberStatus.Left)));
        (await app.SendAsync(Post, $"{Url}/{link}/deleted", P)).EnsureSuccessStatusCode();
        Assert.Empty(await ListAsync(app));
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Empty(await db.AccountLinks.ToListAsync());
            Assert.Equal((LoginRemovalReason.Former, new DateOnly(2026, 12, 12), null), (await db.LoginRemovals.Select(r => new { r.Reason, r.ConfirmedOn, r.Username }).SingleAsync()) is var r ? (r.Reason, r.ConfirmedOn!.Value, r.Username) : default);
        });
    }
}
