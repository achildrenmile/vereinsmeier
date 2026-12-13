using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MimeKit;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

/// <summary>Messages that cannot be processed, outages and senders that are not who they seem to be.</summary>
[Trait("Category", "Integration")]
public class ReceiptMailboxFailureTests(PostgresFixture pg, GreenMailFixture gm) : IClassFixture<PostgresFixture>, IClassFixture<GreenMailFixture>
{
    private const string Kassier = "kassier@club.example";

    /// <summary>Text recognition that fails for files containing "broken".</summary>
    private sealed class BrokenOcr(Func<Exception> failure) : IReceiptOcr
    {
        public Task<string?> ReadTextAsync(IncomingFile file, CancellationToken ct = default) =>
            file.Content.AsSpan().IndexOf("broken"u8) >= 0 ? throw failure() : Task.FromResult<string?>(null);
    }

    /// <summary>A volume that can be switched off.</summary>
    private sealed class SwitchableStore(IFileStore inner) : IFileStore
    {
        public bool Down { get; set; }
        public Task SaveAsync(string key, Stream content, CancellationToken ct = default) => Down ? throw new IOException("volume gone") : inner.SaveAsync(key, content, ct);
        public Task<Stream?> OpenAsync(string key, CancellationToken ct = default) => inner.OpenAsync(key, ct);
        public Task MoveAsync(string fromKey, string toKey, CancellationToken ct = default) => inner.MoveAsync(fromKey, toKey, ct);
        public Task DeleteAsync(string key, CancellationToken ct = default) => inner.DeleteAsync(key, ct);
    }

    private sealed class Box(TestDatabase t, ServiceProvider services, GreenMailFixture gm, string address, SwitchableStore store) : IAsyncDisposable
    {
        public SwitchableStore Store => store;
        public TestDatabase Data => t;

        public Task RunAsync() => services.GetRequiredService<ReceiptMailbox>().RunOnceAsync();

        public async Task SendAsync(string subject, byte[][] files, Action<MimeMessage>? change = null, string contentType = "application/pdf", string name = "b.pdf")
        {
            var msg = new MimeMessage { Subject = subject };
            msg.From.Add(MailboxAddress.Parse(Kassier));
            msg.To.Add(MailboxAddress.Parse(address));
            var bb = new BodyBuilder { TextBody = "Text" };
            foreach (var f in files) bb.Attachments.Add(name, f, ContentType.Parse(contentType));
            msg.Body = bb.ToMessageBody();
            change?.Invoke(msg);
            using var smtp = new SmtpClient();
            await smtp.ConnectAsync(gm.Host, gm.Smtp, SecureSocketOptions.None);
            await smtp.SendAsync(new MailKit.SendRequest(msg, MailboxAddress.Parse("bounce@example.org"), [MailboxAddress.Parse(address)]));
            await smtp.DisconnectAsync(true);
        }

        /// <summary>Subjects in a folder; null if it does not exist.</summary>
        public async Task<List<string>?> SubjectsAsync(string? folder = null)
        {
            using var imap = new ImapClient();
            await imap.ConnectAsync(gm.Host, gm.Imap, SecureSocketOptions.None);
            await imap.AuthenticateAsync(address, "x");
            var f = folder is null ? imap.Inbox : (await imap.GetFolder(imap.PersonalNamespaces[0]).GetSubfoldersAsync()).FirstOrDefault(x => x.Name == folder);
            if (f is null) return null;
            await f.OpenAsync(MailKit.FolderAccess.ReadOnly);
            var subjects = new List<string>();
            foreach (var uid in await f.SearchAsync(MailKit.Search.SearchQuery.All)) subjects.Add((await f.GetMessageAsync(uid)).Subject ?? "");
            return subjects;
        }

        public Task<List<string?>> NotesAsync() => t.ReadAsync(db => db.Receipts.OrderBy(r => r.Note).Select(r => r.Note).ToListAsync());
        public Task<List<OutboxMail>> RepliesAsync() => t.ReadAsync(db => db.OutboxMails.OrderBy(m => m.CreatedAt).ToListAsync());

