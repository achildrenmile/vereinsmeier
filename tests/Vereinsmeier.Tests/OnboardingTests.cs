using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>The API with test authentication, an own database, a fixed clock and (optionally) a fake Keycloak.</summary>
/// <summary>Collects everything logged as an error.</summary>
internal sealed class ErrorLog : Microsoft.Extensions.Logging.ILoggerProvider, Microsoft.Extensions.Logging.ILogger
{
    public System.Collections.Concurrent.ConcurrentQueue<string> Entries { get; } = new();
    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => level >= Microsoft.Extensions.Logging.LogLevel.Error;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? ex, Func<TState, Exception?, string> text)
    {
        if (IsEnabled(level)) Entries.Enqueue(text(state, ex));
    }
    public void Dispose() { }
}

internal sealed class OnboardingApp : WebApplicationFactory<Program>
{
    private readonly string connection;
    private readonly HttpMessageHandler? keycloak;
    public ErrorLog Errors { get; } = new();
    public FixedClock Clock { get; } = new(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero));

    public OnboardingApp(PostgresFixture pg, HttpMessageHandler? keycloak = null)
    {
        connection = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "n" + Guid.NewGuid().ToString("N") }.ConnectionString;
        this.keycloak = keycloak;
    }

    protected override void ConfigureWebHost(IWebHostBuilder b)
    {
        b.UseSetting("ConnectionStrings:Db", connection);
        b.UseSetting("VM_ROLE", "api");
        b.UseSetting("Db:MigrateOnStart", "true");
        b.UseSetting("Club:Iban", "AT611904300234573201");
        b.UseSetting("PublicUrl", "https://app.example.org");
        if (keycloak is not null)
        {
            b.UseSetting("Identity:BaseUrl", "http://keycloak.test");
            b.UseSetting("Identity:Realm", "musterverein");
            b.UseSetting("Identity:ClientId", "invitations");
            b.UseSetting("Identity:ClientSecret", FakeKeycloak.Secret);
            b.UseSetting("Identity:AppClientId", "web-app");
        }
        b.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(Clock);
            s.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(Errors);
            if (keycloak is not null) s.AddHttpClient(nameof(ILoginAccounts)).ConfigurePrimaryHttpMessageHandler(() => keycloak);
            s.AddAuthentication(o =>
            {
                o.DefaultAuthenticateScheme = "test";
                o.DefaultChallengeScheme = "test";
            }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { });
        });
    }

    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, VereinsDb, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<VereinsDb>());
    }

    public Task InScopeAsync(Func<IServiceProvider, VereinsDb, Task> work) =>
        InScopeAsync(async (sp, db) =>
        {
            await work(sp, db);
            return 0;
        });

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? roles, object? body = null, string? sub = null)
    {
        var r = new HttpRequestMessage(method, url);
        if (roles is not null) r.Headers.Add("X-Test-Roles", roles);
        if (sub is not null) r.Headers.Add("X-Test-Sub", sub);
        if (body is not null) r.Content = JsonContent.Create(body);
        return CreateClient().SendAsync(r);
    }

    public async Task<JsonElement> JsonAsync(HttpMethod method, string url, string roles, object? body = null, string? sub = null)
    {
        var res = await SendAsync(method, url, roles, body, sub);
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    public static async Task<string> ErrorAsync(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    }

    public static Member Member(int number, string first, string last, string email, MemberStatus status = MemberStatus.Active) => new()
    {
        Number = number, FirstName = first, LastName = last, Email = email, Status = status,
        AppliedOn = new DateOnly(2026, 12, 1), EntryDate = new DateOnly(2026, 12, 12),
    };

    /// <summary>A Präsidentin, then an effective admission of Anna (and Bert as household member) including the follow-up.</summary>
    public async Task<(MembershipApplication Application, Member Anna, Member? Bert)> AdmitAsync(string? course = null, decimal courseFee = 50m,
        bool household = false, string? decidedBy = "entscheidung@example.org", bool paper = false)
    {
        var anna = Member(2, "Anna", "Musterfrau", "anna@example.org");
        anna.CallSign = "OE0TST";
        var bert = household ? Member(3, "Bert", "Musterfrau", "bert@example.org") : null;
        var application = new MembershipApplication
        {
            Status = ApplicationStatus.Completed, FirstName = "Anna", LastName = "Musterfrau", Email = "Anna@example.org", Paper = paper,
            SubmittedAt = Clock.Now, ConfirmedAt = paper ? null : Clock.Now, DecidedByEmail = decidedBy, CourseName = course,
            CourseFee = course is null ? 0 : courseFee, MemberId = anna.Id, FeeCategory = "single",
        };
        if (bert is not null) application.Household.Add(new ApplicationPerson { FirstName = "Bert", LastName = "Musterfrau", MemberId = bert.Id });
        await InScopeAsync(async (sp, db) =>
        {
            var paula = Member(1, "Paula", "Beispiel", "paula@example.org");
            paula.PraesidiumFunction = "Präsidentin";
            db.Members.Add(paula);
            await db.SaveChangesAsync();
            db.Members.AddRange(new[] { anna, bert }.OfType<Member>());
            db.MembershipApplications.Add(application);
            await sp.GetRequiredService<IAdmissionFollowUp>().AdmittedAsync(application, new[] { anna, bert }.OfType<Member>().ToList());
            await db.SaveChangesAsync();
        });
        return (application, anna, bert);
    }

    public Task<List<OutboxMail>> MailsAsync(string kind) =>
        InScopeAsync((_, db) => db.OutboxMails.AsNoTracking().Where(m => m.Kind == kind).OrderBy(m => m.To).ToListAsync());

    public Task<int> RemindAsync() =>
        InScopeAsync((sp, _) => sp.GetServices<IDailyMemberJob>().OfType<OnboardingReminderJob>().Single().RunAsync());
}

