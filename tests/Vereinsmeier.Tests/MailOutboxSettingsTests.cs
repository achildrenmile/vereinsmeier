using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>Transport that fails a given number of times, then accepts.</summary>
public sealed class FakeTransport : IMailTransport
{
    public int FailuresLeft { get; set; }
    public List<MimeMessage> Delivered { get; } = [];

    public Task SendAsync(MimeMessage message, CancellationToken ct = default)
    {
        if (FailuresLeft > 0)
        {
            FailuresLeft--;
            throw new IOException("connection reset");
        }
        Delivered.Add(message);
        return Task.CompletedTask;
    }
}

public class MailRuleTests
{
    [Fact]
    public void Backoff_doubles_and_is_capped()
    {
        var b = TimeSpan.FromSeconds(60);
        Assert.Equal(TimeSpan.FromSeconds(60), MailOutbox.Backoff(1, b));
        Assert.Equal(TimeSpan.FromSeconds(120), MailOutbox.Backoff(2, b));
        Assert.Equal(TimeSpan.FromSeconds(480), MailOutbox.Backoff(4, b));
        Assert.Equal(TimeSpan.FromHours(6), MailOutbox.Backoff(30, b));
    }

    [Fact]
    public void Helo_name_defaults_to_the_sender_domain_not_the_host_name()
    {
        Assert.Equal("club.example", new MailOptions { FromAddress = "verwaltung@club.example" }.EffectiveHeloDomain);
        Assert.Equal("mail.club.example", new MailOptions { FromAddress = "verwaltung@club.example", HeloDomain = "mail.club.example" }.EffectiveHeloDomain);
        Assert.Equal("localhost", new MailOptions().EffectiveHeloDomain);
    }

    [Fact]
    public void Templates_replace_known_placeholders_and_report_unknown_ones()
    {
        Assert.Equal("Hallo Anna, {foo}", MailTemplate.Render("Hallo {vorname}, {foo}", new Dictionary<string, string> { ["vorname"] = "Anna" }));
        Assert.Equal(new[] { "foo" }, MailTemplate.Unknown("Hallo {vorname}, {foo}", MailTemplate.Placeholders["FeeNotice"]));
    }

    private static ClubSettingsInput Valid(ClubOptions o) =>
        new(o.Name, "AT61 1904 3002 3457 3201", "BKAUATWW", 100m, o.FeeCategories, o.DunningLevels, new MailTemplateOptions());

    [Fact]
    public void Settings_validation_checks_iban_categories_levels_and_placeholders()
    {
        var o = new ClubOptions();
        Assert.Empty(SettingsService.Validate(Valid(o)));
        Assert.Contains(SettingsService.Validate(Valid(o) with { Iban = "AT611904300234573202" }), e => e.Contains("IBAN"));
        Assert.Contains(SettingsService.Validate(Valid(o) with { Bic = "XX" }), e => e.Contains("BIC"));
        Assert.Contains(SettingsService.Validate(Valid(o) with { FeeCategories = [.. o.FeeCategories, new() { Key = "single", Label = "x" }] }),
            e => e.Contains("eindeutig"));
        Assert.Contains(SettingsService.Validate(Valid(o) with { FeeCategories = [new() { Key = "youth", Label = "Jugend", MaxAge = 17, FallbackKey = "none" }] }),
            e => e.Contains("Ersatzkategorie"));
        Assert.Contains(SettingsService.Validate(Valid(o) with
        {
            DunningLevels = [new() { Level = 1, DaysAfterDue = 30, Label = "A" }, new() { Level = 2, DaysAfterDue = 14, Label = "B" }],
        }), e => e.Contains("später"));
        Assert.Contains(SettingsService.Validate(Valid(o) with { MailTemplates = new MailTemplateOptions { FeeNoticeBody = "Hallo {vornam}" } }),
            e => e.Contains("{vornam}"));
    }
}