        public ValueTask DisposeAsync() => services.DisposeAsync();
    }

    private async Task<Box> OpenAsync(IReceiptOcr? ocr = null, Action<MailOptions>? configure = null)
    {
        var t = await TestDatabase.CreateAsync(pg);
        var address = $"belege-{Guid.NewGuid():N}@club.example";
        var store = new SwitchableStore(new LocalFileStore(t.Root));
        var o = new MailOptions
        {
            FromAddress = "verwaltung@club.example", ReceiptImapHost = gm.Host, ReceiptImapPort = gm.Imap, ReceiptImapUser = address, ReceiptImapPassword = "x",
            ReceiptSenderWhitelist = [Kassier], AllowInsecure = true,
        };
        configure?.Invoke(o);
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<TimeProvider>(t.Clock);
        s.AddSingleton<ICurrentActor, SystemActor>();
        s.AddSingleton(Options.Create(o));
        s.AddScoped<AuditInterceptor>();
        s.AddDbContext<VereinsDb>((sp, b) => b.UseNpgsql(t.ConnectionString).UseSnakeCaseNamingConvention().AddInterceptors(sp.GetRequiredService<AuditInterceptor>()));
        s.AddSingleton<IFileStore>(store);
        s.AddScoped<IMailSender, OutboxMailSender>();
        s.AddScoped<ReceiptService>();
        s.AddSingleton<ReceiptMailbox>();
        if (ocr is not null) s.AddSingleton(ocr);
        return new Box(t, s.BuildServiceProvider(), gm, address, store);
    }

    private static byte[] Pdf(string content) => System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n" + content);

    /// <summary>A run may fail as a whole; what counts is what it did.</summary>
    private static async Task TryRunAsync(Box box)
    {
        try { await box.RunAsync(); } catch (Exception) { }
    }

    [Theory]
    [InlineData("Kabel ١٢.٣.")]
    [InlineData("Kabel ٩٩٩,٩٩")]
    [InlineData("Kabel 999999999999,00")]
    [InlineData("Kabel 99999999999999999999999999999999999999,00")]
    public async Task Unusual_subject_is_processed_and_does_not_stop_the_next_message(string subject)
    {
        await using var box = await OpenAsync();
        await box.SendAsync(subject, [Pdf("one")]);
        await box.SendAsync("Papier 4,50", [Pdf("two")]);
        await TryRunAsync(box);
        Assert.Equal(new[] { subject, "Papier 4,50" }, await box.NotesAsync());
        Assert.Empty((await box.SubjectsAsync())!);
    }

    [Fact]
    public async Task Broken_message_is_set_aside_and_the_others_are_processed()
    {
        await using var box = await OpenAsync(new BrokenOcr(() => new FormatException("unreadable")));
        await box.SendAsync("Defekt", [Pdf("broken"), Pdf("second file")]);
        await box.SendAsync("Papier", [Pdf("two")]);
        await TryRunAsync(box);

        Assert.Equal(["Defekt", "Papier"], await box.NotesAsync());
        Assert.Empty((await box.SubjectsAsync())!);
        Assert.Equal(["Defekt"], await box.SubjectsAsync("Fehlerhaft"));
        Assert.Equal(["Papier"], await box.SubjectsAsync("Verarbeitet"));
        Assert.Contains("konnte nicht verarbeitet werden", (await box.RepliesAsync()).Single(m => m.Subject == "Re: Defekt").Body);
    }

    [Fact]
    public async Task During_an_outage_messages_stay_and_are_answered_once_afterwards()
    {
        await using var box = await OpenAsync();
        await box.SendAsync("Papier", [Pdf("one")]);
        await box.SendAsync("Stifte", [Pdf("two")]);
        box.Store.Down = true;
        await TryRunAsync(box);
        Assert.Equal(2, (await box.SubjectsAsync())!.Count);
        Assert.Empty(await box.NotesAsync());

        box.Store.Down = false;
        await box.RunAsync();
        Assert.Equal(["Papier", "Stifte"], await box.NotesAsync());
        Assert.Empty((await box.SubjectsAsync())!);
        Assert.Equal(2, (await box.RepliesAsync()).Count);
    }

