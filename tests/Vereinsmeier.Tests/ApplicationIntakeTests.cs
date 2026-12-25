using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

[Trait("Category", "Integration")]
public partial class ApplicationIntakeTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    /// <summary>The real app with a fixed clock, an own database and an own file store.</summary>
    private sealed class App : IAsyncDisposable
    {
        public FixedClock Clock { get; } = new(Start);
        public string Storage { get; } = Directory.CreateTempSubdirectory("vm-applications").FullName;
        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient Http { get; }

        public App(PostgresFixture pg, params (string Key, string Value)[] settings) : this(pg, false, settings) { }

        public App(PostgresFixture pg, bool kestrel, (string Key, string Value)[] settings, Action<IServiceCollection>? services = null)
        {
            var connection = pg.NewDatabase("i");
            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseSetting("ConnectionStrings:Db", connection);
                b.UseSetting("VM_ROLE", "api");
                b.UseSetting("Db:MigrateOnStart", "false");
                b.UseSetting("Storage:Root", Storage);
                b.UseSetting("PublicUrl", "https://app.example.org");
                b.UseSetting("Application:ChallengeDifficulty", "0");
                b.UseSetting("RateLimit:ApplicationsPerHour", "1000");
                b.UseSetting("Club:Application:OnlineOpen", "true"); // the form is closed by default; later settings override
                foreach (var (key, value) in settings) b.UseSetting(key, value);
                b.ConfigureTestServices(s =>
                {
                    s.AddSingleton<TimeProvider>(Clock);
                    services?.Invoke(s);
                    s.AddAuthentication(o => { o.DefaultAuthenticateScheme = "test"; o.DefaultChallengeScheme = "test"; })
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { });
                });
            });
            if (kestrel) Factory.UseKestrel(0);
            Http = Factory.CreateClient();
        }

        public async Task<T> DbAsync<T>(Func<VereinsDb, Task<T>> use)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            return await use(scope.ServiceProvider.GetRequiredService<VereinsDb>());
        }

        /// <summary>Invented Präsidium: two who decide and a Kassier who must not get the notice.</summary>
        public Task AddPraesidiumAsync() => DbAsync(db =>
        {
            db.Members.AddRange(
                new Member { Number = 1, FirstName = "Paula", LastName = "Test", Email = "praesidentin@example.org", Status = MemberStatus.Active, PraesidiumFunction = "Präsidentin" },
                new Member { Number = 2, FirstName = "Viktor", LastName = "Test", Email = "vize@example.org", Status = MemberStatus.Active, PraesidiumFunction = "Vizepräsident" },
                new Member { Number = 3, FirstName = "Karl", LastName = "Test", Email = "kassier@example.org", Status = MemberStatus.Active, PraesidiumFunction = "Kassier" });
            return db.SaveChangesAsync();
        });

        public async Task<HttpResponseMessage> SubmitAsync(ApplicationForm form)
        {
            var c = (await Http.GetFromJsonAsync<JsonElement>("/api/applications/challenge")).GetProperty("challenge").GetString();
            return await Http.PostAsJsonAsync("/api/applications", form with { Challenge = c, Nonce = 0 });
        }

        public Task<List<OutboxMail>> MailsAsync(string to) =>
            DbAsync(db => db.OutboxMails.AsNoTracking().Include(m => m.Attachments).Where(m => m.To == to).OrderBy(m => m.CreatedAt).ToListAsync());

        /// <summary>The token from the latest mail with a confirmation link.</summary>
        public async Task<string> TokenAsync(string to)
        {
            var body = (await MailsAsync(to)).Last(m => m.Body.Contains("#token=")).Body;
            return Regex.Match(body, @"https://app\.example\.org/antrag/bestaetigen#token=([A-Za-z0-9_-]{43})\s").Groups[1].Value;
        }

        public Task<HttpResponseMessage> ConfirmAsync(string token) => Http.PostAsJsonAsync("/api/applications/confirm", new { token });

        public Task<MembershipApplication> SingleAsync() =>
            DbAsync(db => db.MembershipApplications.AsNoTracking().Include(a => a.Declarations).Include(a => a.Household).SingleAsync());

        public Task<HttpResponseMessage> AsAsync(string? roles, HttpMethod method, string url, object? body = null)
        {
            var r = new HttpRequestMessage(method, url);
            if (roles is not null) r.Headers.Add("X-Test-Roles", roles);
            if (body is not null) r.Content = JsonContent.Create(body);
            return Http.SendAsync(r);
        }

        public async Task<int> RunDeletionAsync()
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetServices<IDailyMemberJob>().OfType<ApplicationDeletionJob>().Single().RunAsync();
        }

        public string[] ProofFiles() => Directory.Exists(Path.Combine(Storage, "applications")) ? Directory.GetFiles(Path.Combine(Storage, "applications")) : [];

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            Directory.Delete(Storage, true);
        }
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage r, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == expected, $"{r.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task AssertErrorAsync(HttpResponseMessage r, string part)
    {
        var json = await JsonAsync(r, HttpStatusCode.UnprocessableEntity);
        Assert.Contains(part, json.GetProperty("error").GetString());
    }

    [Fact]
    public async Task An_application_stores_the_version_of_the_privacy_information_that_was_shown()
    {
        await using var app = new App(pg);
        await app.DbAsync(db =>
        {
            db.PrivacyInformation.Add(new() { Number = 1, Text = "Erste Fassung", PublishedOn = new DateOnly(2026, 12, 12), PublishedAt = Start, PublishedBy = "tester" });
            return db.SaveChangesAsync();
        });
        // A new version was published while the form was open.
        await AssertErrorAsync(await app.SubmitAsync(ApplicationForms.Adult()), "inzwischen geändert");
        Assert.Equal(HttpStatusCode.Created, (await app.SubmitAsync(ApplicationForms.Adult() with { PrivacyInformation = 1 })).StatusCode);
        var declarations = (await app.SingleAsync()).Declarations;
        Assert.Equal(1, declarations.Single(d => d.Kind == DeclarationKind.Privacy).PrivacyInformationNumber);
        Assert.Null(declarations.Single(d => d.Kind == DeclarationKind.Statutes).PrivacyInformationNumber);
    }

    [Fact]
    public async Task Form_describes_categories_declarations_and_the_open_course()
    {
        await using (var closed = new App(pg))
        {
            var form = await closed.Http.GetFromJsonAsync<JsonElement>("/api/applications/form");
            Assert.Equal(JsonValueKind.Null, form.GetProperty("course").ValueKind);
            Assert.Equal("1", form.GetProperty("textVersion").GetString());
            var student = form.GetProperty("feeCategories").EnumerateArray().Single(c => c.GetProperty("key").GetString() == "student");
            Assert.True(student.GetProperty("requiresProof").GetBoolean());
            Assert.Equal(["Statutes", "Privacy", "Photo"], form.GetProperty("declarations").EnumerateArray().Select(d => d.GetProperty("kind").GetString()));
            Assert.Equal([true, true, false], form.GetProperty("declarations").EnumerateArray().Select(d => d.GetProperty("required").GetBoolean()));
        }
        await using var app = new App(pg, ("Club:Course:Name", "Testkurs"), ("Club:Course:Fee", "90"), ("Club:Course:StartsOn", "2027-02-01"),
            ("Club:Application:StatutesUrl", "https://example.org/statuten"));
        var open = await app.Http.GetFromJsonAsync<JsonElement>("/api/applications/form");
        Assert.Equal("2027-02-01", open.GetProperty("course").GetProperty("startsOn").GetString());
        Assert.Equal("https://example.org/statuten", open.GetProperty("declarations")[0].GetProperty("url").GetString());
    }

    [Theory]
    [InlineData("/api/applications", null)]
    [InlineData("/api/membership-applications", "praesident")]
    public async Task A_member_type_in_the_form_is_ignored(string url, string? roles)
    {
        await using var app = new App(pg);
        var challenge = (await app.Http.GetFromJsonAsync<JsonElement>("/api/applications/challenge")).GetProperty("challenge").GetString();
        var body = JsonSerializer.SerializeToNode(ApplicationForms.Adult() with { Challenge = challenge, Nonce = 0 }, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
        body["memberType"] = "Honorary";
        body["type"] = "Ordinary";
        await JsonAsync(await app.AsAsync(roles, HttpMethod.Post, url, body), HttpStatusCode.Created);
        Assert.Equal(MemberType.Supporting, (await app.SingleAsync()).MemberType);
    }

    [Fact]
    public async Task Adult_confirms_and_the_application_waits_for_a_decision()
    {
        await using var app = new App(pg);
        await app.AddPraesidiumAsync();
        var created = await app.SubmitAsync(ApplicationForms.Adult());
        Assert.Equal("{}", (await JsonAsync(created, HttpStatusCode.Created)).GetRawText());

        var a = await app.SingleAsync();
        Assert.Equal(ApplicationStatus.Unconfirmed, a.Status);
        Assert.Empty(await app.MailsAsync("praesidentin@example.org"));
        var token = await app.TokenAsync("mia@example.org");
        Assert.Equal(ApplicationIntake.Hash(token), a.ConfirmTokenHash);
        var mail = Assert.Single(await app.MailsAsync("mia@example.org"));
        Assert.DoesNotContain("Mia", mail.Body); // nothing from the form goes to an unconfirmed address
        Assert.Contains("19.12.2026, 11:00", mail.Body);

        // Opening the link only reads.
        app.Clock.Now = Start.AddHours(1);
        var info = await JsonAsync(await app.Http.PostAsJsonAsync("/api/applications/confirmation", new { token }));
        Assert.Equal(("Applicant", "Mia Probemann", false),
            (info.GetProperty("role").GetString(), info.GetProperty("applicantName").GetString(), info.GetProperty("confirmed").GetBoolean()));
        Assert.Equal(2, info.GetProperty("declarations").GetArrayLength());
        Assert.Equal(ApplicationStatus.Unconfirmed, (await app.SingleAsync()).Status);

        var result = await JsonAsync(await app.ConfirmAsync(token));
        Assert.Equal(("Applied", false), (result.GetProperty("status").GetString(), result.GetProperty("waitingForGuardian").GetBoolean()));
        a = await app.SingleAsync();
        Assert.Equal((ApplicationStatus.Applied, Start.AddHours(1)), (a.Status, a.ConfirmedAt));

        var received = (await app.MailsAsync("mia@example.org")).Last();
        Assert.Equal(("Mitgliedsantrag.pdf", "application/pdf"), (Assert.Single(received.Attachments).Name, received.Attachments[0].ContentType));
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(received.Attachments[0].Content));
        foreach (var to in new[] { "praesidentin@example.org", "vize@example.org" })
        {
            var notice = Assert.Single(await app.MailsAsync(to));
            Assert.Contains($"https://app.example.org/antraege/{a.Id}?aktion=annehmen", notice.Body);
            Assert.Contains($"https://app.example.org/antraege/{a.Id}?aktion=ablehnen", notice.Body);
            Assert.DoesNotContain("mia@example.org", notice.Body);
            Assert.DoesNotContain("1234567", notice.Body);
            Assert.DoesNotContain("1990", notice.Body);
        }
        Assert.Empty(await app.MailsAsync("kassier@example.org"));

        // The raw token is gone from the mail record.
        Assert.False(await app.DbAsync(db => db.OutboxMails.AnyAsync(m => m.Body.Contains("#token="))));

        // A used link says that it was used, but shows nothing from the application any more.
        var used = await JsonAsync(await app.Http.PostAsJsonAsync("/api/applications/confirmation", new { token }));
        Assert.True(used.GetProperty("confirmed").GetBoolean());
        Assert.Equal(("", 0, 0), (used.GetProperty("applicantName").GetString(), used.GetProperty("details").GetArrayLength(), used.GetProperty("declarations").GetArrayLength()));

        // Confirming again changes nothing and sends nothing.
        var mails = await app.DbAsync(db => db.OutboxMails.CountAsync());
        app.Clock.Now = Start.AddDays(30);
        Assert.Equal("Applied", (await JsonAsync(await app.ConfirmAsync(token))).GetProperty("status").GetString());
        Assert.Equal(Start.AddHours(1), (await app.SingleAsync()).ConfirmedAt);
        Assert.Equal(mails, await app.DbAsync(db => db.OutboxMails.CountAsync()));

        // No fee before acceptance, and no member record.
        Assert.Equal(3, await app.DbAsync(db => db.Members.CountAsync()));
        Assert.Equal(0, await app.DbAsync(db => db.FeeClaims.CountAsync()));
        Assert.Null(await app.DbAsync(db => AuditChain.FirstBrokenAsync(db)));
    }

    [Fact]
    public async Task Parallel_clicks_confirm_once()
    {
        await using var app = new App(pg);
        await app.AddPraesidiumAsync();
        await app.SubmitAsync(ApplicationForms.Adult());
        var token = await app.TokenAsync("mia@example.org");
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => app.ConfirmAsync(token)));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Single(await app.MailsAsync("vize@example.org"));
        Assert.Null(await app.DbAsync(db => AuditChain.FirstBrokenAsync(db)));
    }

    [Fact]
    public async Task A_later_decision_is_not_revealed_by_the_old_link()
    {
        await using var app = new App(pg);
        await app.SubmitAsync(ApplicationForms.Adult());
        var token = await app.TokenAsync("mia@example.org");
        await app.ConfirmAsync(token);
        await app.DbAsync(db => db.MembershipApplications.ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, ApplicationStatus.Rejected)));
        Assert.Equal("Applied", (await JsonAsync(await app.ConfirmAsync(token))).GetProperty("status").GetString());
        Assert.Equal(ApplicationStatus.Rejected, (await app.SingleAsync()).Status);
    }

    [Fact]
    public async Task Minor_needs_the_guardian_as_well()
    {
        await using var app = new App(pg);
        await app.AddPraesidiumAsync();
        await app.SubmitAsync(ApplicationForms.Minor());
        Assert.Empty(await app.MailsAsync("vera@example.org")); // only after the applicant confirmed

        var token = await app.TokenAsync("kind@example.org");
        for (var i = 0; i < 2; i++)
        {
            var first = await JsonAsync(await app.ConfirmAsync(token));
            Assert.Equal(("Unconfirmed", true), (first.GetProperty("status").GetString(), first.GetProperty("waitingForGuardian").GetBoolean()));
        }
        Assert.Equal(ApplicationStatus.Unconfirmed, (await app.SingleAsync()).Status);
        Assert.Empty(await app.MailsAsync("praesidentin@example.org"));
        Assert.Single(await app.MailsAsync("vera@example.org"));

        var guardian = await app.TokenAsync("vera@example.org");
        var info = await JsonAsync(await app.Http.PostAsJsonAsync("/api/applications/confirmation", new { token = guardian }));
        Assert.Equal(("Guardian", "Mia Probemann", false),
            (info.GetProperty("role").GetString(), info.GetProperty("applicantName").GetString(), info.GetProperty("confirmed").GetBoolean()));
        var second = await JsonAsync(await app.ConfirmAsync(guardian));
        Assert.Equal(("Applied", false), (second.GetProperty("status").GetString(), second.GetProperty("waitingForGuardian").GetBoolean()));
        Assert.NotNull((await app.SingleAsync()).GuardianConfirmedAt);
        foreach (var usedLink in new[] { token, guardian })
            Assert.DoesNotContain("Probemann", (await JsonAsync(await app.Http.PostAsJsonAsync("/api/applications/confirmation", new { token = usedLink }))).GetRawText());
        Assert.Single(await app.MailsAsync("praesidentin@example.org"));
        Assert.Single(await app.MailsAsync("kind@example.org"), m => m.Kind == ApplicationIntake.ReceivedKind && m.Attachments.Count == 1);
        Assert.False(await app.DbAsync(db => db.OutboxMails.AnyAsync(m => m.Body.Contains("#token="))));
    }

    [Fact]
    public async Task Expired_links_are_refused_before_the_job_ran_and_do_not_block_a_new_application()
    {
        await using var app = new App(pg);
        await app.SubmitAsync(ApplicationForms.Minor());
        var applicant = await app.TokenAsync("kind@example.org");
        app.Clock.Now = Start.AddDays(6);
        await app.ConfirmAsync(applicant);
        var guardian = await app.TokenAsync("vera@example.org");

        // The guardian has three days from the own mail, although the seven days since the submission are over.
        app.Clock.Now = Start.AddDays(9).AddSeconds(-1);
        Assert.Equal(0, await app.RunDeletionAsync());
        await JsonAsync(await app.Http.PostAsJsonAsync("/api/applications/confirmation", new { token = guardian }));
        app.Clock.Now = Start.AddDays(9);
        foreach (var token in new[] { applicant, guardian, "unknown", "", null })
        {
            await AssertErrorAsync(await app.ConfirmAsync(token!), "ungültig oder abgelaufen");
            await AssertErrorAsync(await app.Http.PostAsJsonAsync("/api/applications/confirmation", new { token }), "ungültig oder abgelaufen");
        }

        await app.SubmitAsync(ApplicationForms.Minor());
        Assert.Equal(app.Clock.Now, (await app.SingleAsync()).SubmittedAt);
        await JsonAsync(await app.ConfirmAsync(await app.TokenAsync("kind@example.org")));
        app.Clock.Now = app.Clock.Now.AddDays(7).AddSeconds(-1);
        Assert.Equal(0, await app.RunDeletionAsync());
        app.Clock.Now = app.Clock.Now.AddSeconds(1);
        Assert.Equal(1, await app.RunDeletionAsync());
    }

    [Fact]
    public async Task Duplicates_look_like_a_success_and_mail_the_address_at_most_once_a_day()
    {
        await using var app = new App(pg);
        await app.AddPraesidiumAsync();
        await app.DbAsync(async db =>
        {
            db.Members.Add(new Member { FirstName = "Ex", LastName = "Test", Email = "ex@example.org", Status = MemberStatus.Left });
            (await db.Members.SingleAsync(m => m.Number == 3)).Email = "Kassier@Example.org";
            return await db.SaveChangesAsync();
        });
        var fresh = await app.SubmitAsync(ApplicationForms.Adult());
        await app.ConfirmAsync(await app.TokenAsync("mia@example.org"));
        foreach (var email in new[] { "Kassier@example.org", "mia@example.org", "kassier@example.org" })
        {
            var r = await app.SubmitAsync(ApplicationForms.Adult(email));
            Assert.Equal(fresh.StatusCode, r.StatusCode);
            Assert.Equal(await fresh.Content.ReadAsStringAsync(), await r.Content.ReadAsStringAsync());
            Assert.Equal(fresh.Headers.ToString(), r.Headers.ToString());
        }
        Assert.Equal(1, await app.DbAsync(db => db.MembershipApplications.CountAsync()));
        Assert.Contains("bereits einen Antrag oder eine Mitgliedschaft", Assert.Single(await app.MailsAsync("kassier@example.org")).Body);
        var notice = Assert.Single(await app.MailsAsync("mia@example.org"), m => m.Kind == ApplicationIntake.DuplicateKind);
        Assert.DoesNotContain("Link", notice.Body);
        Assert.Equal(ApplicationStatus.Applied, (await app.SingleAsync()).Status);

        app.Clock.Now = Start.AddDays(1).AddMinutes(1);
        await app.SubmitAsync(ApplicationForms.Adult("kassier@example.org"));
        Assert.Equal(2, (await app.MailsAsync("kassier@example.org")).Count);

        // A former member can apply again.
        await app.SubmitAsync(ApplicationForms.Adult("ex@example.org"));
        Assert.Equal(2, await app.DbAsync(db => db.MembershipApplications.CountAsync()));
    }

    [Fact]
    public async Task Addresses_of_other_people_in_the_household_are_recognised()
    {
        await using var app = new App(pg);
        await app.AddPraesidiumAsync();
        var form = ApplicationForms.Family();
        var people = form.Household!.Select(p => p!).ToList();
        await app.SubmitAsync(form with { Household = [people[0] with { Email = "Partner@example.org" }, people[1] with { Email = "kassier@example.org" }] });
        await app.ConfirmAsync(await app.TokenAsync("familie@example.org"));
        // The partner is part of the open application and does not get a second one.
        await app.SubmitAsync(ApplicationForms.Adult("partner@example.org"));
        var id = (await app.SingleAsync()).Id;
        Assert.Contains("bereits einen Antrag oder eine Mitgliedschaft", Assert.Single(await app.MailsAsync("partner@example.org")).Body);

        // Not refused, because a member may join a family; the Präsidium sees it before the decision.
        var hint = Assert.Single((await JsonAsync(await app.AsAsync("praesident", HttpMethod.Get, $"/api/membership-applications/{id}"))).GetProperty("householdHints").EnumerateArray()).GetString();
        Assert.Contains("gehört schon zu", hint);
        Assert.Contains("Nr. 3", hint);
    }

    [Fact]
    public async Task Parallel_submissions_create_one_application()
    {
        await using var app = new App(pg);
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => app.SubmitAsync(ApplicationForms.Adult())));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(1, await app.DbAsync(db => db.MembershipApplications.CountAsync()));
        Assert.Single(await app.MailsAsync("mia@example.org"));
        await JsonAsync(await app.ConfirmAsync(await app.TokenAsync("mia@example.org")));
    }

    [Fact]
    public async Task Honeypot_challenge_and_rate_limit_protect_the_form()
    {
        await using var app = new App(pg, ("RateLimit:ApplicationsPerHour", "6"));
        var trap = await app.Http.PostAsJsonAsync("/api/applications", new { website = "https://spam.example" });
        Assert.Equal("{}", (await JsonAsync(trap, HttpStatusCode.Created)).GetRawText());
        await AssertErrorAsync(await app.Http.PostAsJsonAsync("/api/applications", ApplicationForms.Adult()), "Sicherheitsprüfung");
        Assert.Equal(0, await app.DbAsync(db => db.MembershipApplications.CountAsync()));

        // An invalid form does not use the challenge up; a stored application does.
        var challenge = (await app.Http.GetFromJsonAsync<JsonElement>("/api/applications/challenge")).GetProperty("challenge").GetString();
        var form = ApplicationForms.Adult() with { Challenge = challenge, Nonce = 0 };
        await AssertErrorAsync(await app.Http.PostAsJsonAsync("/api/applications", form with { PrivacyAccepted = false }), "Datenschutz");
        Assert.Equal(HttpStatusCode.Created, (await app.Http.PostAsJsonAsync("/api/applications", form)).StatusCode);
        await AssertErrorAsync(await app.Http.PostAsJsonAsync("/api/applications", form with { Email = "zwei@example.org" }), "Sicherheitsprüfung");
        Assert.Equal(1, await app.DbAsync(db => db.MembershipApplications.CountAsync()));

        await app.Http.PostAsJsonAsync("/api/applications", form);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.Http.PostAsJsonAsync("/api/applications", form)).StatusCode);
    }

    [Fact]
    public async Task The_web_server_accepts_a_proof_of_5_MB_but_no_larger_request()
    {
        await using var app = new App(pg, kestrel: true, []);
        var proof = new byte[ApplicationRules.MaxProofBytes];
        ApplicationForms.Pdf.CopyTo(proof, 0);
        Assert.Equal(HttpStatusCode.Created, (await app.SubmitAsync(ApplicationForms.Student() with { Proof = ApplicationForms.Proof(proof) })).StatusCode);
        Assert.Equal(proof.Length, new FileInfo(Assert.Single(app.ProofFiles())).Length);

        // Only the announced size is sent: the server answers without reading a body.
        using var tcp = new System.Net.Sockets.TcpClient();
        var address = app.Http.BaseAddress!;
        await tcp.ConnectAsync(address.Host, address.Port);
        await using var stream = tcp.GetStream();
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"POST /api/applications HTTP/1.1\r\nHost: {address.Authority}\r\n"
            + $"Content-Type: application/json\r\nContent-Length: {ApplicationRules.MaxRequestBytes + 1}\r\n\r\n"));
        using var reader = new StreamReader(stream);
        Assert.StartsWith("HTTP/1.1 413", await reader.ReadLineAsync());
    }

    [Fact]
    public async Task Confirmation_links_are_rate_limited()
    {
        await using var app = new App(pg, ("RateLimit:ConfirmationsPerHour", "2"));
        await app.ConfirmAsync("guess");
        await app.Http.PostAsJsonAsync("/api/applications/confirmation", new { token = "guess" });
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.ConfirmAsync("guess")).StatusCode);
    }

    [Fact]
    public async Task Unconfirmed_application_is_deleted_completely()
    {
        await using var app = new App(pg);
        await app.AddPraesidiumAsync();
        var form = ApplicationForms.Family() with { BirthDate = new DateOnly(2012, 3, 4), GuardianName = "Vera Vormund", GuardianEmail = "vera@example.org" };
        await app.SubmitAsync(form);
        await app.ConfirmAsync(await app.TokenAsync("familie@example.org"));
        await app.SubmitAsync(ApplicationForms.Student());
        Assert.Single(app.ProofFiles());

        app.Clock.Now = Start.AddDays(7).AddSeconds(-1);
        Assert.Equal(0, await app.RunDeletionAsync());
        app.Clock.Now = Start.AddDays(7);
        Assert.Equal(2, await app.RunDeletionAsync());
        await AssertNothingLeftAsync(app);
        Assert.Equal(0, await app.RunDeletionAsync());
    }

    [Theory]
    [InlineData(ApplicationStatus.Rejected, true, false)]
    [InlineData(ApplicationStatus.Lapsed, false, false)] // without decision date: from the submission
    [InlineData(ApplicationStatus.Lapsed, true, true)] // closed long after the acceptance: from the closing
    public async Task Closed_applications_are_deleted_after_six_months(ApplicationStatus status, bool decided, bool closedLater)
    {
        await using var app = new App(pg);
        await app.AddPraesidiumAsync();
        await app.SubmitAsync(ApplicationForms.Student());
        await app.ConfirmAsync(await app.TokenAsync("student@example.org"));
        await app.SubmitAsync(ApplicationForms.Adult("bleibt@example.org") with { FirstName = "Bleibt" });
        await app.ConfirmAsync(await app.TokenAsync("bleibt@example.org"));
        var decidedAt = Start.AddDays(10);
        var from = closedLater ? decidedAt.AddMonths(7) : decided ? decidedAt : Start;
        await app.DbAsync(async db =>
        {
            var a = await db.MembershipApplications.SingleAsync(x => x.Email == "student@example.org");
            a.Status = status;
            a.DecidedAt = decided ? decidedAt : null;
            a.ClosedAt = closedLater ? from : null;
            a.InternalNote = "Notiz Probemann";
            return await db.SaveChangesAsync();
        });

        app.Clock.Now = from.AddMonths(6).AddSeconds(-1);
        Assert.Equal(0, await app.RunDeletionAsync());
        Assert.Single(app.ProofFiles());
        app.Clock.Now = from.AddMonths(6);
        Assert.Equal(1, await app.RunDeletionAsync());
        Assert.Empty(app.ProofFiles());
        Assert.Empty(await app.MailsAsync("student@example.org"));

        // The open application and its mails stay.
        Assert.Equal("bleibt@example.org", (await app.SingleAsync()).Email);
        Assert.Equal(2, (await app.MailsAsync("bleibt@example.org")).Count);
        Assert.Single(await app.MailsAsync("vize@example.org"));
        await app.DbAsync(async db =>
        {
            await db.MembershipApplications.ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, ApplicationStatus.Rejected));
            return 0;
        });
        Assert.Equal(1, await app.RunDeletionAsync());
        await AssertNothingLeftAsync(app);
    }

    private static Task<int> AssertNothingLeftAsync(App app) => app.DbAsync(async db =>
    {
        Assert.Equal(0, await db.MembershipApplications.CountAsync());
        Assert.Equal(0, await db.ApplicationPersons.CountAsync());
        Assert.Equal(0, await db.Declarations.CountAsync());
        Assert.Equal(0, await db.SentMails.CountAsync());
        Assert.Equal(0, await db.OutboxMails.CountAsync());
        Assert.Equal(0, await db.Set<OutboxAttachment>().CountAsync());
        Assert.Empty(app.ProofFiles());

        // The append-only log knows that there was an application, but nothing about the person.
        var audit = string.Join("\n", await db.AuditEntries.Where(a => a.Entity != nameof(Member)).Select(a => a.Changes + a.Actor).ToListAsync());
        Assert.Contains("redacted", audit);
        foreach (var value in new[] { "Mia", "Probemann", "Vera", "Vormund", "Tom", "Eva", "Beispiel", "@example.org", "1234567", "7654321", "OE8",
            "Testgasse", "9999", "Musterdorf", "1990", "2012-03-04", "2015-07-08", "1991-01-02", "Notiz", "nachweis.pdf" })
            Assert.DoesNotContain(value, audit, StringComparison.OrdinalIgnoreCase);
        Assert.Null(await AuditChain.FirstBrokenAsync(db));
        return 0;
    });

    [Fact]
    public async Task Paper_application_is_applied_at_once_and_reports_duplicates()
    {
        await using var app = new App(pg);
        await app.AddPraesidiumAsync();
        Task<HttpResponseMessage> Enter(ApplicationForm f) => app.AsAsync("praesident", HttpMethod.Post, "/api/membership-applications", f);

        var id = (await JsonAsync(await Enter(ApplicationForms.Minor()), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var a = await app.SingleAsync();
        Assert.Equal((id, ApplicationStatus.Applied, true), (a.Id, a.Status, a.Paper));
        Assert.Null(a.ConfirmTokenHash);
        Assert.Null(a.ConfirmedAt);
        Assert.Single(Assert.Single(await app.MailsAsync("kind@example.org")).Attachments);
        Assert.Empty(await app.MailsAsync("vera@example.org"));
        Assert.Single(await app.MailsAsync("vize@example.org"));

        await AssertErrorAsync(await Enter(ApplicationForms.Minor()), "bereits einen Antrag");
        await AssertErrorAsync(await Enter(ApplicationForms.Adult("vize@example.org")), "bereits einen Antrag oder eine Mitgliedschaft");
        await AssertErrorAsync(await Enter(ApplicationForms.Adult() with { StatutesAccepted = false }), "Statuten");
        Assert.Equal(1, await app.DbAsync(db => db.MembershipApplications.CountAsync()));
    }

    [Fact]
    public async Task Praesidium_reads_list_detail_pdf_and_proof()
    {
        await using var app = new App(pg);
        await app.SubmitAsync(ApplicationForms.Student());
        app.Clock.Now = Start.AddMinutes(1);
        await app.SubmitAsync(ApplicationForms.Family());
        await app.ConfirmAsync(await app.TokenAsync("student@example.org"));
        Task<HttpResponseMessage> Get(string path) => app.AsAsync("vizepraesident", HttpMethod.Get, "/api/membership-applications" + path);

        Assert.Equal(2, (await JsonAsync(await Get(""))).GetArrayLength());
        var item = Assert.Single((await JsonAsync(await Get("?status=Applied"))).EnumerateArray());
        Assert.Equal(("Mia Probemann", "student", 0), (item.GetProperty("name").GetString(), item.GetProperty("feeCategory").GetString(), item.GetProperty("suggestedPayments").GetInt32()));
        var id = item.GetProperty("id").GetGuid();

        var text = await (await Get($"/{id}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("storage", text, StringComparison.OrdinalIgnoreCase);
        var detail = JsonDocument.Parse(text).RootElement;
        Assert.Equal(36, detail.GetProperty("age").GetInt32());
        Assert.True(detail.GetProperty("hasProof").GetBoolean());
        Assert.True(detail.GetProperty("requiresProof").GetBoolean());
        Assert.Equal(2, detail.GetProperty("declarations").GetArrayLength());
        Assert.Equal("1990-05-06", detail.GetProperty("birthDate").GetString());

        var family = (await JsonAsync(await Get("?status=Unconfirmed"))).EnumerateArray().Single().GetProperty("id").GetGuid();
        Assert.Equal(2, (await JsonAsync(await Get($"/{family}"))).GetProperty("household").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/{family}/proof")).StatusCode);

        var pdf = await Get($"/{id}/application.pdf");
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(await pdf.Content.ReadAsByteArrayAsync()));
        var proof = await Get($"/{id}/proof");
        Assert.Equal("application/pdf", proof.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", proof.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("nosniff", proof.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(ApplicationForms.Pdf, await proof.Content.ReadAsByteArrayAsync());
        foreach (var path in new[] { "", "/application.pdf", "/proof" })
            Assert.Equal(HttpStatusCode.NotFound, (await Get($"/{Guid.NewGuid()}{path}")).StatusCode);
    }

    [Fact]
    public async Task After_the_admission_the_declarations_are_still_shown()
    {
        await using var app = new App(pg);
        await app.SubmitAsync(ApplicationForms.Adult());
        var id = await app.DbAsync(async db =>
        {
            var a = await db.MembershipApplications.Include(x => x.Declarations).SingleAsync();
            var m = new Member { FirstName = a.FirstName, LastName = a.LastName, Email = a.Email, Status = MemberStatus.Active };
            db.Members.Add(m);
            (a.Status, a.MemberId) = (ApplicationStatus.Completed, m.Id);
            foreach (var d in a.Declarations.ToList()) (d.MemberId, d.ApplicationId) = (m.Id, null);
            await db.SaveChangesAsync();
            return a.Id;
        });
        var detail = await JsonAsync(await app.AsAsync("praesident", HttpMethod.Get, $"/api/membership-applications/{id}"));
        Assert.Equal(2, detail.GetProperty("declarations").GetArrayLength());
    }

    [Fact]
    public async Task Only_the_Praesidium_sees_applications()
    {
        await using var app = new App(pg);
        var id = Guid.NewGuid();
        (HttpMethod Method, string Path)[] routes =
            [(HttpMethod.Get, ""), (HttpMethod.Post, ""), (HttpMethod.Get, $"/{id}"), (HttpMethod.Get, $"/{id}/application.pdf"), (HttpMethod.Get, $"/{id}/proof")];
        foreach (var (method, path) in routes)
        {
            foreach (var (role, expected) in new (string?, HttpStatusCode)[]
                { (null, HttpStatusCode.Unauthorized), ("kassier", HttpStatusCode.Forbidden), ("mitglied", HttpStatusCode.Forbidden), ("rechnungspruefer", HttpStatusCode.Forbidden) })
            {
                var r = await app.AsAsync(role, method, "/api/membership-applications" + path, method == HttpMethod.Post ? ApplicationForms.Adult() : null);
                Assert.True(expected == r.StatusCode, $"{role ?? "anonymous"} {method} {path}: {r.StatusCode}");
            }
        }
        Assert.Equal(0, await app.DbAsync(db => db.MembershipApplications.CountAsync()));
    }
}