[Trait("Category", "Integration")]
public class MailOutboxTests(PostgresFixture pg, GreenMailFixture gm) : IClassFixture<PostgresFixture>, IClassFixture<GreenMailFixture>
{
    private readonly FixedClock clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    private async Task<ServiceProvider> ServicesAsync(MailOptions mail, IMailTransport? transport = null)
    {
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "o" + Guid.NewGuid().ToString("N") };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ICurrentActor, SystemActor>();
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(mail));
        services.AddScoped<AuditInterceptor>();
        services.AddDbContext<VereinsDb>((sp, o) => o.UseNpgsql(csb.ConnectionString).UseSnakeCaseNamingConvention()
            .AddInterceptors(sp.GetRequiredService<AuditInterceptor>()));
        services.AddScoped<IMailSender, OutboxMailSender>();
        if (transport is null) services.AddSingleton<IMailTransport, SmtpMailTransport>();
        else services.AddSingleton(transport);
        services.AddScoped<MailOutbox>();
        var sp = services.BuildServiceProvider();
        await using var scope = sp.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<VereinsDb>().Database.MigrateAsync();
        return sp;
    }

    private static MailOptions Options(int maxAttempts = 3) =>
        new() { FromAddress = "verwaltung@club.example", FromName = "Musterverein", SmtpHost = "unused", OutboxMaxAttempts = maxAttempts, OutboxRetryBaseSeconds = 60 };

    [Fact]
    public async Task Fee_notice_is_queued_with_the_business_change_and_linked_to_its_log_entry()
    {
        var transport = new FakeTransport();
        await using var sp = await ServicesAsync(Options(), transport);
        Guid claimId;
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            var anna = new Member { Number = 1, FirstName = "Anna", LastName = "M", Email = "anna@example.org", Status = MemberStatus.Active };
            db.Members.Add(anna);
            var claim = new FeeClaim { MemberId = anna.Id, Year = 2027, Amount = 30m, DueDate = new DateOnly(2026, 12, 11), Reference = "MV-2027-0001", Category = "single" };
            claimId = claim.Id;
            db.FeeClaims.Add(claim);
            await db.SaveChangesAsync();

            var club = new ClubOptions { Name = "Musterverein", Iban = "AT611904300234573201" };
            var n = new FeeNotifier(db, scope.ServiceProvider.GetRequiredService<IMailSender>(), Microsoft.Extensions.Options.Options.Create(club), clock, NullLogger<FeeNotifier>.Instance);
            Assert.Equal(1, (await n.SendNoticesAsync(2027)).Sent);
        }
        Assert.Empty(transport.Delivered); // nothing goes out before the worker runs

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            var queued = await db.OutboxMails.Include(m => m.Attachments).SingleAsync();
            Assert.Equal(OutboxStatus.Queued, queued.Status);
            Assert.Equal("fee-notice", queued.Kind);
            Assert.Equal(claimId, queued.RelatedId);
            Assert.Single(queued.Attachments);
            Assert.Equal(queued.Id, (await db.SentMails.SingleAsync()).OutboxMailId);

            var r = await scope.ServiceProvider.GetRequiredService<MailOutbox>().ProcessDueAsync();
            Assert.Equal(1, r.Sent);
        }
        var msg = Assert.Single(transport.Delivered);
        Assert.StartsWith("Mitgliedsbeitrag 2027", msg.Subject);
        Assert.Single(msg.Attachments);
    }

    [Fact]
    public async Task Failed_attempts_back_off_exponentially_then_succeed()
    {
        var transport = new FakeTransport { FailuresLeft = 2 };
        await using var sp = await ServicesAsync(Options(maxAttempts: 5), transport);
        await QueueAsync(sp, "anna@example.org", "Test");

        var r = await ProcessAsync(sp);
        Assert.Equal((0, 1, 0), (r.Sent, r.Retrying, r.Failed));
        var m = await OutboxAsync(sp);
        Assert.Equal(1, m.Attempts);
        Assert.Equal(clock.Now.AddSeconds(60), m.NextAttemptAt);
        Assert.Contains("connection reset", m.LastError);

        Assert.Equal(0, (await ProcessAsync(sp)).Retrying); // not due yet
        clock.Now = clock.Now.AddSeconds(60);
        Assert.Equal(1, (await ProcessAsync(sp)).Retrying);
        Assert.Equal(clock.Now.AddSeconds(120), (await OutboxAsync(sp)).NextAttemptAt);

        clock.Now = clock.Now.AddSeconds(120);
        Assert.Equal(1, (await ProcessAsync(sp)).Sent);
        m = await OutboxAsync(sp);
        Assert.Equal(OutboxStatus.Sent, m.Status);
        Assert.Equal(3, m.Attempts);
        Assert.Null(m.LastError);
        Assert.Single(transport.Delivered);
    }

    [Fact]
    public async Task Mail_fails_after_max_attempts_and_can_be_retried()
    {
        var transport = new FakeTransport { FailuresLeft = 2 };
        await using var sp = await ServicesAsync(Options(maxAttempts: 2), transport);
        await QueueAsync(sp, "anna@example.org", "Test", log: true);

        await ProcessAsync(sp);
        clock.Now = clock.Now.AddMinutes(1);
        Assert.Equal(1, (await ProcessAsync(sp)).Failed);
        var m = await OutboxAsync(sp);
        Assert.Equal(OutboxStatus.Failed, m.Status);
        await using (var scope = sp.CreateAsyncScope())
            Assert.NotNull((await scope.ServiceProvider.GetRequiredService<VereinsDb>().SentMails.SingleAsync()).Error);

        clock.Now = clock.Now.AddHours(1);
        Assert.Equal(0, (await ProcessAsync(sp)).Sent); // failed mails are not retried automatically

        await using (var scope = sp.CreateAsyncScope())
        {
            var retried = await scope.ServiceProvider.GetRequiredService<MailOutbox>().RetryAsync(m.Id);
            Assert.Equal((OutboxStatus.Queued, 0), (retried.Status, retried.Attempts));
        }
        Assert.Equal(1, (await ProcessAsync(sp)).Sent);
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            var log = await db.SentMails.SingleAsync();
            Assert.Null(log.Error);
            Assert.Equal("test", log.Kind);
            await Assert.ThrowsAsync<DomainException>(() => scope.ServiceProvider.GetRequiredService<MailOutbox>().RetryAsync(m.Id));
        }
    }

    [Fact]
    public async Task Unsaved_mail_is_saved_at_scope_end_unless_the_work_was_not_saved()
    {
        await using var sp = await ServicesAsync(Options(), new FakeTransport());
        await using (var scope = sp.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IMailSender>().SendAsync("a@example.org", "Reply", "x");
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            db.Members.Add(new Member { FirstName = "X", LastName = "Y", Email = "x@example.org" });
            await scope.ServiceProvider.GetRequiredService<IMailSender>().SendAsync("b@example.org", "Abandoned", "x");
        }
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            Assert.Equal(new[] { "Reply" }, await db.OutboxMails.Select(m => m.Subject).ToListAsync());
            Assert.Empty(await db.Members.ToListAsync());
        }
    }

    [Fact]
    public async Task Delivers_through_smtp_with_attachment_and_reply_header()
    {
        var o = Options();
        o.SmtpHost = gm.Host;
        o.SmtpPort = gm.Smtp;
        o.AllowInsecure = true;
        o.HeloDomain = "vereinsmeier.club.example";
        o.TimeoutSeconds = 10;
        await using var sp = await ServicesAsync(o);
        await using (var scope = sp.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMailSender>().SendAsync("outbox@club.example", "Vorschreibung", "Text",
                [("a.pdf", "%PDF-1.4"u8.ToArray(), "application/pdf")], inReplyTo: "orig@club.example");
            await scope.ServiceProvider.GetRequiredService<VereinsDb>().SaveChangesAsync();
        }
        Assert.Equal(1, (await ProcessAsync(sp)).Sent);

        using var imap = new ImapClient();
        await imap.ConnectAsync(gm.Host, gm.Imap, SecureSocketOptions.None);
        await imap.AuthenticateAsync("outbox@club.example", "x");
        await imap.Inbox.OpenAsync(MailKit.FolderAccess.ReadOnly);
        var msg = await imap.Inbox.GetMessageAsync(imap.Inbox.Count - 1);
        Assert.Equal("Vorschreibung", msg.Subject);
        Assert.Equal("orig@club.example", msg.InReplyTo);
        Assert.Equal("a.pdf", Assert.Single(msg.Attachments).ContentDisposition?.FileName);
        Assert.Equal((await OutboxAsync(sp)).MessageId, msg.MessageId);
        await imap.DisconnectAsync(true);
    }

    [Fact]
    public async Task Unreachable_server_is_retried_and_the_error_holds_no_password()
    {
        var o = Options();
        o.SmtpHost = "127.0.0.1";
        o.SmtpPort = 1; // nothing listens there
        o.SmtpUser = "user";
        o.SmtpPassword = "geheim-123";
        o.TimeoutSeconds = 5;
        await using var sp = await ServicesAsync(o);
        await QueueAsync(sp, "anna@example.org", "Test");
        Assert.Equal(1, (await ProcessAsync(sp)).Retrying);
        var m = await OutboxAsync(sp);
        Assert.False(string.IsNullOrEmpty(m.LastError));
        Assert.DoesNotContain("geheim", m.LastError);
    }

    private async Task QueueAsync(ServiceProvider sp, string to, string subject, bool log = false)
    {
        await using var scope = sp.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMailSender>().SendAsync(to, subject, "Text");
        var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
        if (log) db.SentMails.Add(new SentMail { At = clock.GetUtcNow(), To = to, Subject = subject, Kind = "test" });
        await db.SaveChangesAsync();
    }

    private static async Task<OutboxRunResult> ProcessAsync(ServiceProvider sp)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MailOutbox>().ProcessDueAsync();
    }

    private static async Task<OutboxMail> OutboxAsync(ServiceProvider sp)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<VereinsDb>().OutboxMails.AsNoTracking().SingleAsync();
    }
}

