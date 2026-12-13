using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Recognition;

namespace Vereinsmeier.Tests;

/// <summary>Safety properties of the recognition: redirects, switching off while waiting, old releases, odd answers, environment variables, stored image segments. Only local fake servers.</summary>
[Trait("Category", "Integration")]
public class RecognitionSafetyTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private async Task<(RecognitionApp App, FakeClaude Fake)> StartAsync(Dictionary<string, string?>? settings = null)
    {
        var fake = await FakeClaude.StartAsync();
        var app = new RecognitionApp(pg, fake, settings);
        await app.PrepareAsync();
        return (app, fake);
    }

    private static async Task WorkAsync(RecognitionApp app, Guid id)
    {
        try { await app.InScopeAsync((sp, _) => sp.GetRequiredService<RecognitionProcessor>().ProcessAsync(id)); }
        catch (Exception ex) { app.Log.Entries.Enqueue("WORKER " + LogText.Describe(ex)); }
    }

    /// <summary>A server that only answers with a redirect to the given address.</summary>
    private static async Task<(WebApplication App, string Url)> RedirectAsync(int status, string target)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        var web = b.Build();
        web.Run(c => { c.Response.StatusCode = status; c.Response.Headers.Location = target + "/v1/messages"; return Task.CompletedTask; });
        await web.StartAsync();
        return (web, web.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    }

    [Theory]
    [InlineData(307)]
    [InlineData(308)]
    [InlineData(302)]
    public async Task a_redirect_does_not_take_picture_or_key_to_another_server(int status)
    {
        await using var other = await FakeClaude.StartAsync();
        var (web, url) = await RedirectAsync(status, other.Url);
        await using var webScope = web;
        await using var app = new RecognitionApp(pg, other, new() { ["Recognition:BaseUrl"] = url });
        await app.PrepareAsync();
        var id = await app.UploadedAsync(await app.SourceAsync());
        await app.QueueAsync(id, $"{new Uri(url).Authority}|claude-haiku-5-5");
        await app.RunWorkerAsync();
        Assert.True(other.Count == 0, $"another server got {other.Count} request(s), key: {other.Requests.Any(r => r.Headers.Values.Any(v => v.Contains(RecognitionApp.Key)))}, picture: {other.Requests.Any(r => r.Body.Contains("image/jpeg"))}");
    }

    [Fact]
    public async Task switching_off_while_the_worker_waits_for_the_limits_stops_the_request()
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        var source = await app.SourceAsync();
        var id = await app.UploadedAsync(source);
        await app.ReleaseAsync(id);
        await using var gate = new Npgsql.NpgsqlConnection(app.Services.GetRequiredService<IConfiguration>()["ConnectionStrings:Db"]!);
        await gate.OpenAsync();
        await using var tx = await gate.BeginTransactionAsync();
        await new Npgsql.NpgsqlCommand($"SELECT pg_advisory_xact_lock({RecognitionModel.UsageLock})", gate, tx).ExecuteNonQueryAsync();
        var work = WorkAsync(app, id);
        await Task.Delay(2500);
        await app.JsonAsync(HttpMethod.Put, "/api/recognition/enabled", new { enabled = false });
        await app.JsonAsync(HttpMethod.Delete, "/api/takeover");
        await tx.CommitAsync();
        await work;
        Assert.True(fake.Count == 0, $"sent {fake.Count} after switching off and deleting everything; jobs left {await app.InScopeAsync((_, db) => db.RecognitionJobs.CountAsync())}");
    }

    [Fact]
    public async Task a_release_does_not_come_back_when_the_function_was_off_in_between()
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        var id = await app.UploadedAsync(await app.SourceAsync());
        await app.ReleaseAsync(id);
        // The worker does not run in between (restart, or both clicks within one poll interval).
        app.Clock.Now = app.Clock.Now.AddMinutes(1);
        await app.JsonAsync(HttpMethod.Put, "/api/recognition/enabled", new { enabled = false });
        app.Clock.Now = app.Clock.Now.AddDays(20);
        await app.JsonAsync(HttpMethod.Put, "/api/recognition/enabled", new { enabled = true });
        await app.RunWorkerAsync();
        Assert.Equal(0, fake.Count);
    }

    [Fact]
    public async Task a_key_with_a_line_break_does_not_get_into_the_log()
    {
        var (app, fake) = await StartAsync(new() { ["Recognition:ApiKey"] = RecognitionApp.Key + "\n" });
        await using var a = app; await using var f = fake;
        var id = await app.UploadedAsync(await app.SourceAsync());
        await app.ReleaseAsync(id);
        await WorkAsync(app, id);
        var hits = app.Log.Entries.Where(e => e.Contains(RecognitionApp.Key)).ToList();
        Assert.True(hits.Count == 0, $"{hits.Count} line(s): {hits.FirstOrDefault()}; requests {fake.Count}; job {(await app.JobAsync(id)).Status}");
    }

    [Theory]
    [InlineData("<html>Wartung GEHEIMTEXT</html>")]
    [InlineData("{\"GEHEIMTEXT\":1}")]
    [InlineData("{\"id\":\"x\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"m\",\"content\":\"GEHEIMTEXT\",\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}")]
    [InlineData("")]
    public async Task an_answer_of_another_shape_ends_the_job_and_stays_out_of_the_log(string body)
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        fake.Respond = _ => new FakeReply(200, body);
        var id = await app.UploadedAsync(await app.SourceAsync());
        await app.ReleaseAsync(id);
        await WorkAsync(app, id);
        var status = (await app.JobAsync(id)).Status;
        var logged = app.Log.Entries.FirstOrDefault(e => e.Contains("GEHEIMTEXT"));
        Assert.True(status == RecognitionStatus.Failed && logged is null, $"job {status}; log: {logged ?? "clean"}; worker: {app.Log.Entries.FirstOrDefault(e => e.StartsWith("WORKER", StringComparison.Ordinal))}");
    }

    [Fact]
    public async Task the_read_values_of_the_list_go_when_a_person_confirmed_them()
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        fake.Respond = _ => FakeClaude.Ok(FakeClaude.Rows(("Ottilie", "Quellenfrei"), ("Anna", "Probe")));
        var id = await app.UploadedAsync(await app.SourceAsync());
        await app.ReleaseAsync(id);
        await app.RunWorkerAsync();
        // The person removes Ottilie from the suggestion and confirms only Anna.
        await app.JsonAsync(HttpMethod.Post, $"/api/takeover/images/{id}/confirm", new { rows = new[] { new Dictionary<string, string> { ["FirstName"] = "Anna", ["LastName"] = "Probe" } } });
        Assert.DoesNotContain("Quellenfrei", (await app.JobAsync(id)).Result ?? "");
    }

    [Fact]
    public async Task the_same_picture_in_two_sources_released_together_is_sent_once()
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        var picture = Pictures.Jpeg(700, 500, 5);
        var one = await app.UploadedAsync(await app.SourceAsync("MemberList", "A"), picture);
        var two = await app.UploadedAsync(await app.SourceAsync("ApplicationForms", "B"), picture);
        await app.ReleaseAsync(one, two);
        await app.RunWorkerAsync();
        await app.RunWorkerAsync();
        Assert.Equal(1, fake.Count);
    }

    [Fact]
    public async Task the_limit_holds_with_many_workers()
    {
        var (app, fake) = await StartAsync(new() { ["Recognition:DailyImageLimit"] = "3" });
        await using var a = app; await using var f = fake;
        var source = await app.SourceAsync();
        var ids = new List<Guid>();
        for (var i = 1; i <= 8; i++) ids.Add(await app.UploadedAsync(source, Pictures.Jpeg(500, 400, i)));
        await app.ReleaseAsync([.. ids]);
        await Task.WhenAll(ids.Concat(ids).Select(i => WorkAsync(app, i)));
        Assert.Equal(3, fake.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ANTHROPIC_AUTH_TOKEN")]
    [InlineData("ANTHROPIC_API_KEY")]
    [InlineData("ANTHROPIC_BASE_URL")]
    public async Task variables_of_the_sdk_change_nothing(string name)
    {
        if (name != "") Environment.SetEnvironmentVariable(name, name == "ANTHROPIC_BASE_URL" ? "http://127.0.0.1:9" : "x-env: env-value");
        try
        {
            var (app, fake) = await StartAsync();
            await using var a = app; await using var f = fake;
            var id = await app.UploadedAsync(await app.SourceAsync());
            await app.ReleaseAsync(id);
            await WorkAsync(app, id);
            var headers = string.Join(" | ", fake.Requests.SelectMany(r => r.Headers.Select(h => h.Key + "=" + h.Value)));
            Assert.True(fake.Count == 1 && !headers.Contains("env-value") && headers.Contains(RecognitionApp.Key), $"{fake.Count}: {headers}");
        }
        finally { if (name != "") Environment.SetEnvironmentVariable(name, null); }
    }

    [Fact]
    public async Task only_plain_jpeg_segments_are_stored()
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        var jpeg = Pictures.WithExif(Pictures.Jpeg(600, 400, 3), 6, "GPSMARKE");
        // A profile, a text segment and a second picture after the end.
        byte[] profile = [0xFF, 0xE2, 0, 30, .. "ICC_PROFILE\0\u0001\u0001PROFILMARKE12"u8];
        profile[3] = (byte)(profile.Length - 2);
        byte[] file = [0xFF, 0xD8, .. profile, .. jpeg.Skip(2), .. "ANHANG"u8, .. Pictures.Jpeg(100, 100, 9)];
        var id = await app.UploadedAsync(await app.SourceAsync(), file);
        var bytes = await app.InScopeAsync((_, db) => db.RecognitionImages.Where(i => i.Id == id).Select(i => i.Bytes).SingleAsync());
        var text = System.Text.Encoding.Latin1.GetString(bytes);
        foreach (var m in new[] { "GPSMARKE", "PROFILMARKE", "ANHANG", "Exif", "ICC_PROFILE" }) Assert.DoesNotContain(m, text);
        Assert.Equal(bytes.Length - 2, text.LastIndexOf("ÿÙ", StringComparison.Ordinal));
        foreach (var role in new[] { "kassier", "rechnungspruefer", "mitglied" })
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, $"/api/takeover/images/{id}/file", null, role)).StatusCode);
    }


    private static Task ProcessorAsync(RecognitionApp app, Func<Vereinsmeier.Api.Privacy.ProcessorService, Vereinsmeier.Api.Privacy.Processor, Task> act) => app.InScopeAsync(async (sp, db) =>
        await act(sp.GetRequiredService<Vereinsmeier.Api.Privacy.ProcessorService>(), await db.Processors.AsNoTracking().SingleAsync()));

    /// <summary>The first answer is an error; during the wait before the second attempt the approval goes and comes back.</summary>
    [Theory]
    [InlineData("switch")]
    [InlineData("entry")]
    public async Task a_job_between_two_attempts_loses_its_release_as_well(string how)
    {
        var (app, fake) = await StartAsync(new() { ["Recognition:RetryDelaySeconds"] = "4", ["Recognition:MaxAttempts"] = "3" });
        await using var a = app; await using var f = fake;
        fake.Respond = n => n == 1 ? FakeClaude.Error(529) : FakeClaude.Ok(FakeClaude.Rows(("Anna", "Probe")));
        var id = await app.UploadedAsync(await app.SourceAsync());
        await app.ReleaseAsync(id);
        var work = WorkAsync(app, id);
        for (var i = 0; i < 100 && fake.Count == 0; i++) await Task.Delay(50);
        await Task.Delay(700);
        if (how == "switch")
        {
            await app.JsonAsync(HttpMethod.Put, "/api/recognition/enabled", new { enabled = false });
            await app.JsonAsync(HttpMethod.Put, "/api/recognition/enabled", new { enabled = true });
        }
        else
        {
            await ProcessorAsync(app, (s, p) => s.WithdrawAsync(p.Id));
            await ProcessorAsync(app, (s, p) => s.ReleaseAsync(p.Id, p.UpdatedAt));
        }
        await work;
        Assert.True(fake.Count == 1, $"{how}: {fake.Count} requests; job {(await app.JobAsync(id)).Status}");
    }

    /// <summary>The worker takes a waiting picture at the same moment: switching off must win, not end with "changed by somebody else".</summary>
    [Theory]
    [InlineData("switch")]
    [InlineData("entry")]
    public async Task switching_off_does_not_fail_because_a_worker_takes_a_picture(string how)
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        var id = await app.UploadedAsync(await app.SourceAsync());
        await app.ReleaseAsync(id);
        await using var worker = new Npgsql.NpgsqlConnection(app.Services.GetRequiredService<IConfiguration>()["ConnectionStrings:Db"]!);
        await worker.OpenAsync();
        await using var tx = await worker.BeginTransactionAsync();
        Assert.Equal(1, await new Npgsql.NpgsqlCommand($"UPDATE recognition_jobs SET claimed_at = now() WHERE id = '{id}'", worker, tx).ExecuteNonQueryAsync());
        string result = "done";
        var off = Task.Run(async () =>
        {
            try
            {
                if (how == "switch") { var r = await app.SendAsync(HttpMethod.Put, "/api/recognition/enabled", new { enabled = false }); result = $"{(int)r.StatusCode}"; }
                else await ProcessorAsync(app, (s, p) => s.WithdrawAsync(p.Id));
            }
            catch (Exception ex) { result = ex.GetType().Name; }
        });
        await Task.Delay(2000);
        await tx.CommitAsync();
        await off;
        var allowed = await app.InScopeAsync(async (sp, _) => (await sp.GetRequiredService<RecognitionGate>().MissingAsync()).Count == 0);
        Assert.True(!allowed, $"{how}: answer {result}, sending is still allowed");
    }

    [Fact]
    public async Task the_same_picture_released_in_parallel_is_sent_once_and_not_never()
    {
        var (app, fake) = await StartAsync(new() { ["Recognition:DailyImageLimit"] = "500" });
        await using var a = app; await using var f = fake;
        var s1 = await app.SourceAsync("MemberList", "A");
        var s2 = await app.SourceAsync("ApplicationForms", "B");
        var counts = new List<int>();
        for (var i = 1; i <= 12; i++)
        {
            var p = Pictures.Jpeg(400, 300 + i, i);
            var one = await app.UploadedAsync(s1, p);
            var two = await app.UploadedAsync(s2, p);
            var before = fake.Count;
            await Task.WhenAll(Task.Run(() => app.ReleaseAsync(one)), Task.Run(() => app.ReleaseAsync(two)));
            await Task.WhenAll(Task.Run(() => WorkAsync(app, one)), Task.Run(() => WorkAsync(app, two)), Task.Run(() => WorkAsync(app, one)));
            counts.Add(fake.Count - before);
        }
        Assert.True(counts.All(c => c == 1), "requests per picture: " + string.Join(",", counts));
    }

    [Theory]
    [InlineData(301)]
    [InlineData(303)]
    public async Task other_redirects_are_not_followed(int status) => await a_redirect_does_not_take_picture_or_key_to_another_server(status);

    private static List<int> Helpers() => Directory.GetDirectories("/proc").Select(d => int.TryParse(Path.GetFileName(d), out var n) ? n : 0).Where(n => n > 0)
        .Where(n => { try { return File.ReadAllText($"/proc/{n}/cmdline").Contains("image-prepare"); } catch (Exception) { return false; } }).ToList();

    [Theory]
    [InlineData("KILL")]
    [InlineData("cancel")]
    public async Task a_helper_that_dies_or_is_cancelled_gives_a_clear_error_and_nothing_stays(string how)
    {
        using var cts = new CancellationTokenSource();
        var work = ImagePreparation.PrepareAsync(Pictures.Jpeg(4900, 4900, 3), new RecognitionOptions(), cts.Token);
        List<int> pids = [];
        for (var i = 0; i < 200 && pids.Count == 0; i++) { await Task.Delay(5); pids = Helpers(); }
        Assert.NotEmpty(pids);
        if (how == "cancel") cts.Cancel();
        else foreach (var p in pids) System.Diagnostics.Process.Start("kill", ["-" + how, p.ToString()])!.WaitForExit();
        var ex = await Record.ExceptionAsync(() => work);
        Assert.True(how == "cancel" ? ex is OperationCanceledException : ex is Vereinsmeier.Api.Members.DomainException, $"{ex?.GetType().Name}: {ex?.Message}");
        Assert.Empty(Helpers());
    }


    [Fact]
    public async Task the_key_goes_in_the_documented_header_and_nowhere_else()
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        var id = await app.UploadedAsync(await app.SourceAsync());
        await app.ReleaseAsync(id);
        await app.RunWorkerAsync();
        var headers = Assert.Single(fake.Requests).Headers;
        Assert.Equal("Bearer " + RecognitionApp.Key, headers["authorization"]);
        Assert.Single(headers, h => h.Value.Contains(RecognitionApp.Key));
        Assert.False(headers.ContainsKey("x-api-key"));
    }

    [Fact]
    public async Task extra_headers_from_the_environment_stop_the_function()
    {
        // The option is read from ANTHROPIC_CUSTOM_HEADERS when the options are created; a test sets it directly, not the process environment.
        var (app, fake) = await StartAsync(new() { ["Recognition:CustomHeadersInEnvironment"] = "true" });
        await using var a = app; await using var f = fake;
        var id = await app.UploadedAsync(await app.SourceAsync());
        Assert.Contains("ANTHROPIC_CUSTOM_HEADERS", await app.ErrorAsync(HttpMethod.Post, "/api/takeover/images/release", new { ids = new[] { id }, destination = app.Destination }));
        await app.QueueAsync(id);
        await app.RunWorkerAsync();
        Assert.Equal(0, fake.Count);
    }

    [Theory]
    [InlineData("sk-ok-1234", true)]
    [InlineData("  sk-ok-1234\n", true)]
    [InlineData("sk-with space", false)]
    [InlineData("sk-line\nbreak", false)]
    [InlineData("sk-ümlaut", false)]
    [InlineData("", false)]
    public void a_key_is_trimmed_and_must_be_plain(string key, bool valid) => Assert.Equal(valid, new RecognitionOptions { ApiKey = key }.KeyConfigured);

    [Fact]
    public async Task a_released_picture_loses_its_release_when_the_entry_of_the_service_is_changed_or_withdrawn()
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        var source = await app.SourceAsync();
        var one = await app.UploadedAsync(source, Pictures.Jpeg(500, 400, 1));
        var two = await app.UploadedAsync(source, Pictures.Jpeg(500, 400, 2));
        await app.ReleaseAsync(one);
        await app.InScopeAsync(async (sp, db) =>
        {
            var processors = sp.GetRequiredService<Vereinsmeier.Api.Privacy.ProcessorService>();
            var p = await db.Processors.AsNoTracking().SingleAsync();
            await processors.WithdrawAsync(p.Id);
        });
        Assert.Equal(RecognitionStatus.Uploaded, (await app.JobAsync(one)).Status);
        // Approved again: the old release does not come back, a new one is needed.
        await app.InScopeAsync(async (sp, db) =>
        {
            var processors = sp.GetRequiredService<Vereinsmeier.Api.Privacy.ProcessorService>();
            var p = await db.Processors.AsNoTracking().SingleAsync();
            await processors.ReleaseAsync(p.Id, p.UpdatedAt);
        });
        await app.RunWorkerAsync();
        Assert.Equal(0, fake.Count);
        await app.ReleaseAsync(two);
        await app.InScopeAsync(async (sp, db) =>
        {
            var processors = sp.GetRequiredService<Vereinsmeier.Api.Privacy.ProcessorService>();
            var p = await db.Processors.AsNoTracking().SingleAsync();
            await processors.SaveAsync(p.Id, new Vereinsmeier.Api.Privacy.ProcessorInput(p.Name, p.Kind, p.ServiceKey, p.Purpose + " geändert", p.DataCategories, p.Place, p.ThirdCountry, p.Safeguards, p.AgreementDate, p.AgreementUrl, p.ActivityIds, p.EndedOn));
        });
        Assert.Equal(RecognitionStatus.Uploaded, (await app.JobAsync(two)).Status);
        await app.RunWorkerAsync();
        Assert.Equal(0, fake.Count);
    }

    [Fact]
    public async Task the_same_picture_is_not_sent_while_it_is_on_its_way_in_another_job()
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        var picture = Pictures.Jpeg(700, 500, 6);
        var one = await app.UploadedAsync(await app.SourceAsync("MemberList", "A"), picture);
        var two = await app.UploadedAsync(await app.SourceAsync("MemberList", "B"), picture);
        await app.ReleaseAsync(one);
        // Both queued (a second click, or an old release): the worker still sends the picture once.
        await app.QueueAsync(two);
        await app.InScopeAsync((_, db) => db.RecognitionJobs.Where(j => j.Id == one).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, RecognitionStatus.Sending).SetProperty(j => j.SentAt, app.Clock.Now).SetProperty(j => j.ClaimedAt, app.Clock.Now)));
        await app.RunWorkerAsync();
        Assert.Equal(0, fake.Count);
        Assert.Equal(RecognitionStatus.Uploaded, (await app.JobAsync(two)).Status);
    }

    [Fact]
    public async Task a_picture_above_the_pixel_limit_is_refused_with_a_clear_text()
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        var source = await app.SourceAsync();
        var big = Pictures.Png(5200, 5200, 1);
        var res = await app.UploadAsync(source, big);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, res.StatusCode);
        Assert.Contains("höchstens 25 Megapixel", System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task the_erasure_of_a_person_of_the_list_names_the_pictures_as_an_open_point()
    {
        var (app, fake) = await StartAsync();
        await using var a = app; await using var f = fake;
        fake.Respond = _ => FakeClaude.Ok(FakeClaude.Rows(("Erna", "Liste")));
        var id = await app.UploadedAsync(await app.SourceAsync());
        await app.ReleaseAsync(id);
        await app.RunWorkerAsync();
        await app.JsonAsync(HttpMethod.Post, $"/api/takeover/images/{id}/confirm", new { rows = new[] { new Dictionary<string, string> { ["FirstName"] = "Erna", ["LastName"] = "Liste", ["Email"] = "erna@example.org" } } });
        var request = await app.JsonAsync(HttpMethod.Post, "/api/privacy/requests", new { kind = "Erasure", receivedOn = "2026-12-12", name = "Erna Liste", email = "erna@example.org" });
        await app.JsonAsync(HttpMethod.Post, $"/api/privacy/requests/{request.GetProperty("id").GetGuid()}/identity", new { method = "Antwort auf die Adresse" });
        var preview = await app.JsonAsync(HttpMethod.Get, $"/api/privacy/requests/{request.GetProperty("id").GetGuid()}/erasure");
        Assert.Contains("Bilder von Listen", preview.GetProperty("manual").ToString());
        Assert.Contains("Bilder von Listen", preview.GetProperty("stays").ToString());
    }
}

/// <summary>Only in a container with a memory limit: VM_PICTURE names the file.</summary>
public class RecognitionPictureLimitTests
{
    [Fact]
    public async Task Measure()
    {
        if (Environment.GetEnvironmentVariable("VM_PICTURE") is not { } path) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string result;
        using var cts = new CancellationTokenSource(5000);
        try { var p = await ImagePreparation.PrepareAsync(await File.ReadAllBytesAsync(path), new RecognitionOptions(), cts.Token); result = $"{p.Width}x{p.Height}"; }
        catch (Exception ex) { result = ex.GetType().Name; }
        Assert.Fail($"MEASURE {Path.GetFileName(path)} {result} {sw.ElapsedMilliseconds} ms, peak {new FileInfo("/proc/self/status").Exists switch { true => File.ReadLines("/proc/self/status").First(l => l.StartsWith("VmHWM", StringComparison.Ordinal)), _ => "" }}");
    }
}