    [Fact]
    public async Task Without_database_nothing_is_moved()
    {
        await using var box = await OpenAsync();
        await box.SendAsync("Papier", [Pdf("one")]);
        await using (var admin = new Npgsql.NpgsqlConnection(pg.Container.GetConnectionString()))
        {
            await admin.OpenAsync();
            var name = new Npgsql.NpgsqlConnectionStringBuilder(box.Data.ConnectionString).Database;
            Npgsql.NpgsqlConnection.ClearAllPools();
            async Task Rename(string from, string to) => await new Npgsql.NpgsqlCommand($"ALTER DATABASE \"{from}\" RENAME TO \"{to}\"", admin).ExecuteNonQueryAsync();
            await Rename(name!, name + "_away");
            await TryRunAsync(box);
            Assert.Equal(["Papier"], await box.SubjectsAsync());
            Npgsql.NpgsqlConnection.ClearAllPools();
            await Rename(name + "_away", name!);
        }
        await box.RunAsync();
        Assert.Equal(["Papier"], await box.NotesAsync());
    }

    [Fact]
    public async Task Message_that_always_fails_like_an_outage_does_not_stop_the_others()
    {
        await using var box = await OpenAsync(new BrokenOcr(() => new IOException("pipe broken")));
        await box.SendAsync("Defekt", [Pdf("broken")]);
        await box.SendAsync("Papier", [Pdf("two")]);
        await TryRunAsync(box);
        await TryRunAsync(box);
        Assert.Equal(["Papier"], await box.NotesAsync());
        Assert.Equal(["Defekt"], await box.SubjectsAsync());
    }

    [Fact]
    public async Task Content_decides_about_the_type()
    {
        await using var box = await OpenAsync();
        await box.SendAsync("Seite", ["<html><script>1</script></html>"u8.ToArray()], contentType: "text/html", name: "rechnung.pdf");
        await box.SendAsync("Papier", [Pdf("two")], contentType: "text/html", name: "../x/rechnung.html");
        await box.RunAsync();
        var r = await box.Data.ReadAsync(db => db.Receipts.SingleAsync());
        Assert.Equal(("application/pdf", "rechnung.html.pdf"), (r.ContentType, r.OriginalFileName));
        Assert.Contains("nicht unterstützt", (await box.RepliesAsync()).Single(m => m.Subject == "Re: Seite").Body);
    }

    [Fact]
    public async Task Only_one_sender_address_counts()
    {
        await using var box = await OpenAsync();
        await box.SendAsync("Zwei", [Pdf("one")], m => m.From.Add(MailboxAddress.Parse("fremd@example.org")));
        await box.RunAsync();
        Assert.Empty(await box.NotesAsync());
        Assert.Empty(await box.RepliesAsync());
    }

    [Fact]
    public async Task Too_large_messages_are_not_loaded_and_too_many_files_are_cut()
    {
        await using var box = await OpenAsync(configure: o => { o.ReceiptMaxMessageMegabytes = 1; o.ReceiptMaxAttachments = 2; });
        await box.SendAsync("Gross", [Pdf(new string('x', 1_200_000))]);
        await box.SendAsync("Viele", [Pdf("1"), Pdf("2"), Pdf("3")]);
        await box.RunAsync();
        Assert.Equal(["Viele", "Viele"], await box.NotesAsync());
        Assert.Equal(["Gross", "Viele"], await box.SubjectsAsync("Fehlerhaft"));
        Assert.Contains("größer als 1 MB", (await box.RepliesAsync()).Single(m => m.Subject == "Re: Gross").Body);
    }

    [Fact]
    public async Task Automatic_messages_get_no_reply()
    {
        await using var box = await OpenAsync();
        await box.SendAsync("Abwesend", [], m => m.Headers.Add("Auto-Submitted", "auto-replied"));
        await box.RunAsync();
        Assert.Empty(await box.RepliesAsync());
        Assert.Equal(["Abwesend"], await box.SubjectsAsync("Verarbeitet"));
    }

