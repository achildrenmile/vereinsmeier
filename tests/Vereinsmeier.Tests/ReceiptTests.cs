using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

public class ReceiptRuleTests
{
    private static readonly DateOnly Received = new(2026, 12, 7);

    [Theory]
    [InlineData("Baumarkt 12,90", null, 12.90, "Baumarkt")]
    [InlineData("12.90 EUR Kabel 3.12.", "2026-12-03", 12.90, "Kabel")]
    [InlineData("Fwd: Rechnung Elektro Muster 1.234,50 € 28.11.2026", "2026-11-28", 1234.50, "Elektro Muster")]
    [InlineData("Beleg", null, null, null)]
    [InlineData("Weihnachtsfeier 24.12.", "2025-12-24", null, "Weihnachtsfeier")]
    public void Reads_hints_from_subject(string text, string? date, double? amount, string? supplier)
    {
        var s = ReceiptRules.FromText(text, Received);
        Assert.Equal(date is null ? null : DateOnly.Parse(date), s.Date);
        Assert.Equal(amount is null ? null : (decimal)amount, s.Amount);
        Assert.Equal(supplier, s.Supplier);
    }

    [Theory]
    [InlineData("kassier@example.org", true)]
    [InlineData("KASSIER@example.org", true)]
    [InlineData("someone@club.example", true)]
    [InlineData("evil@example.org", false)]
    [InlineData(null, false)]
    public void Whitelist(string? sender, bool ok) =>
        Assert.Equal(ok, ReceiptRules.IsWhitelisted(sender, ["kassier@example.org", "*@club.example"]));

    [Fact]
    public void Filed_name_is_ascii_and_sortable() =>
        Assert.Equal("2026/2026-12-03_baeckerei-moeller-co_12-90.jpg",
            ReceiptRules.FiledName(new DateOnly(2026, 12, 3), "Bäckerei Möller & Co.", 12.90m, "IMG_0042.JPG"));

    [Fact]
    public void Bank_line_must_be_unique_and_close_in_time()
    {
        var a = new BankTransaction { Amount = -12.90m, BookingDate = new DateOnly(2026, 12, 5) };
        var b = new BankTransaction { Amount = -12.90m, BookingDate = new DateOnly(2026, 10, 1) };
        Assert.Same(a, ReceiptRules.MatchBankLine([a, b], new DateOnly(2026, 12, 3), 12.90m));
        var c = new BankTransaction { Amount = -12.90m, BookingDate = new DateOnly(2026, 12, 8) };
        Assert.Null(ReceiptRules.MatchBankLine([a, c], new DateOnly(2026, 12, 3), 12.90m));
    }

    [Theory]
    [InlineData("image/jpeg", "x.jpg", true)]
    [InlineData("application/octet-stream", "IMG_1.HEIC", true)]
    [InlineData("application/zip", "x.zip", false)]
    public void Allowed_types(string type, string name, bool ok) => Assert.Equal(ok, ReceiptRules.IsAllowed(type, name));
}

