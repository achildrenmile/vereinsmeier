using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Vereinsmeier.Tests;

/// <summary>UC-H-02, ADR 0018: the help clips are files in a directory; the app lists and serves them to signed-in users only.</summary>
[Trait("Category", "Integration")]
public sealed class HelpVideoTests(PostgresFixture pg) : IClassFixture<PostgresFixture>, IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("vm-clips-").FullName;
    private static readonly byte[] Video = Enumerable.Range(0, 1000).Select(i => (byte)(i % 251)).ToArray();
    private const string Captions = "WEBVTT\nLanguage: de\n\n1\n00:00:00.000 --> 00:00:03.000\nKlicke auf Speichern.\n";
    private const string Hash = "0123456789abcdef0123456789abcdef";

    public void Dispose() => Directory.Delete(directory, true);

    private void Clip(string id, string? hash = Hash, bool video = true, bool captions = true, string? meta = null, string article = "belege", string? playlist = "einfuehrung", int order = 1)
    {
        if (video) File.WriteAllBytes(Path.Combine(directory, id + ".mp4"), Video);
        if (captions) File.WriteAllText(Path.Combine(directory, id + ".vtt"), Captions);
        File.WriteAllText(Path.Combine(directory, id + ".json"), meta ?? JsonSerializer.Serialize(new
        {
            id, title = "Einen Beleg ablegen", article, playlist, order, duration = 61.5, hash, width = 1280, height = 720, renderer = 1,
        }));
    }

    private WebApplicationFactory<Program> Factory(string? path) => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("ConnectionStrings:Db", pg.NewDatabase("v"));
        b.UseSetting("VM_ROLE", "api");
        b.UseSetting("Db:MigrateOnStart", "false");
        b.UseSetting("Club:Iban", "AT611904300234573201");
        if (path is not null) b.UseSetting("Help:VideosPath", path);
        b.ConfigureServices(s => s.AddAuthentication(o => { o.DefaultAuthenticateScheme = "test"; o.DefaultChallengeScheme = "test"; })
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { }));
    });

    private static HttpRequestMessage Get(string url, string? role = "mitglied", Action<HttpRequestHeaders>? headers = null)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, url);
        if (role is not null) r.Headers.Add("X-Test-Roles", role);
        headers?.Invoke(r.Headers);
        return r;
    }

    [Fact]
    public async Task Without_a_directory_there_are_no_clips_and_no_error()
    {
        await using var f = Factory(null);
        var res = await f.CreateClient().SendAsync(Get("/api/help/videos"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("[]", await res.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await f.CreateClient().SendAsync(Get("/api/help/videos/beleg-ablegen/video"))).StatusCode);
    }

    [Fact]
    public async Task A_directory_that_does_not_exist_is_the_same_as_none()
    {
        await using var f = Factory(Path.Combine(directory, "nothing-here"));
        Assert.Equal("[]", await (await f.CreateClient().SendAsync(Get("/api/help/videos"))).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_list_holds_complete_clips_in_playlist_order()
    {
        Clip("zweites-video", order: 2);
        Clip("erstes-video", order: 1);
        Clip("ohne-playlist", playlist: null, order: 0);
        Clip("ohne-ton-datei", video: false);
        Clip("ohne-untertitel", captions: false);
        await using var f = Factory(directory);
        var list = await (await f.CreateClient().SendAsync(Get("/api/help/videos"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["erstes-video", "zweites-video", "ohne-playlist"], list.EnumerateArray().Select(c => c.GetProperty("id").GetString()!).ToArray());
        var first = list[0];
        Assert.Equal("belege", first.GetProperty("article").GetString());
        Assert.Equal("einfuehrung", first.GetProperty("playlist").GetString());
        Assert.Equal(61.5, first.GetProperty("duration").GetDouble());
        Assert.Equal(Video.Length, first.GetProperty("bytes").GetInt64());
        Assert.Equal(Hash, first.GetProperty("hash").GetString());
    }

    [Fact]
    public async Task A_broken_description_hides_only_that_clip()
    {
        Clip("gut");
        Clip("kaputt", meta: "{ not json");
        Clip("fremde-id", meta: JsonSerializer.Serialize(new { id = "andere", title = "x", article = "belege", duration = 5, hash = Hash }));
        Clip("ohne-titel", meta: JsonSerializer.Serialize(new { id = "ohne-titel", title = "", article = "belege", duration = 5, hash = Hash }));
        Clip("schlechter-hash", hash: "../../etc");
        Clip("artikel-pfad", article: "../x");
        await using var f = Factory(directory);
        var list = await (await f.CreateClient().SendAsync(Get("/api/help/videos"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["gut"], list.EnumerateArray().Select(c => c.GetProperty("id").GetString()!).ToArray());
    }

    [Fact]
    public async Task The_video_is_served_with_type_length_and_an_etag_and_the_browser_asks_again()
    {
        Clip("beleg-ablegen");
        await using var f = Factory(directory);
        var http = f.CreateClient();
        var res = await http.SendAsync(Get("/api/help/videos/beleg-ablegen/video"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("video/mp4", res.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Video, await res.Content.ReadAsByteArrayAsync());
        Assert.Equal("bytes", res.Headers.AcceptRanges.Single());
        Assert.True(res.Headers.CacheControl is { NoCache: true, Private: true, NoStore: false });
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        var etag = res.Headers.ETag;
        Assert.NotNull(etag);
        Assert.Contains(Hash, etag!.Tag);

        // Unchanged: 304 without the file.
        var again = await http.SendAsync(Get("/api/help/videos/beleg-ablegen/video", headers: h => h.IfNoneMatch.Add(etag)));
        Assert.Equal(HttpStatusCode.NotModified, again.StatusCode);

        // A clip that was rendered again has another hash, so the old tag no longer matches.
        Clip("beleg-ablegen", hash: "fedcba9876543210fedcba9876543210");
        var fresh = await http.SendAsync(Get("/api/help/videos/beleg-ablegen/video", headers: h => h.IfNoneMatch.Add(etag)));
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
    }

    [Fact]
    public async Task Ranges_give_206_with_the_right_bytes_and_a_wrong_range_gives_416()
    {
        Clip("beleg-ablegen");
        await using var f = Factory(directory);
        var http = f.CreateClient();
        var part = await http.SendAsync(Get("/api/help/videos/beleg-ablegen/video", headers: h => h.Range = new RangeHeaderValue(100, 199)));
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(Video[100..200], await part.Content.ReadAsByteArrayAsync());
        Assert.Equal("bytes 100-199/1000", part.Content.Headers.ContentRange?.ToString());
        var tail = await http.SendAsync(Get("/api/help/videos/beleg-ablegen/video", headers: h => h.Range = new RangeHeaderValue(990, null)));
        Assert.Equal(Video[990..], await tail.Content.ReadAsByteArrayAsync());
        var past = await http.SendAsync(Get("/api/help/videos/beleg-ablegen/video", headers: h => h.Range = new RangeHeaderValue(5000, 6000)));
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, past.StatusCode);
    }

    [Fact]
    public async Task Captions_are_served_as_webvtt_in_utf8()
    {
        Clip("beleg-ablegen");
        await using var f = Factory(directory);
        var res = await f.CreateClient().SendAsync(Get("/api/help/videos/beleg-ablegen/captions"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("text/vtt", res.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", res.Content.Headers.ContentType?.CharSet);
        Assert.Equal(Captions, await res.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/api/help/videos")]
    [InlineData("/api/help/videos/beleg-ablegen/video")]
    [InlineData("/api/help/videos/beleg-ablegen/captions")]
    public async Task Without_a_login_nothing_is_served(string url)
    {
        Clip("beleg-ablegen");
        await using var f = Factory(directory);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().SendAsync(Get(url, role: null))).StatusCode);
    }

    [Theory]
    [InlineData("mitglied")]
    [InlineData("kassier")]
    [InlineData("rechnungspruefer")]
    [InlineData("praesident")]
    public async Task Every_signed_in_role_may_watch(string role)
    {
        Clip("beleg-ablegen");
        await using var f = Factory(directory);
        Assert.Equal(HttpStatusCode.OK, (await f.CreateClient().SendAsync(Get("/api/help/videos/beleg-ablegen/video", role))).StatusCode);
    }

    [Theory]
    [InlineData("nicht-da")]
    [InlineData("..")]
    [InlineData("%2e%2e%2fsecret")]
    [InlineData("Gross-Buchstaben")]
    [InlineData("a.b")]
    public async Task A_missing_clip_or_a_name_that_is_not_an_id_is_404_and_never_leaves_the_directory(string id)
    {
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(directory)!, "secret.mp4"), "secret");
        Clip("beleg-ablegen");
        await using var f = Factory(directory);
        var http = f.CreateClient();
        foreach (var kind in new[] { "video", "captions" })
            Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Get($"/api/help/videos/{id}/{kind}"))).StatusCode);
    }

    [Fact]
    public async Task A_clip_with_a_missing_file_answers_404_and_its_neighbours_still_work()
    {
        Clip("halb", captions: false);
        Clip("ganz");
        await using var f = Factory(directory);
        var http = f.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Get("/api/help/videos/halb/video"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Get("/api/help/videos/ganz/video"))).StatusCode);
        // The file vanishes after the clip was listed: still 404, not a server error.
        File.Delete(Path.Combine(directory, "ganz.mp4"));
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Get("/api/help/videos/ganz/video"))).StatusCode);
    }

    [Fact]
    public async Task Other_endpoints_of_the_api_still_send_no_store()
    {
        await using var f = Factory(directory);
        var res = await f.CreateClient().SendAsync(Get("/api/help/videos"));
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
    }
}