    [Fact]
    public async Task With_a_configured_mail_server_only_confirmed_senders_count()
    {
        await using var box = await OpenAsync(configure: o => o.ReceiptAuthServId = "mx.club.example");
        Action<MimeMessage> Result(string value) => m => m.Headers.Insert(0, "Authentication-Results", value);
        await box.SendAsync("Ohne", [Pdf("1")]);
        await box.SendAsync("Fremder Server", [Pdf("2")], Result("mx.example.org; dmarc=pass header.from=club.example"));
        await box.SendAsync("Echt", [Pdf("3")], Result("mx.club.example; dmarc=pass header.from=club.example"));
        await box.RunAsync();
        Assert.Equal(["Echt"], await box.NotesAsync());
        Assert.Single(await box.RepliesAsync());
        Assert.Equal(["Ohne", "Fremder Server"], await box.SubjectsAsync("Fehlerhaft"));
    }
}

public class ReceiptSenderTests
{
    private static bool Confirmed(params string[] results)
    {
        var headers = new HeaderList();
        foreach (var r in results) headers.Add(HeaderId.AuthenticationResults, r);
        return ReceiptSender.IsConfirmed(headers, "kassier@club.example", "mx.club.example");
    }

    [Theory]
    [InlineData("mx.club.example; dmarc=pass (p=none) header.from=club.example", true)]
    [InlineData("MX.club.example 1; spf=fail smtp.mailfrom=example.org; dkim=pass header.d=club.example; dmarc=pass header.from=club.example", true)]
    [InlineData("mx.club.example; dkim=pass header.d=club.example header.s=s1", true)]
    [InlineData("mx.club.example; spf=pass smtp.mailfrom=bounce@club.example", true)]
    [InlineData("mx.club.example; spf=pass smtp.mailfrom=bounce@example.org", false)]
    [InlineData("mx.club.example; dkim=pass header.d=example.org", false)]
    [InlineData("mx.club.example; dkim=pass header.d=xclub.example; spf=none", false)]
    [InlineData("mx.club.example; dkim=pass header.d=example", false)]
    [InlineData("mx.club.example; spf=pass smtp.mailfrom=a@club.example; dmarc=fail header.from=club.example", false)]
    [InlineData("mx.club.example; dmarc=pass header.from=example.org", false)]
    [InlineData("mx.club.example; none", false)]
    [InlineData("mx.example.org; dmarc=pass header.from=club.example", false)]
    [InlineData("???", false)]
    public void Only_a_result_for_the_domain_of_the_sender_counts(string header, bool ok) => Assert.Equal(ok, Confirmed(header));

    [Fact]
    public void The_topmost_result_of_the_own_server_counts()
    {
        const string pass = "mx.club.example; dmarc=pass header.from=club.example", fail = "mx.club.example; dmarc=fail header.from=club.example";
        Assert.False(Confirmed(fail, pass));
        Assert.True(Confirmed(pass, fail));
        Assert.False(Confirmed());
    }

    [Fact]
    public void Failures_of_the_message_are_told_from_outages()
    {
        Assert.True(ReceiptFailure.IsCausedByMessage(new FormatException()));
        Assert.True(ReceiptFailure.IsCausedByMessage(new DbUpdateException("x", new Npgsql.PostgresException("m", "ERROR", "ERROR", "22003"))));
        Assert.False(ReceiptFailure.IsCausedByMessage(new DbUpdateException("x", new Npgsql.PostgresException("m", "FATAL", "FATAL", "57P01"))));
        Assert.False(ReceiptFailure.IsCausedByMessage(new InvalidOperationException("transient", new Npgsql.NpgsqlException("x", new IOException()))));
        Assert.False(ReceiptFailure.IsCausedByMessage(new IOException()));
        Assert.Equal("InvalidOperationException: for (address) <- NpgsqlException", LogText.Describe(new InvalidOperationException("for a.b@example.org", new Npgsql.NpgsqlException("10.0.0.1:5432"))));
    }

    [Fact]
    public void Whitelist_compares_characters() => Assert.False(ReceiptRules.IsWhitelisted("x@club­.example", ["*@club.example"]));
}