[Trait("Category", "Integration")]
public class SettingsApiTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static HttpRequestMessage As(HttpMethod m, string url, string roles, object? body = null)
    {
        var r = new HttpRequestMessage(m, url);
        r.Headers.Add("X-Test-Roles", roles);
        r.Headers.Add("X-Test-Amr", "pwd,otp");
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    private WebApplicationFactory<Program> Factory()
    {
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "s" + Guid.NewGuid().ToString("N") };
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Db", csb.ConnectionString);
            b.UseSetting("VM_ROLE", "api");
            b.UseSetting("Db:MigrateOnStart", "true");
            b.UseSetting("Club:Iban", "AT611904300234573201");
            b.ConfigureServices(s => s.AddAuthentication(o =>
            {
                o.DefaultAuthenticateScheme = "test";
                o.DefaultChallengeScheme = "test";
            }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { }));
        });
    }

    [Theory]
    [InlineData("GET", "/api/members")]
    [InlineData("GET", "/api/fees/claims")]
    [InlineData("GET", "/api/cash/accounts")]
    [InlineData("GET", "/api/receipts")]
    [InlineData("GET", "/api/resolutions")]
    [InlineData("GET", "/api/inventory")]
    [InlineData("GET", "/api/audit/verify")]
    [InlineData("GET", "/api/settings")]
    [InlineData("PUT", "/api/settings")]
    [InlineData("GET", "/api/mail-outbox")]
    public async Task Technical_admin_has_no_access_to_member_finance_or_settings_data(string method, string url)
    {
        await using var f = Factory();
        var res = await f.CreateClient().SendAsync(As(new HttpMethod(method), url, "admin", method == "PUT" ? new { } : null));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Praesidium_edits_settings_and_services_use_them_at_once()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        await using (var scope = f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            db.Members.Add(new Member { Number = 7, FirstName = "Anna", LastName = "Muster", Email = "anna@example.org", Status = MemberStatus.Active, FeeCategory = "single" });
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, "/api/settings", "kassier"))).StatusCode);
        var get = await http.SendAsync(As(HttpMethod.Get, "/api/settings", "praesident"));
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var current = await get.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(current.GetProperty("overridden").GetBoolean());

        var preview = await PreviewAsync(http);
        Assert.Equal(30m, preview.GetProperty("amount").GetDecimal());

        var categories = new ClubOptions().FeeCategories;
        categories[0].Amount = 55m;
        object Input(string iban) => new
        {
            name = "Musterverein Neu", iban, bic = "BKAUATWW", approvalThreshold = 250m, feeCategories = categories,
            dunningLevels = new ClubOptions().DunningLevels, mailTemplates = new MailTemplateOptions(),
        };

        var bad = await http.SendAsync(As(HttpMethod.Put, "/api/settings", "praesident", Input("AT611904300234573202")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.Contains("IBAN", await bad.Content.ReadAsStringAsync());

        var withoutSingle = new
        {
            name = "X", iban = "AT611904300234573201", bic = (string?)null, approvalThreshold = 0m,
            feeCategories = new[] { new FeeCategoryOption { Key = "family", Label = "Familie", Amount = 40m } },
            dunningLevels = Array.Empty<DunningLevelOption>(), mailTemplates = new MailTemplateOptions(),
        };
        var inUse = await http.SendAsync(As(HttpMethod.Put, "/api/settings", "praesident", withoutSingle));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, inUse.StatusCode);
        Assert.Contains("single", await inUse.Content.ReadAsStringAsync());

        var ok = await http.SendAsync(As(HttpMethod.Put, "/api/settings", "praesident", Input("AT61 1904 3002 3457 3201")));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var saved = await ok.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(saved.GetProperty("overridden").GetBoolean());
        Assert.Equal("tester", saved.GetProperty("updatedBy").GetString());

        // Existing services pick up the stored values without code changes (IOptions<ClubOptions>).
        Assert.Equal(55m, (await PreviewAsync(http)).GetProperty("amount").GetDecimal());
        Assert.Equal("Musterverein Neu", f.Services.GetRequiredService<IOptions<ClubOptions>>().Value.Name);
        await using (var scope = f.Services.CreateAsyncScope())
        {
            Assert.Equal(250m, scope.ServiceProvider.GetRequiredService<IOptionsSnapshot<ClubOptions>>().Value.ApprovalThreshold);
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            var audit = await db.AuditEntries.Where(a => a.Entity == nameof(ClubSettings)).SingleAsync();
            Assert.Equal("tester", audit.Actor);
            Assert.Contains("Musterverein Neu", audit.Changes);
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        }

        // A second change records old and new value.
        var changed = await http.SendAsync(As(HttpMethod.Put, "/api/settings", "praesident", Input("DE89370400440532013000")));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        await using (var scope = f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            var last = await db.AuditEntries.Where(a => a.Entity == nameof(ClubSettings)).OrderByDescending(a => a.Id).FirstAsync();
            var diff = JsonDocument.Parse(last.Changes).RootElement.GetProperty("Iban");
            Assert.Equal(new string?[] { "AT611904300234573201", "DE89370400440532013000" }, diff.EnumerateArray().Select(e => e.GetString()));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(As(HttpMethod.Delete, "/api/settings", "praesident"))).StatusCode);
        Assert.Equal(30m, (await PreviewAsync(http)).GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task Praesidium_sees_and_retries_failed_mails()
    {
        await using var f = Factory();
        var http = f.CreateClient();
        Guid id;
        await using (var scope = f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            var mail = new OutboxMail { To = "anna@example.org", Subject = "Test", Body = "x", MessageId = "<x@club.example>", Status = OutboxStatus.Failed, Attempts = 8, LastError = "timeout" };
            db.OutboxMails.Add(mail);
            await db.SaveChangesAsync();
            id = mail.Id;
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(As(HttpMethod.Get, "/api/mail-outbox", "kassier"))).StatusCode);
        var list = await http.SendAsync(As(HttpMethod.Get, "/api/mail-outbox", "praesident"));
        Assert.Contains("timeout", await list.Content.ReadAsStringAsync());
        var retry = await http.SendAsync(As(HttpMethod.Post, $"/api/mail-outbox/{id}/retry", "praesident", new { }));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal("Queued", (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
    }

    private static async Task<JsonElement> PreviewAsync(HttpClient http)
    {
        var res = await http.SendAsync(As(HttpMethod.Get, "/api/fees/runs/2027/preview?dueDate=2027-01-31", "kassier"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Single();
    }
}