public sealed class GreenMailFixture : IAsyncLifetime
{
    public IContainer Container { get; } = new ContainerBuilder("greenmail/standalone:2.1.0")
        .WithEnvironment("GREENMAIL_OPTS", "-Dgreenmail.setup.test.smtp -Dgreenmail.setup.test.imap -Dgreenmail.hostname=0.0.0.0 -Dgreenmail.auth.disabled")
        .WithPortBinding(3025, true)
        .WithPortBinding(3143, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Starting GreenMail"))
        .Build();

    public int Smtp => Container.GetMappedPublicPort(3025);
    public int Imap => Container.GetMappedPublicPort(3143);
    public string Host => Container.Hostname;

    public async Task InitializeAsync()
    {
        await Container.StartAsync();
        await Task.Delay(1500); // services start just after the log line
    }

    public Task DisposeAsync() => Container.DisposeAsync().AsTask();
}

[Trait("Category", "Integration")]
public class ReceiptMailboxTests(PostgresFixture pg, GreenMailFixture gm) : IClassFixture<PostgresFixture>, IClassFixture<GreenMailFixture>
{
    [Fact]
    public async Task Photo_mail_becomes_a_pending_receipt_with_reply_and_duplicate_detection()
    {
        var root = Directory.CreateTempSubdirectory("vm-test").FullName;
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "r" + Guid.NewGuid().ToString("N") };
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var mailOptions = new MailOptions
        {
            SmtpHost = gm.Host, SmtpPort = gm.Smtp, FromAddress = "verwaltung@club.example", FromName = "Musterverein",
            ReceiptImapHost = gm.Host, ReceiptImapPort = gm.Imap, ReceiptImapUser = "belege@club.example", ReceiptImapPassword = "x",
            ReceiptSenderWhitelist = ["kassier@club.example"], AllowInsecure = true,
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ICurrentActor, SystemActor>();
        services.AddSingleton(Options.Create(mailOptions));
        services.AddScoped<AuditInterceptor>();
        services.AddDbContext<VereinsDb>((sp, o) => o.UseNpgsql(csb.ConnectionString).UseSnakeCaseNamingConvention()
            .AddInterceptors(sp.GetRequiredService<AuditInterceptor>()));
        services.AddSingleton<IFileStore>(new LocalFileStore(root));
        services.AddScoped<IMailSender, OutboxMailSender>();
        services.AddSingleton<IMailTransport, SmtpMailTransport>();
        services.AddScoped<MailOutbox>();
        services.AddScoped<ReceiptService>();
        services.AddSingleton<ReceiptMailbox>();
        await using var sp = services.BuildServiceProvider();
        await using (var scope = sp.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<VereinsDb>().Database.EnsureCreatedAsync();

        var photo = new byte[30_000];
        new Random(42).NextBytes(photo);
        await SendAsync("kassier@club.example", "Baumarkt 12,90", photo);
        await SendAsync("kassier@club.example", "Nochmal", photo);       // same file → duplicate
        await SendAsync("stranger@example.org", "Spam 99,00", [1, 2, 3]); // not whitelisted
        await SendAsync("kassier@club.example", "Foto vergessen", null); // no attachment

        var run = await sp.GetRequiredService<ReceiptMailbox>().RunOnceAsync();

        Assert.Equal(4, run.Messages);
        Assert.Equal(1, run.Receipts);
        Assert.Equal(1, run.Duplicates);
        Assert.Equal(1, run.Ignored);

        // Replies are queued in the outbox and delivered by the worker.
        Assert.Equal(0, await CountAsync("kassier@club.example"));
        await using (var scope = sp.CreateAsyncScope())
        {
            var sent = await scope.ServiceProvider.GetRequiredService<MailOutbox>().ProcessDueAsync();
            Assert.Equal(3, sent.Sent);
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            Assert.Equal(3, await db.SentMails.CountAsync(m => m.To == "kassier@club.example" && m.Error == null));
            // Each reply says what happened to this mail (UC-R-01).
            async Task<string> ReplyAsync(string subject) => (await db.OutboxMails.SingleAsync(m => m.Subject == "Re: " + subject)).Body;
            Assert.Contains("IMG_0042.jpg: erfasst", await ReplyAsync("Baumarkt 12,90"));
            Assert.Contains("IMG_0042.jpg: bereits vorhanden", await ReplyAsync("Nochmal"));
            Assert.DoesNotContain("erfasst", await ReplyAsync("Nochmal"));
            Assert.Contains("Kein Anhang gefunden. Bitte das Foto oder PDF als Anhang schicken.", await ReplyAsync("Foto vergessen"));
        }

        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            var r = await db.Receipts.SingleAsync();
            Assert.Equal(ReceiptStatus.Pending, r.Status);
            Assert.Equal(12.90m, r.SuggestedAmount);
            Assert.Equal("Baumarkt", r.SuggestedSupplier);
            Assert.True(File.Exists(Path.Combine(root, r.StorageKey)));

            var confirmed = await scope.ServiceProvider.GetRequiredService<ReceiptService>()
                .ConfirmAsync(r.Id, new ConfirmInput(new DateOnly(2026, 12, 6), 12.90m, "Baumarkt", "Material", null));
            Assert.Equal("2026/2026-12-06_baumarkt_12-90.jpg", confirmed.FiledName);
            Assert.True(File.Exists(Path.Combine(root, "archive", confirmed.FiledName!)));
        }

        // Whitelisted sender got three replies, the stranger none; inbox is empty.
        Assert.Equal(3, await CountAsync("kassier@club.example"));
        Assert.Equal(0, await CountAsync("stranger@example.org"));
        Assert.Equal(0, await CountAsync("belege@club.example"));
    }

    private async Task SendAsync(string from, string subject, byte[]? attachment)
    {
        var msg = new MimeMessage();
        msg.From.Add(MailboxAddress.Parse(from));
        msg.To.Add(MailboxAddress.Parse("belege@club.example"));
        msg.Subject = subject;
        var bb = new BodyBuilder { TextBody = "" };
        if (attachment is not null) bb.Attachments.Add("IMG_0042.jpg", attachment, ContentType.Parse("image/jpeg"));
        msg.Body = bb.ToMessageBody();
        using var smtp = new SmtpClient();
        await smtp.ConnectAsync(gm.Host, gm.Smtp, SecureSocketOptions.None);
        await smtp.SendAsync(new MailKit.SendRequest(msg));
        await smtp.DisconnectAsync(true);
    }

    private async Task<int> CountAsync(string user)
    {
        using var imap = new ImapClient();
        await imap.ConnectAsync(gm.Host, gm.Imap, SecureSocketOptions.None);
        await imap.AuthenticateAsync(user, "x");
        await imap.Inbox.OpenAsync(MailKit.FolderAccess.ReadOnly);
        var n = imap.Inbox.Count;
        await imap.DisconnectAsync(true);
        return n;
    }
}
