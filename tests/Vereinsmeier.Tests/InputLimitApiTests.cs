using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vereinsmeier.Api.Applications;

namespace Vereinsmeier.Tests;

/// <summary>Bounds that the running app applies to requests: sizes, years and numbers, clients, headers.</summary>
public partial class ApplicationIntakeTests
{
    [Fact]
    public async Task Years_and_numbers_outside_the_calendar_are_refused()
    {
        await using var app = new App(pg);
        foreach (var url in new[]
        {
            "/api/cash/years/0/report", "/api/cash/years/99999/report", "/api/cash/years/99999/export.csv", "/api/cash/entries?year=2147483647",
            "/api/fees/runs/99999/preview?dueDate=2027-01-31", "/api/fees/runs/2027/preview?dueDate=9999-12-31", "/api/audit/years/0/overview",
        })
        {
            var r = await app.AsAsync("kassier", HttpMethod.Get, url);
            Assert.True(r.StatusCode == HttpStatusCode.UnprocessableEntity, $"{url}: {r.StatusCode}");
        }
        foreach (var url in new[] { "/api/inventory/checks-due?days=2147483647", "/api/inventory/checks-due?days=-2147483648", "/api/retention/preview?days=2147483647" })
        {
            var r = await app.AsAsync("praesident,vizepraesident,admin", HttpMethod.Get, url);
            Assert.True(r.StatusCode == HttpStatusCode.OK, $"{url}: {r.StatusCode}");
        }
    }

    [Fact]
    public async Task Values_the_database_cannot_store_are_refused()
    {
        await using var app = new App(pg);
        await AssertErrorAsync(await app.AsAsync("praesident", HttpMethod.Post, "/api/inventory", new { name = "Zelt", value = 1e15 }), "Wert");
        await AssertErrorAsync(await app.AsAsync("praesident", HttpMethod.Post, "/api/inventory", new { name = "Ze\0lt" }), "ungültig");
    }

    private static async Task<HttpResponseMessage> UploadAsync(App app, string url, byte[] content, string name = "auszug.xml")
    {
        var r = new HttpRequestMessage(HttpMethod.Post, url) { Content = new MultipartFormDataContent { { new ByteArrayContent(content), "file", name } } };
        r.Headers.Add("X-Test-Roles", "kassier");
        return await app.Http.SendAsync(r);
    }

    [Fact]
    public async Task Unreadable_statements_are_refused_with_a_message()
    {
        await using var app = new App(pg);
        const string declared = "<!DOCTYPE Document [<!ENTITY a \"x\">]><Document><Stmt><Ntry/></Stmt></Document>";
        foreach (var xml in new[] { "no xml", declared, "<Document><Ntry><Amt>1</Amt></Ntry></Document>", "<Document><Ntry><Amt>99999999999999999999999999999999</Amt></Ntry></Document>" })
            await AssertErrorAsync(await UploadAsync(app, "/api/fees/bank-import/camt053", Encoding.UTF8.GetBytes(xml)), "CAMT.053");
    }