[Trait("Category", "Integration")]
public class OnboardingTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static JsonElement Item(JsonElement entry, string kind) =>
        entry.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == kind);

    [Fact]
    public async Task Without_course_every_new_member_gets_the_Telegram_item_and_the_decider_the_list()
    {
        await using var app = new OnboardingApp(pg);
        var (_, anna, bert) = await app.AdmitAsync(household: true);

        var list = (await app.JsonAsync(HttpMethod.Get, "/api/onboarding", "praesident")).EnumerateArray().ToList();
        Assert.Equal(new[] { anna.Id, bert!.Id }.Order(), list.Select(e => e.GetProperty("memberId").GetGuid()).Order());
        Assert.All(list, e =>
        {
            Assert.Equal("TelegramGroup", Assert.Single(e.GetProperty("items").EnumerateArray()).GetProperty("kind").GetString());
            Assert.False(Item(e, "TelegramGroup").GetProperty("blocked").GetBoolean());
            Assert.Equal(JsonValueKind.Null, e.GetProperty("courseName").ValueKind);
            Assert.Equal("Unavailable", e.GetProperty("login").GetString());
        });

        var mail = Assert.Single(await app.MailsAsync(OnboardingFollowUp.ListKind));
        Assert.Equal("entscheidung@example.org", mail.To);
        Assert.Contains("Anna Musterfrau (OE0TST)", mail.Body);
        Assert.Contains("Bert Musterfrau", mail.Body);
        Assert.Contains("https://app.example.org/", mail.Body);
        Assert.DoesNotContain("Kurs", mail.Body);
    }

    [Fact]
    public async Task Without_a_decider_address_the_list_goes_to_the_Praesident()
    {
        await using var app = new OnboardingApp(pg);
        await app.AdmitAsync(decidedBy: null);
        Assert.Equal("paula@example.org", Assert.Single(await app.MailsAsync(OnboardingFollowUp.ListKind)).To);
    }

    [Fact]
    public async Task Course_items_are_blocked_until_the_course_fee_is_paid()
    {
        await using var app = new OnboardingApp(pg);
        var (application, _, _) = await app.AdmitAsync(course: "Testkurs");
        Assert.Contains("erst nach Zahlung", Assert.Single(await app.MailsAsync(OnboardingFollowUp.ListKind)).Body);

        async Task<JsonElement> EntryAsync() => (await app.JsonAsync(HttpMethod.Get, "/api/onboarding", "vizepraesident")).EnumerateArray().Single();
        var entry = await EntryAsync();
        Assert.Equal("Testkurs", entry.GetProperty("courseName").GetString());
        Assert.True(Item(entry, "CourseTelegram").GetProperty("blocked").GetBoolean());
        Assert.True(Item(entry, "CourseWebsite").GetProperty("blocked").GetBoolean());
        var website = Item(entry, "CourseWebsite").GetProperty("id").GetGuid();
        Assert.Contains("Kursgebühr", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, $"/api/onboarding/items/{website}/done", "praesident")));

        await app.InScopeAsync(async (_, db) =>
        {
            (await db.MembershipApplications.SingleAsync(a => a.Id == application.Id)).CourseFeePaidOn = new DateOnly(2026, 12, 12);
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(HttpMethod.Post, $"/api/onboarding/items/{website}/done", "praesident", sub: "paula")).StatusCode);
        // A second click keeps the first person.
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(HttpMethod.Post, $"/api/onboarding/items/{website}/done", "praesident", sub: "other")).StatusCode);
        var item = Item(await EntryAsync(), "CourseWebsite");
        Assert.False(item.GetProperty("blocked").GetBoolean());
        Assert.Equal("paula", item.GetProperty("doneBy").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(HttpMethod.Post, $"/api/onboarding/items/{website}/reopen", "praesident")).StatusCode);
        Assert.Equal(JsonValueKind.Null, Item(await EntryAsync(), "CourseWebsite").GetProperty("doneAt").ValueKind);
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(2, await db.AuditEntries.CountAsync(a => a.EntityId == website && a.Action == "Modified"));
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }

    [Fact]
    public async Task Finished_lists_disappear_after_30_days()
    {
        await using var app = new OnboardingApp(pg);
        await app.AdmitAsync();
        var id = Item((await app.JsonAsync(HttpMethod.Get, "/api/onboarding", "praesident")).EnumerateArray().Single(), "TelegramGroup").GetProperty("id").GetGuid();
        await app.SendAsync(HttpMethod.Post, $"/api/onboarding/items/{id}/done", "praesident");
        app.Clock.Now = app.Clock.Now.AddDays(29);
        Assert.Single((await app.JsonAsync(HttpMethod.Get, "/api/onboarding", "praesident")).EnumerateArray());
        app.Clock.Now = app.Clock.Now.AddDays(2);
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/onboarding", "praesident")).EnumerateArray());
    }

    [Fact]
    public async Task The_reminder_goes_once_after_three_days_to_the_decider_and_the_Praesident()
    {
        await using var app = new OnboardingApp(pg);
        await app.AdmitAsync();
        app.Clock.Now = app.Clock.Now.AddDays(2);
        Assert.Equal(0, await app.RemindAsync());
        app.Clock.Now = app.Clock.Now.AddDays(1);
        Assert.Equal(1, await app.RemindAsync());
        Assert.Equal(0, await app.RemindAsync());
        app.Clock.Now = app.Clock.Now.AddDays(10);
        Assert.Equal(0, await app.RemindAsync());

        var mails = await app.MailsAsync(OnboardingReminderJob.ReminderKind);
        Assert.Equal(new[] { "entscheidung@example.org", "paula@example.org" }, mails.Select(m => m.To));
        Assert.All(mails, m => Assert.Contains("Telegram-Gruppe", m.Body));
    }

    [Fact]
    public async Task No_reminder_for_finished_or_blocked_items_but_one_after_the_course_is_paid()
    {
        await using var app = new OnboardingApp(pg);
        var (application, _, _) = await app.AdmitAsync(course: "Testkurs");
        await app.InScopeAsync(async (_, db) =>
        {
            var telegram = await db.OnboardingItems.SingleAsync(i => i.Kind == OnboardingKind.TelegramGroup);
            telegram.DoneAt = app.Clock.Now;
            await db.SaveChangesAsync();
        });
        app.Clock.Now = app.Clock.Now.AddDays(5);
        Assert.Equal(0, await app.RemindAsync());

        await app.InScopeAsync(async (_, db) =>
        {
            (await db.MembershipApplications.SingleAsync(a => a.Id == application.Id)).CourseFeePaidOn = DateOnly.FromDateTime(app.Clock.Now.DateTime);
            await db.SaveChangesAsync();
        });
        Assert.Equal(0, await app.RemindAsync());
        app.Clock.Now = app.Clock.Now.AddDays(3);
        Assert.Equal(1, await app.RemindAsync());
        Assert.Equal(0, await app.RemindAsync());
        Assert.All(await app.MailsAsync(OnboardingReminderJob.CourseReminderKind), m =>
        {
            Assert.Contains("Testkurs", m.Body);
            Assert.DoesNotContain("Telegram-Gruppe", m.Body);
        });
    }

    [Fact]
    public async Task A_first_reminder_without_course_does_not_swallow_the_later_one()
    {
        await using var app = new OnboardingApp(pg);
        var (application, _, _) = await app.AdmitAsync(course: "Testkurs");
        app.Clock.Now = app.Clock.Now.AddDays(3);
        Assert.Equal(1, await app.RemindAsync());
        Assert.All(await app.MailsAsync(OnboardingReminderJob.ReminderKind), m => Assert.DoesNotContain("Testkurs", m.Body));
        await app.InScopeAsync(async (_, db) =>
        {
            (await db.MembershipApplications.SingleAsync(a => a.Id == application.Id)).CourseFeePaidOn = DateOnly.FromDateTime(app.Clock.Now.DateTime);
            await db.SaveChangesAsync();
        });
        app.Clock.Now = app.Clock.Now.AddDays(3);
        Assert.Equal(1, await app.RemindAsync());
        app.Clock.Now = app.Clock.Now.AddDays(3);
        Assert.Equal(0, await app.RemindAsync());
    }

    [Theory]
    [InlineData("kassier", HttpStatusCode.Forbidden)]
    [InlineData("mitglied", HttpStatusCode.Forbidden)]
    [InlineData("rechnungspruefer", HttpStatusCode.Forbidden)]
    [InlineData("admin", HttpStatusCode.Forbidden)]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    public async Task Only_the_Praesident_and_the_Vizepraesident_use_the_checklist(string? role, HttpStatusCode expected)
    {
        await using var app = new OnboardingApp(pg);
        var id = Guid.NewGuid();
        Assert.Equal(expected, (await app.SendAsync(HttpMethod.Get, "/api/onboarding", role)).StatusCode);
        foreach (var url in new[] { $"/api/onboarding/items/{id}/done", $"/api/onboarding/items/{id}/reopen", $"/api/onboarding/members/{id}/invite" })
            Assert.Equal(expected, (await app.SendAsync(HttpMethod.Post, url, role)).StatusCode);
    }

    [Fact]
    public async Task Members_see_and_revoke_only_their_own_photo_consent()
    {
        await using var app = new OnboardingApp(pg);
        var (_, anna, bert) = await app.AdmitAsync(household: true);
        Declaration D(Member m, DeclarationKind kind) => new() { MemberId = m.Id, Kind = kind, Text = $"Text {kind}", TextVersion = "1", GivenAt = app.Clock.Now };
        var (photo, statutes, foreign) = (D(anna, DeclarationKind.Photo), D(anna, DeclarationKind.Statutes), D(bert!, DeclarationKind.Photo));
        await app.InScopeAsync(async (_, db) =>
        {
            db.Declarations.AddRange(photo, statutes, foreign);
            db.AccountLinks.Add(new AccountLink { Subject = "u-anna", Username = "anna", Email = anna.Email, MemberId = anna.Id, Status = LinkStatus.Confirmed });
            await db.SaveChangesAsync();
        });
        Task<HttpResponseMessage> Revoke(Guid id, string sub = "u-anna") => app.SendAsync(HttpMethod.Post, $"/api/me/declarations/{id}/revoke", "mitglied", sub: sub);

        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/me/declarations", "mitglied", sub: "u-nobody")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(HttpMethod.Get, "/api/me/declarations", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Revoke(photo.Id, "u-nobody")).StatusCode);
        var own = (await app.JsonAsync(HttpMethod.Get, "/api/me/declarations", "mitglied", sub: "u-anna")).EnumerateArray().ToList();
        Assert.Equal(new[] { photo.Id, statutes.Id }.Order(), own.Select(d => d.GetProperty("id").GetGuid()).Order());

        Assert.Equal(HttpStatusCode.NotFound, (await Revoke(foreign.Id)).StatusCode);
        Assert.Contains("Fotos", await OnboardingApp.ErrorAsync(await Revoke(statutes.Id)));
        Assert.Equal(HttpStatusCode.OK, (await Revoke(photo.Id)).StatusCode);
        var first = app.Clock.Now;
        app.Clock.Now = first.AddDays(1);
        Assert.Equal(HttpStatusCode.OK, (await Revoke(photo.Id)).StatusCode);

        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(first, (await db.Declarations.SingleAsync(d => d.Id == photo.Id)).RevokedAt);
            Assert.Null((await db.Declarations.SingleAsync(d => d.Id == foreign.Id)).RevokedAt);
            Assert.Equal("u-anna", (await db.AuditEntries.SingleAsync(a => a.EntityId == photo.Id && a.Action == "Modified")).Actor);
        });
        var mail = Assert.Single(await app.MailsAsync(MemberDeclarations.RevokedKind));
        Assert.Equal("paula@example.org", mail.To);
        Assert.Contains("Anna Musterfrau", mail.Body);

        var export = await app.JsonAsync(HttpMethod.Get, "/api/me/export", "mitglied", sub: "u-anna");
        var exported = export.GetProperty("declarations").EnumerateArray().ToList();
        Assert.Equal(2, exported.Count);
        Assert.Single(exported, d => d.GetProperty("kind").GetString() == "Photo" && d.GetProperty("revokedAt").ValueKind == JsonValueKind.String);
    }

    [Fact]
    public async Task Anonymisation_deletes_declarations_and_checklist_items_of_that_member_only()
    {
        await using var app = new OnboardingApp(pg);
        var (_, anna, bert) = await app.AdmitAsync(household: true);
        await app.InScopeAsync(async (sp, db) =>
        {
            db.Declarations.Add(new Declaration { MemberId = anna.Id, Kind = DeclarationKind.Photo, Text = "x", TextVersion = "1" });
            db.Declarations.Add(new Declaration { MemberId = bert!.Id, Kind = DeclarationKind.Photo, Text = "x", TextVersion = "1" });
            var m = await db.Members.SingleAsync(x => x.Id == anna.Id);
            m.Status = MemberStatus.Left;
            m.ExitDate = new DateOnly(2025, 1, 1);
            await db.SaveChangesAsync();
            var retention = new RetentionService(db, app.Clock, sp.GetRequiredService<IOptions<ClubOptions>>(), NullLogger<RetentionService>.Instance);
            Assert.Equal(1, (await retention.RunAsync()).MembersAnonymised);
            Assert.Equal(bert.Id, (await db.Declarations.SingleAsync()).MemberId);
            Assert.Equal(bert.Id, (await db.OnboardingItems.SingleAsync()).MemberId);
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }
}
