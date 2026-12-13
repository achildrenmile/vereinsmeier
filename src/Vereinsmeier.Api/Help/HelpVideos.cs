using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Net.Http.Headers;

namespace Vereinsmeier.Api.Help;

/// <summary>
/// One help clip (UC-H-02) as the list shows it. The clips are files in a directory the operator provides
/// (<c>Help__VideosPath</c>, ADR 0018); the git repository holds only their scripts.
/// </summary>
/// <param name="Article">Id of the help article the clip belongs to (the file name below frontend/help without .md).</param>
/// <param name="Playlist">Name of the playlist the clip belongs to ("einfuehrung"), or null.</param>
/// <param name="Hash">Hash of script, runner and inputs; changes when the clip is rendered again. Also the ETag.</param>
public sealed record HelpClipDto(string Id, string Title, string Article, string? Playlist, int Order, double Duration, long Bytes, string Hash);

/// <summary>
/// Reads the clips of the directory. A clip is <c>id.mp4</c>, <c>id.vtt</c> and <c>id.json</c> (written by the renderer in
/// frontend/help/tools); one of the three missing or a broken json means the clip does not exist. Without the directory
/// (the default) there are no clips and the web app shows no player.
/// </summary>
public sealed partial class HelpVideoStore(IConfiguration configuration, ILogger<HelpVideoStore> log)
{
    /// <summary>Same rule as the file names of the help articles; nothing else is ever put into a path.</summary>
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,59}$")]
    public static partial Regex IdPattern();

    private string? Directory => configuration["Help:VideosPath"] is { Length: > 0 } p ? Path.GetFullPath(p) : null;
    private readonly HashSet<string> reported = [];

    public IReadOnlyList<HelpClipDto> List()
    {
        if (Directory is not { } dir || !System.IO.Directory.Exists(dir)) return [];
        var clips = new List<HelpClipDto>();
        foreach (var file in System.IO.Directory.EnumerateFiles(dir, "*.json").Order(StringComparer.Ordinal))
            if (Read(dir, Path.GetFileNameWithoutExtension(file)) is { } clip) clips.Add(clip);
        return clips.OrderBy(c => c.Playlist is null).ThenBy(c => c.Order).ThenBy(c => c.Title, StringComparer.CurrentCulture).ToList();
    }

    public HelpClipDto? Find(string id) => Directory is { } dir && IdPattern().IsMatch(id) ? Read(dir, id) : null;

    /// <summary>The file of a clip ("mp4" or "vtt"), only if the clip is complete.</summary>
    public FileInfo? File(string id, string extension)
        => Find(id) is not null && Directory is { } dir ? new FileInfo(Path.Combine(dir, id + "." + extension)) : null;

    private HelpClipDto? Read(string dir, string id)
    {
        if (!IdPattern().IsMatch(id)) return null;
        var video = new FileInfo(Path.Combine(dir, id + ".mp4"));
        var captions = new FileInfo(Path.Combine(dir, id + ".vtt"));
        var meta = Path.Combine(dir, id + ".json");
        if (!video.Exists || !captions.Exists || !System.IO.File.Exists(meta)) return null;
        try
        {
            if (new FileInfo(meta).Length > 4096) throw new FormatException("too large");
            using var doc = JsonDocument.Parse(System.IO.File.ReadAllBytes(meta));
            var r = doc.RootElement;
            var title = r.GetProperty("title").GetString();
            var article = r.GetProperty("article").GetString();
            var hash = r.GetProperty("hash").GetString();
            var duration = r.GetProperty("duration").GetDouble();
            var playlist = r.TryGetProperty("playlist", out var pl) && pl.ValueKind == JsonValueKind.String ? pl.GetString() : null;
            var order = r.TryGetProperty("order", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt32() : 0;
            if (r.GetProperty("id").GetString() != id || string.IsNullOrWhiteSpace(title) || title.Length > 120
                || article is null || !IdPattern().IsMatch(article) || hash is null || !HashPattern().IsMatch(hash)
                || playlist is not null && !IdPattern().IsMatch(playlist) || duration is <= 0 or > 3600)
                throw new FormatException("a value is missing or not allowed");
            return new(id, title, article, playlist, order, duration, video.Length, hash);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IOException)
        {
            // Said once per clip, not on every request.
            lock (reported) if (reported.Add(id)) log.LogWarning("Help clip {Id} is ignored: its description {Meta} cannot be read ({Reason}).", id, id + ".json", e.Message);
            return null;
        }
    }

    [GeneratedRegex("^[0-9a-f]{16,64}$")]
    private static partial Regex HashPattern();
}

public static class HelpVideoEndpoints
{
    public static RouteGroupBuilder MapHelpVideos(this RouteGroupBuilder api)
    {
        // Same as the help itself: every signed-in account. Which clip is shown to whom follows the article it belongs to.
        var help = api.MapGroup("/help/videos").RequireAuthorization();
        help.MapGet("/", (HelpVideoStore store) => store.List());
        help.MapGet("/{id}/video", (string id, HttpContext http, HelpVideoStore store) => Serve(http, store, id, "mp4", "video/mp4"));
        help.MapGet("/{id}/captions", (string id, HttpContext http, HelpVideoStore store) => Serve(http, store, id, "vtt", "text/vtt; charset=utf-8"));
        return api;
    }

    /// <summary>
    /// The file with range support (a player seeks and a download resumes) and the hash of the clip as ETag. The browser keeps
    /// it but asks again each time (<c>no-cache</c>, a 304 costs nothing), so a clip that was rendered again replaces the old one
    /// at once. <c>private</c>: a proxy in front of the app must not keep it for others.
    /// </summary>
    private static IResult Serve(HttpContext http, HelpVideoStore store, string id, string extension, string contentType)
    {
        if (store.Find(id) is not { } clip || store.File(id, extension) is not { Exists: true } file) return Results.NotFound();
        http.Response.Headers.CacheControl = "private, no-cache";
        return Results.File(file.FullName, contentType, enableRangeProcessing: true, lastModified: file.LastWriteTimeUtc,
            entityTag: new EntityTagHeaderValue($"\"{clip.Hash}-{extension}\""));
    }
}