    /// <summary>Status line for a request of which only the announced size is sent.</summary>
    private static async Task<string?> AnnounceAsync(App app, string method, string path, long length, string type = "application/json")
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        var address = app.Http.BaseAddress!;
        await tcp.ConnectAsync(address.Host, address.Port);
        await using var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"{method} {path} HTTP/1.1\r\nHost: {address.Authority}\r\nX-Test-Roles: kassier,praesident\r\n"
            + $"Content-Type: {type}\r\nContent-Length: {length}\r\n\r\n"));
        using var reader = new StreamReader(stream);
        // A refusal comes at once; the long time is for the first request on a busy machine.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { return await reader.ReadLineAsync(timeout.Token); }
        catch (OperationCanceledException) { return "waits for the body"; }
    }

    [Fact]
    public async Task The_web_server_limits_every_body_by_its_purpose()
    {
        await using var app = new App(pg, kestrel: true, []);
        const string form = "multipart/form-data; boundary=x";
        var id = Guid.NewGuid();
        foreach (var (method, path, length, type) in new[]
        {
            ("POST", "/api/applications/confirm", 5000L, "application/json"), ("POST", "/api/applications/confirmation", 5000L, "application/json"),
            ("POST", "/api/cash/entries", 2_200_000L, "application/json"), ("POST", "/api/receipts", 21_100_000L, form),
            ("PUT", $"/api/inventory/{id}/photo", 16_500_000L, form), ("POST", "/api/fees/bank-import/csv", 5_400_000L, form),
            ("POST", "/api/fees/bank-import/csv/preview", 5_400_000L, form), ("POST", "/api/fees/bank-import/camt053", 21_100_000L, form),
        })
            Assert.StartsWith("HTTP/1.1 413", $"{await AnnounceAsync(app, method, path, length, type)} {path}");

        // The largest allowed files still arrive.
        var pdf = new byte[20 * 1024 * 1024];
        "%PDF-1.4"u8.CopyTo(pdf);
        await JsonAsync(await UploadAsync(app, "/api/receipts", pdf, "beleg.pdf"));
    }

    [Fact]
    public async Task Answers_of_the_api_cannot_run_or_be_embedded()
    {
        await using var app = new App(pg, kestrel: true, []);
        var r = await app.Http.GetAsync("/api/applications/form");
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("same-origin", r.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        Assert.False(r.Headers.Contains("Server"));
    }

    private static async Task<HttpStatusCode> SubmitFromAsync(App app, string client, string email)
    {
        app.Http.DefaultRequestHeaders.Remove("CF-Connecting-IP");
        app.Http.DefaultRequestHeaders.Add("CF-Connecting-IP", client);
        return (await app.SubmitAsync(ApplicationForms.Adult(email))).StatusCode;
    }

    [Theory]
    [InlineData("10.20.0.0/16", HttpStatusCode.TooManyRequests)]
    [InlineData("10.20.0.0/16, 127.0.0.0/8, ::1", HttpStatusCode.Created)]
    [InlineData("", HttpStatusCode.Created)]
    public async Task Client_header_counts_only_from_a_trusted_proxy(string proxies, HttpStatusCode second)
    {
        await using var app = new App(pg, kestrel: true, [("RateLimit:ApplicationsPerHour", "1"), ("RateLimit:TrustedProxies", proxies)]);
        Assert.Equal(HttpStatusCode.Created, await SubmitFromAsync(app, "203.0.113.1", "a@example.org"));
        Assert.Equal(second, await SubmitFromAsync(app, "203.0.113.2", "b@example.org"));
    }

    [Fact]
    public async Task Applications_are_limited_per_network_and_day()
    {
        await using var app = new App(pg, ("RateLimit:ApplicationsPerDay", "2"));
        Assert.Equal(HttpStatusCode.Created, await SubmitFromAsync(app, "2001:db8:1:1::1", "a@example.org"));
        Assert.Equal(HttpStatusCode.Created, await SubmitFromAsync(app, "2001:db8:1:2::1", "b@example.org"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await SubmitFromAsync(app, "2001:db8:1:3::1", "c@example.org"));
        Assert.Equal(HttpStatusCode.Created, await SubmitFromAsync(app, "2001:db8:2:1::1", "d@example.org"));
        // Reading the form is not limited by this.
        app.Http.DefaultRequestHeaders.Remove("CF-Connecting-IP");
        app.Http.DefaultRequestHeaders.Add("CF-Connecting-IP", "2001:db8:1:3::1");
        Assert.Equal(HttpStatusCode.OK, (await app.Http.GetAsync("/api/applications/form")).StatusCode);
    }

    [Fact]
    public async Task Mail_limit_counts_per_mailbox()
    {
        await using var app = new App(pg);
        for (var i = 0; i < 5; i++) await app.SubmitAsync(ApplicationForms.Adult($"mia+{i}@example.org"));
        Assert.Equal(3, await app.DbAsync(db => db.OutboxMails.CountAsync()));
    }

    [Fact]
    public async Task Unknown_links_are_answered_without_waiting_for_others()
    {
        await using var app = new App(pg);
        await app.Http.GetAsync("/api/applications/form");
        await app.DbAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await ApplicationIntake.LockAsync(db, default);
            var answer = app.ConfirmAsync("unknown");
            Assert.Same(answer, await Task.WhenAny(answer, Task.Delay(TimeSpan.FromSeconds(10))));
            await AssertErrorAsync(await answer, "ungültig");
            return 0;
        });
    }

    private sealed class Messages : ILoggerProvider, ILogger
    {
        public List<string> Warnings { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) lock (Warnings) Warnings.Add(formatter(state, exception));
        }
        public void Dispose() { }
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("10.0.0.1", 0)]
    public async Task Missing_proxy_setting_is_reported_once_at_start(string proxies, int count)
    {
        var log = new Messages();
        await using var app = new App(pg, false, [("RateLimit:TrustedProxies", proxies)], s => s.AddSingleton<ILoggerProvider>(log));
        await app.Http.GetAsync("/api/applications/form");
        await app.Http.GetAsync("/api/applications/form");
        Assert.Equal(count, log.Warnings.Count(w => w.Contains("RateLimit:TrustedProxies")));
    }
}
