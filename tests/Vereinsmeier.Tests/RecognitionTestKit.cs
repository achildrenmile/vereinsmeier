using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;
using Vereinsmeier.Api.Recognition;

namespace Vereinsmeier.Tests;

/// <summary>A request that arrived at the fake service. The service never sees a real network.</summary>
public sealed record SeenRequest(string Method, string Path, Dictionary<string, string> Headers, string Body)
{
    public JsonElement Json() => JsonDocument.Parse(Body).RootElement.Clone();
}

public sealed record FakeReply(int Status, string Body, TimeSpan? Delay = null);

/// <summary>
/// A local HTTP server that plays the Claude API. Every test of the recognition talks to this and nothing else; the real
/// service is never called. It records every request, so that tests can prove what left the app and what did not.
/// </summary>
internal sealed class FakeClaude : IAsyncDisposable
{
    private readonly WebApplication app;
    private int calls;
    public ConcurrentQueue<SeenRequest> Requests { get; } = new();
    public Func<int, FakeReply> Respond { get; set; } = _ => Ok(Rows(("Anna", "Probe")));
    public string Url { get; private set; } = "";

    private FakeClaude(WebApplication app) => this.app = app;

    public static async Task<FakeClaude> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var fake = new FakeClaude(app);
        app.Run(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            fake.Requests.Enqueue(new(ctx.Request.Method, ctx.Request.Path, ctx.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()), body));
            var reply = fake.Respond(Interlocked.Increment(ref fake.calls));
            if (reply.Delay is { } d) await Task.Delay(d, ctx.RequestAborted);
            ctx.Response.StatusCode = reply.Status;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(reply.Body);
        });
        await app.StartAsync();
        fake.Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return fake;
    }

    public int Count => Requests.Count;

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }

    /// <summary>The body of a successful answer, with the text the model "wrote".</summary>
    public static FakeReply Message(string text, string stopReason = "end_turn", int input = 1800, int output = 300) => new(200, JsonSerializer.Serialize(new
    {
        id = "msg_fake", type = "message", role = "assistant", model = "claude-haiku-5-5",
        content = new[] { new { type = "text", text } }, stop_reason = stopReason, stop_sequence = (string?)null,
        usage = new { input_tokens = input, output_tokens = output },
    }));

    public static FakeReply Ok(string json) => Message(json);

    /// <summary>The answer of the model as the schema wants it: one row per (first, last) pair.</summary>
    public static string Rows(params (string First, string Last)[] people) => JsonSerializer.Serialize(new
    {
        rows = people.Select(p => new { firstName = p.First, lastName = p.Last, email = "", phone = "", callSign = "", birthDate = "", street = "", postalCode = "", city = "", entryDate = "" }),
        illegible = false,
    });

    public static FakeReply Error(int status, string text = "oops") => new(status, JsonSerializer.Serialize(new { type = "error", error = new { type = "api_error", message = text } }));
}

/// <summary>Records every log line of every level, to prove that neither key nor content get into the log.</summary>
internal sealed class EverythingLog : ILoggerProvider, ILogger
{
    public ConcurrentQueue<string> Entries { get; } = new();
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> text) =>
        Entries.Enqueue(text(state, ex) + (ex is null ? "" : " | " + ex));
    public void Dispose() { }
}

