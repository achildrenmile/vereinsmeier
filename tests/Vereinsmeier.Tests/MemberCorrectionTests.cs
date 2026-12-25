using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Tests;

/// <summary>UC-M-06, UC-P-03: the Präsidium corrects the data of a member. All people are invented.</summary>
[Trait("Category", "Integration")]
public class MemberCorrectionTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post;

    private static async Task<Member> AnnaAsync(OnboardingApp app, bool login = false, string? requested = null)
    {
        var anna = OnboardingApp.Member(5, "Anna", "Mustefrau", "anna@example.org");
        (anna.Street, anna.PostalCode, anna.City, anna.BirthDate) = ("Testweg 1", "8010", "Graz", new(1990, 5, 1));
        await app.InScopeAsync((_, db) =>
        {
            db.Members.Add(anna);
            if (login) db.AccountLinks.Add(new() { Subject = "anna", Username = "anna", Email = anna.Email, MemberId = anna.Id, Status = LinkStatus.Confirmed, RequestedEmail = requested });
            return db.SaveChangesAsync();
        });
        return anna;
    }

    private static async Task<Dictionary<string, object?>> InputAsync(OnboardingApp app, Guid id, string reason, params (string Field, object? Value)[] changes)
    {
        var data = (await app.JsonAsync(Get, $"/api/members/{id}/data", P)).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
        data["reason"] = reason;
        foreach (var (field, value) in changes) data[field] = value;
        return data;
    }

    private static async Task<HttpResponseMessage> CorrectAsync(OnboardingApp app, Guid id, string reason, params (string Field, object? Value)[] changes) =>
        await app.SendAsync(Post, $"/api/members/{id}/data", P, await InputAsync(app, id, reason, changes));

    [Fact]
    public async Task A_correction_needs_a_reason_and_is_recorded_with_the_changed_fields()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await AnnaAsync(app);
        Assert.Contains("Begründung", await OnboardingApp.ErrorAsync(await CorrectAsync(app, anna.Id, " ", ("city", "Wien"))));
        Assert.Contains("nichts geändert", await OnboardingApp.ErrorAsync(await CorrectAsync(app, anna.Id, "Umzug")));
        Assert.Contains("Nachname", await OnboardingApp.ErrorAsync(await CorrectAsync(app, anna.Id, "Tippfehler", ("lastName", ""))));
        Assert.Contains("Geburtsdatum", await OnboardingApp.ErrorAsync(await CorrectAsync(app, anna.Id, "Tippfehler", ("birthDate", "2027-01-01"))));
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Post, $"/api/members/{anna.Id}/data", "kassier", new { reason = "x" })).StatusCode);

        (await CorrectAsync(app, anna.Id, "Tippfehler im Antrag, laut Ausweis", ("lastName", "Musterfrau"), ("birthDate", "1990-05-10"), ("phone", "+43 660 0000000"))).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (_, db) =>
        {
            var m = await db.Members.SingleAsync();
            Assert.Equal(("Musterfrau", new DateOnly(1990, 5, 10), "Graz"), (m.LastName, m.BirthDate!.Value, m.City));
            var c = await db.MemberCorrections.SingleAsync();
            Assert.Equal(["LastName", "BirthDate", "Phone"], c.Fields);
            Assert.Equal("Tippfehler im Antrag, laut Ausweis", c.Reason);
            Assert.DoesNotContain(await db.AuditEntries.Select(a => a.Changes).ToListAsync(), a => a.Contains("laut Ausweis"));
            Assert.True(await db.AuditEntries.AnyAsync(a => a.Entity == nameof(MemberCorrection) && a.EntityId == c.Id));
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
        var history = (await app.JsonAsync(Get, $"/api/members/{anna.Id}/data", P)).GetProperty("history");
        Assert.Equal(["Nachname", "Geburtsdatum", "Telefon"], history[0].GetProperty("fields").EnumerateArray().Select(f => f.GetString()!));
    }

    [Fact]
    public async Task Nobody_overwrites_a_correction_they_have_not_seen()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await AnnaAsync(app);
        var (first, second) = (await InputAsync(app, anna.Id, "Umzug", ("city", "Wien")), await InputAsync(app, anna.Id, "Tippfehler", ("lastName", "Musterfrau")));
        var results = await Task.WhenAll(app.SendAsync(Post, $"/api/members/{anna.Id}/data", P, first), app.SendAsync(Post, $"/api/members/{anna.Id}/data", P, second));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], results.Select(r => r.StatusCode).Order());
        Assert.Equal(1, await app.InScopeAsync((_, db) => db.MemberCorrections.CountAsync()));
    }

    [Fact]
    public async Task A_new_email_follows_the_rules_of_linked_logins()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await AnnaAsync(app, login: true);
        await app.InScopeAsync((_, db) => { db.Members.Add(OnboardingApp.Member(6, "Bert", "Beispiel", "Bert@example.org")); return db.SaveChangesAsync(); });
        Assert.Contains("gibt es bereits", await OnboardingApp.ErrorAsync(await CorrectAsync(app, anna.Id, "Neue Adresse", ("email", "bert@example.org"))));
        Assert.Contains("nicht gelöscht", await OnboardingApp.ErrorAsync(await CorrectAsync(app, anna.Id, "Neue Adresse", ("email", ""))));

        (await CorrectAsync(app, anna.Id, "Neue Adresse", ("email", "anna.neu@example.org"))).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal("anna.neu@example.org", (await db.Members.SingleAsync(m => m.Id == anna.Id)).Email);
            var link = await db.AccountLinks.SingleAsync();
            Assert.Equal((LinkStatus.Confirmed, "anna", anna.Id), (link.Status, link.Subject, link.MemberId!.Value));
            link.RequestedEmail = "anna.wunsch@example.org";
            await db.SaveChangesAsync();
        });
        Assert.Contains("selbst eine neue", await OnboardingApp.ErrorAsync(await CorrectAsync(app, anna.Id, "Neue Adresse", ("email", "anna.drei@example.org"))));
    }

    [Fact]
    public async Task Minutes_closed_before_names_were_kept_still_show_the_old_name()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await AnnaAsync(app);
        var closed = new Meeting { Body = ResolutionBody.GeneralAssembly, StartsAt = new(2026, 11, 1, 18, 0, 0, TimeSpan.Zero), ClosedAt = new(2026, 11, 2, 18, 0, 0, TimeSpan.Zero), Minutes = "Text", PresentMemberIds = [anna.Id] };
        await app.InScopeAsync((_, db) => { db.Meetings.Add(closed); return db.SaveChangesAsync(); });
        (await CorrectAsync(app, anna.Id, "Heirat", ("lastName", "Neuname"))).EnsureSuccessStatusCode();
        var present = (await app.JsonAsync(Get, $"/api/meetings/{closed.Id}/detail", P)).GetProperty("present");
        Assert.Equal("Anna Mustefrau", Assert.Single(present.EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task The_anonymisation_removes_the_reasons()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await AnnaAsync(app);
        (await CorrectAsync(app, anna.Id, "Umzug nach Wien", ("city", "Wien"))).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (sp, db) =>
        {
            var m = await db.Members.SingleAsync();
            (m.Status, m.ExitDate, m.ExitReason) = (MemberStatus.Left, new(2026, 12, 12), ExitReason.Voluntary);
            await db.SaveChangesAsync();
            await using var tx = await db.Database.BeginTransactionAsync();
            await sp.GetRequiredService<RetentionService>().AnonymiseNowAsync(anna.Id);
            await tx.CommitAsync();
        });
        Assert.Equal(0, await app.InScopeAsync((_, db) => db.MemberCorrections.CountAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(Get, $"/api/members/{anna.Id}/data", P)).StatusCode);
    }
}
