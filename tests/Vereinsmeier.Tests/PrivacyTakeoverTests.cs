using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Tests;

/// <summary>The staging area of the takeover (UC-T) in the data protection module. All persons are invented.</summary>
[Trait("Category", "Integration")]
public class PrivacyTakeoverTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post;

    private static string? S(JsonElement e, string name) => e.GetProperty(name).GetString();
    private static List<string?> List(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().Select(x => x.GetString()).ToList();

    /// <summary>One staged person per entry, all from the same kind of source.</summary>
    private static Task<List<Guid>> StageAsync(OnboardingApp app, TakeoverSourceKind kind, params Dictionary<TakeoverField, string>[] rows) => app.InScopeAsync(async (_, db) =>
    {
        var source = new TakeoverSource { Kind = kind, Name = "Liste", CreatedAt = app.Clock.Now, LastImportAt = app.Clock.Now };
        db.TakeoverSources.Add(source);
        var persons = new List<Guid>();
        foreach (var data in rows)
        {
            var p = new TakeoverPerson { CreatedAt = app.Clock.Now };
            var key = TakeoverValues.Hash(source.Id.ToString(), p.Id.ToString());
            db.TakeoverPersons.Add(p);
            db.TakeoverRows.Add(new() { SourceId = source.Id, PersonId = p.Id, KeyHash = key, NaturalKeyHash = key, ContentHash = "x", Data = TakeoverValues.Write(data), ImportedAt = app.Clock.Now });
            persons.Add(p.Id);
        }
        await db.SaveChangesAsync();
        return persons;
    });

    private static Dictionary<TakeoverField, string> Person(string first, string last, string? email = null, string? phone = null)
    {
        var d = new Dictionary<TakeoverField, string> { [TakeoverField.FirstName] = first, [TakeoverField.LastName] = last };
        if (email is not null) d[TakeoverField.Email] = email;
        if (phone is not null) d[TakeoverField.Phone] = phone;
        return d;
    }

    private static Task ChangeAsync(OnboardingApp app, Guid person, Action<TakeoverPerson> change) => app.InScopeAsync(async (_, db) =>
    {
        change(await db.TakeoverPersons.SingleAsync(p => p.Id == person));
        await db.SaveChangesAsync();
    });

    private static Task<Dictionary<Guid, string>> DataAsync(OnboardingApp app) =>
        app.InScopeAsync((_, db) => db.TakeoverRows.AsNoTracking().ToDictionaryAsync(r => r.PersonId, r => r.Data));

    private static async Task<string> RequestAsync(OnboardingApp app, string kind, string? name = null, string? email = null, Guid? memberId = null)
    {
        var id = (await app.JsonAsync(Post, "/api/privacy/requests", P, new { kind, receivedOn = "2026-12-12", memberId, name, email })).GetProperty("id").GetGuid();
        await app.JsonAsync(Post, $"/api/privacy/requests/{id}/identity", P, new { method = "Rückfrage" });
        return $"/api/privacy/requests/{id}";
    }

    [Fact]
    public async Task The_personal_link_stores_the_version_of_the_privacy_information_that_was_shown()
    {
        await using var app = new OnboardingApp(pg);
        await app.JsonAsync(Post, "/api/privacy/information", P, new { text = "Erste Fassung" });
        var id = (await StageAsync(app, TakeoverSourceKind.MemberList, Person("Nina", "Niemand", "nina@example.org")))[0];
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(Post, $"/api/takeover/persons/{id}/link", P)).StatusCode);
        var token = Regex.Match(Assert.Single(await app.MailsAsync(TakeoverCompletion.CompletionKind)).Body, "#token=([A-Za-z0-9_-]{43})").Groups[1].Value;
        async Task<JsonElement> OpenAsync() => JsonDocument.Parse(await (await app.SendAsync(Post, "/api/takeover-completion/open", null, new { token })).Content.ReadAsStringAsync()).RootElement;
        Task<HttpResponseMessage> SubmitAsync(JsonElement shown) => app.SendAsync(Post, "/api/takeover-completion/submit", null, new
        {
            token, firstName = "Nina", lastName = "Niemand", email = "nina@example.org", birthDate = "1985-02-01", street = "Testweg 1", postalCode = "9020", city = "Testort",
            statutesAccepted = true, privacyAccepted = true, photoConsent = true, textVersion = S(shown, "textVersion"), privacyInformation = shown.GetProperty("privacyInformation").GetInt32(),
        });

        var first = await OpenAsync();
        Assert.Contains("/datenschutzinformation/1", first.GetRawText());
        // A new version is published while the form is open.
        await app.JsonAsync(Post, "/api/privacy/information", P, new { text = "Zweite Fassung" });
        Assert.Contains("inzwischen geändert", await OnboardingApp.ErrorAsync(await SubmitAsync(first)));
        Assert.Equal(HttpStatusCode.OK, (await SubmitAsync(await OpenAsync())).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(Post, $"/api/takeover/persons/{id}/review", P, new { accept = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(HttpMethod.Put, $"/api/takeover/persons/{id}/decision", P, new { status = "Member" })).StatusCode);
        var stamp = S(await app.JsonAsync(Post, "/api/takeover/preview", P, new { }), "stamp");
        Assert.Equal(1, (await app.JsonAsync(Post, "/api/takeover/execute", P, new { stamp })).GetProperty("created").GetInt32());
        await app.InScopeAsync(async (_, db) =>
        {
            var given = await db.Declarations.AsNoTracking().ToDictionaryAsync(d => d.Kind, d => d.PrivacyInformationNumber);
            Assert.Equal(2, given[DeclarationKind.Privacy]);
            Assert.Null(given[DeclarationKind.Photo]);
        });
    }

    [Fact]
    public async Task A_running_takeover_does_not_hold_up_the_breach_register()
    {
        await using var app = new OnboardingApp(pg);
        await app.InScopeAsync(async (_, db) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await TakeoverModel.LockAsync(db, default);
            await app.JsonAsync(Post, "/api/privacy/breaches", "kassier", new { title = "Fehlversand", description = "Liste", knownAt = "2026-12-11T18:00" }).WaitAsync(TimeSpan.FromSeconds(20));
        });
    }
}
