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
    public async Task The_export_contains_staged_records_of_the_person_and_only_names_the_doubtful_ones_to_the_praesidium()
    {
        await using var app = new OnboardingApp(pg);
        var ids = await StageAsync(app, TakeoverSourceKind.MemberList,
            Person("Nina", "Niemand", "Nina@example.org", "+43660111111"), Person("Otto", "Niemand", "nina@example.org", "+43660222222"), Person("Nina", "Niemand", phone: "+43660333333"));
        var merged = await StageAsync(app, TakeoverSourceKind.ChatGroup,
            new() { [TakeoverField.DisplayName] = "Niemand Nina", [TakeoverField.Phone] = "+43660444444" }, new() { [TakeoverField.DisplayName] = "Gustav Anders", [TakeoverField.Phone] = "+43660555555" });
        foreach (var m in merged) await ChangeAsync(app, m, p => (p.MergedIntoId, p.MergedAt) = (ids[0], app.Clock.Now));
        await ChangeAsync(app, ids[0], p => p.Note = "Streng geheim");

        var url = await RequestAsync(app, "Access", "Nina Niemand", "nina@example.org");
        var export = JsonDocument.Parse(await (await app.SendAsync(Get, $"{url}/export", P)).Content.ReadAsStringAsync()).RootElement;
        var staged = Assert.Single(export.GetProperty("data").GetProperty("applications").GetProperty("takeover").EnumerateArray());
        Assert.Equal(["Mitgliederliste", "Chatgruppe"], staged.GetProperty("records").EnumerateArray().Select(r => S(r, "source")));
        Assert.True(export.GetProperty("data").GetProperty("internalNotes").GetProperty("exist").GetBoolean());
        var text = export.GetRawText();
        Assert.Contains("+43660111111", text);
        Assert.Contains("+43660444444", text);
        Assert.All(new[] { "Otto", "+43660222222", "+43660333333", "Gustav", "+43660555555", "geheim" }, hidden => Assert.DoesNotContain(hidden, text));

        var hints = await app.JsonAsync(Get, $"{url}/hints", P);
        Assert.Equal(["Otto Niemand in der Übernahme"], List(hints, "others"));
        Assert.Equal(2, List(hints, "unclear").Count);
        Assert.Contains(List(hints, "unclear"), h => h!.Contains("ohne diese E-Mail-Adresse"));
        Assert.Contains(List(hints, "unclear"), h => h!.Contains("Gustav Anders"));
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Get, $"{url}/hints", "kassier")).StatusCode);
    }

    [Fact]
    public async Task An_account_without_a_name_counts_only_if_nobody_else_uses_the_address()
    {
        await using var app = new OnboardingApp(pg);
        await StageAsync(app, TakeoverSourceKind.WebsiteAccounts, new Dictionary<TakeoverField, string> { [TakeoverField.Username] = "nixe77", [TakeoverField.Email] = "nina@example.org" });
        var url = await RequestAsync(app, "Access", "Nina Niemand", "nina@example.org");
        async Task<string> ExportAsync() => await (await app.SendAsync(Get, $"{url}/export", P)).Content.ReadAsStringAsync();
        Assert.Contains("nixe77", await ExportAsync());
        await StageAsync(app, TakeoverSourceKind.MemberList, Person("Otto", "Niemand", "nina@example.org"));
        Assert.DoesNotContain("nixe77", await ExportAsync());
        Assert.Equal(2, List(await app.JsonAsync(Get, $"{url}/hints", P), "others").Count);
    }

    [Fact]
    public async Task An_erasure_empties_the_staged_records_that_were_chosen_and_nothing_else()
    {
        await using var app = new OnboardingApp(pg);
        var ids = await StageAsync(app, TakeoverSourceKind.MemberList, Person("Nina", "Niemand", "nina@example.org"), Person("Otto", "Niemand", "nina@example.org"), Person("Nina", "Niemand"));
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(Post, $"/api/takeover/persons/{ids[0]}/link", P)).StatusCode);
        Assert.Single(await app.MailsAsync(TakeoverCompletion.CompletionKind));
        var url = await RequestAsync(app, "Erasure", "Nina Niemand", "nina@example.org") + "/erasure";

        var preview = await app.JsonAsync(Get, url, P);
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("takeover").GetProperty("blocker").ValueKind);
        Assert.Single(List(preview, "unclear"));
        Assert.Contains("wähle aus", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, url, P, new { member = false })));
        Assert.All(await DataAsync(app), d => Assert.Contains("Niemand", d.Value));

        var answer = S(await app.JsonAsync(Post, url, P, new { member = false, takeover = true }), "answerText")!;
        Assert.Contains("Angaben aus früheren Listen", answer);
        Assert.Contains("Prüfwerte (Hash) der Einträge aus früheren Listen (bis 12.03.2027)", answer);
        Assert.DoesNotContain("[bitte ergänzen", answer);
        var data = await DataAsync(app);
        Assert.Equal("{}", data[ids[0]]);
        Assert.Contains("Otto", data[ids[1]]);
        Assert.Contains("Nina", data[ids[2]]);
        Assert.Empty(await app.MailsAsync(TakeoverCompletion.CompletionKind));
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(0, await db.TakeoverInvitations.CountAsync());
            Assert.Equal(TakeoverStatus.Done, (await db.TakeoverPersons.SingleAsync(p => p.Id == ids[0])).Status);
            Assert.DoesNotContain(await db.AuditEntries.ToListAsync(), a => a.Changes.Contains("nina@example.org") || a.Changes.Contains("Niemand"));
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Anonymising_a_member_removes_the_linked_staged_records(bool onRequest)
    {
        await using var app = new OnboardingApp(pg);
        var (_, anna, _) = await app.AdmitAsync();
        // Another address and name in the old list, but linked to the member by a person.
        var ids = await StageAsync(app, TakeoverSourceKind.MemberList, Person("Anna", "Musterfrau", "alt@example.org", "+43660111111"), Person("Anna", "Musterfrau", "x@example.org"), Person("Otto", "Anders"));
        await ChangeAsync(app, ids[0], p => p.MemberId = anna.Id);
        await ChangeAsync(app, ids[1], p => (p.Status, p.MemberId) = (TakeoverStatus.Done, anna.Id));
        var export = await (await app.SendAsync(Get, await RequestAsync(app, "Access", memberId: anna.Id) + "/export", P)).Content.ReadAsStringAsync();
        Assert.Contains("+43660111111", export);
        await app.InScopeAsync(async (_, db) =>
        {
            db.DataSubjectRequests.RemoveRange(await db.DataSubjectRequests.ToListAsync());
            var m = await db.Members.SingleAsync(x => x.Id == anna.Id);
            (m.Status, m.ExitDate) = (MemberStatus.Left, new DateOnly(onRequest ? 2026 : 2020, 12, 12));
            m.EntryDate = new DateOnly(2019, 1, 1);
            await db.SaveChangesAsync();
        });
        if (onRequest)
        {
            var answer = S(await app.JsonAsync(Post, await RequestAsync(app, "Erasure", memberId: anna.Id) + "/erasure", P, new { member = true }), "answerText")!;
            Assert.Contains("Angaben aus früheren Listen", answer);
        }
        else await app.InScopeAsync((sp, _) => sp.GetRequiredService<RetentionService>().RunAsync());

        await app.InScopeAsync(async (_, db) =>
        {
            Assert.NotNull((await db.Members.SingleAsync(m => m.Id == anna.Id)).AnonymisedAt);
            Assert.False(await db.TakeoverPersons.AnyAsync(p => p.MemberId != null));
        });
        var data = await DataAsync(app);
        Assert.Equal("{}", data[ids[0]]);
        Assert.Contains("Otto", data[ids[2]]);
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
    public async Task The_record_and_the_public_information_name_the_takeover_with_its_period()
    {
        await using var app = new OnboardingApp(pg);
        var club = new ClubOptions();
        club.Takeover.RetentionDays = 33;
        Assert.Contains("33 Tage nach dem letzten Import", RetentionPeriods.For(ProcessingTemplates.Takeover, club, new()));
        await app.JsonAsync(Post, "/api/privacy/record/templates", P);
        var text = S(await app.JsonAsync(Get, "/api/privacy/information/draft", P), "text")!;
        Assert.Contains("Übernahme bestehender Mitgliederdaten\nZweck: Einmalige Zusammenführung", text);
        Assert.Contains("90 Tage nach dem letzten Import", text);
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