internal sealed class RecognitionApp : WebApplicationFactory<Program>
{
    public const string Key = "sk-test-NOT-A-REAL-KEY-0123456789";
    private readonly string connection;
    private readonly Dictionary<string, string?> settings;
    public FakeClaude Fake { get; }
    public FixedClock Clock { get; } = new(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero));
    public EverythingLog Log { get; } = new();

    public RecognitionApp(PostgresFixture pg, FakeClaude fake, Dictionary<string, string?>? settings = null)
    {
        // The limited account of the app, like in operation.
        connection = pg.NewDatabase("r");
        Fake = fake;
        this.settings = new()
        {
            ["Recognition:ApiKey"] = Key, ["Recognition:BaseUrl"] = fake.Url, ["Recognition:RetryDelaySeconds"] = "0", ["Recognition:MaxParallel"] = "2",
        };
        foreach (var (k, v) in settings ?? []) this.settings[k] = v;
    }

    protected override void ConfigureWebHost(IWebHostBuilder b)
    {
        b.UseSetting("ConnectionStrings:Db", connection);
        b.UseSetting("VM_ROLE", "api");
        b.UseSetting("Db:MigrateOnStart", "false");
        b.UseSetting("Club:Iban", "AT611904300234573201");
        b.UseSetting("PublicUrl", "https://app.example.org");
        foreach (var (k, v) in settings) b.UseSetting(k, v);
        b.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(Clock);
            s.AddSingleton<ILoggerProvider>(Log);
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

    public Task InScopeAsync(Func<IServiceProvider, VereinsDb, Task> work) => InScopeAsync(async (sp, db) => { await work(sp, db); return 0; });

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null, string roles = "praesident", string? user = null)
    {
        var r = new HttpRequestMessage(method, url);
        r.Headers.Add("X-Test-Roles", roles);
        if (user is not null) r.Headers.Add("X-Test-Sub", user);
        if (body is not null) r.Content = JsonContent.Create(body);
        return CreateClient().SendAsync(r);
    }

    public async Task<JsonElement> JsonAsync(HttpMethod method, string url, object? body = null, string roles = "praesident", string? user = null)
    {
        var res = await SendAsync(method, url, body, roles, user);
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    public async Task<string> ErrorAsync(HttpMethod method, string url, object? body = null)
    {
        var res = await SendAsync(method, url, body);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    }

    public async Task<HttpResponseMessage> UploadAsync(Guid source, byte[] file, string name = "scan.jpg", string? user = null)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(file), "file", name } };
        var r = new HttpRequestMessage(HttpMethod.Post, $"/api/takeover/sources/{source}/images") { Content = form };
        r.Headers.Add("X-Test-Roles", "praesident");
        if (user is not null) r.Headers.Add("X-Test-Sub", user);
        return await CreateClient().SendAsync(r);
    }

    public async Task<Guid> SourceAsync(string kind = "MemberList", string name = "Liste") =>
        (await JsonAsync(HttpMethod.Post, "/api/takeover/sources", new { kind, name })).GetProperty("id").GetGuid();

    public async Task<Guid> UploadedAsync(Guid source, byte[]? file = null)
    {
        var res = await UploadAsync(source, file ?? Pictures.Jpeg(800, 600, 7));
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    public string Destination => $"{new Uri(Fake.Url).Authority}|claude-haiku-5-5";

    public Task<JsonElement> ReleaseAsync(params Guid[] ids) => JsonAsync(HttpMethod.Post, "/api/takeover/images/release", new { ids, destination = Destination });

    /// <summary>Switch, entry and release as the Präsidium would do them. Each piece can be left out to test what it protects.</summary>
    public async Task PrepareAsync(bool enabled = true, bool entry = true, bool released = true, bool complete = true, bool ended = false)
    {
        await InScopeAsync(async (_, db) =>
        {
            if (enabled) db.RecognitionSettings.Add(new RecognitionSetting { Enabled = true, UpdatedAt = Clock.Now, UpdatedBy = "praesident" });
            if (entry)
            {
                var activity = new ProcessingActivity { Title = "Übernahme", UpdatedAt = Clock.Now, UpdatedBy = "praesident" };
                db.ProcessingActivities.Add(activity);
                db.Processors.Add(new Processor
                {
                    Name = "Testdienst", Kind = ProcessorKind.Processor, ServiceKey = ExternalServices.AiRecognition, Purpose = "Lesen", DataCategories = "Bilder", Place = "Test",
                    ThirdCountry = true, Safeguards = "Standardvertragsklauseln", AgreementDate = complete ? new DateOnly(2026, 12, 1) : null, AgreementUrl = "https://example.org/avv",
                    ActivityIds = [activity.Id], EndedOn = ended ? new DateOnly(2026, 12, 10) : null,
                    ReleasedAt = released ? Clock.Now : null, ReleasedBy = released ? "praesident" : null, UpdatedAt = Clock.Now, UpdatedBy = "praesident",
                });
            }
            await db.SaveChangesAsync();
        });
    }

    public Task<RecognitionJob> JobAsync(Guid id) => InScopeAsync((_, db) => db.RecognitionJobs.AsNoTracking().SingleAsync(j => j.Id == id));

    /// <summary>One run of the worker in its own scope, like a worker process.</summary>
    public Task<int> RunWorkerAsync() => InScopeAsync((sp, _) => sp.GetRequiredService<RecognitionProcessor>().RunOnceAsync());

    /// <summary>Puts a job in the queue without the checks of the API: what an earlier release left there.</summary>
    public Task QueueAsync(Guid id, string? destination = null) => InScopeAsync(async (_, db) =>
    {
        var job = await db.RecognitionJobs.SingleAsync(j => j.Id == id);
        job.Status = RecognitionStatus.Released;
        (job.ReleasedAt, job.ReleasedBy, job.ReleasedFor) = (Clock.Now, "praesident", destination ?? Destination);
        await db.SaveChangesAsync();
    });
}

/// <summary>Invented pictures: a list of invented people drawn on a white sheet, with optional metadata.</summary>
internal static class Pictures
{
    public static byte[] Jpeg(int w, int h, int seed = 1, bool alpha = false) => Encode(Draw(w, h, seed, alpha), SKEncodedImageFormat.Jpeg);

    public static byte[] Png(int w, int h, int seed = 1, bool alpha = false) => Encode(Draw(w, h, seed, alpha), SKEncodedImageFormat.Png);

    private static SKBitmap Draw(int w, int h, int seed, bool alpha)
    {
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, alpha ? SKAlphaType.Premul : SKAlphaType.Opaque));
        using var c = new SKCanvas(bmp);
        c.Clear(alpha ? SKColors.Transparent : SKColors.White);
        using var p = new SKPaint { Color = new SKColor((byte)(seed * 31 % 200), 60, 90) };
        for (var y = 20; y < h - 10; y += 24) c.DrawRect(10, y, w * (0.3f + (y * seed % 50) / 100f), 8, p);
        c.DrawRect(0, 0, 40, 20, new SKPaint { Color = SKColors.Red }); // the top left corner shows the orientation
        return bmp;
    }

    private static byte[] Encode(SKBitmap b, SKEncodedImageFormat f)
    {
        using var image = SKImage.FromBitmap(b);
        return image.Encode(f, 90).ToArray();
    }

    /// <summary>Inserts an APP1 segment (EXIF) with the orientation and a marker text, as phones write them, after the start of a JPEG.</summary>
    public static byte[] WithExif(byte[] jpeg, int orientation, string marker)
    {
        var tiff = new List<byte> { (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0, 0, 0, 0, 0 };
        var payload = Encoding.ASCII.GetBytes("Exif\0\0").Concat(tiff).Concat(Encoding.ASCII.GetBytes(marker)).ToArray();
        var length = payload.Length + 2;
        var comment = Encoding.ASCII.GetBytes("COMMENT-" + marker);
        return [0xFF, 0xD8, 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. payload, 0xFF, 0xFE, (byte)((comment.Length + 2) >> 8), (byte)(comment.Length + 2), .. comment, .. jpeg.Skip(2)];
    }

    public static (int W, int H) Size(byte[] image)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(image))!;
        return (codec.Info.Width, codec.Info.Height);
    }
}
