using System.Text.Json;
using Microsoft.Extensions.Options;
using PdfSharp.Drawing;
using Vereinsmeier.Api.Documents;

namespace Vereinsmeier.Api.Platform;

/// <summary>State of the logo used for PDFs and mails.</summary>
public enum LogoState { None, Ok, Missing, Unreadable, OutsideDirectory, TooSmall }

/// <summary>What <see cref="ClubBranding.Inspect"/> found; shown read-only on the settings page.</summary>
/// <param name="Directory">The branding directory (<c>Club__BrandingPath</c>), or null.</param>
/// <param name="ConfigFound">config.json in that directory was read.</param>
/// <param name="LogoSource">"settings" (Club__LogoPath), "branding" (config.json) or "none".</param>
/// <param name="ColorSource">Same for the primary colour.</param>
public sealed record BrandingStatus(
    string? Directory, bool ConfigFound, string? ClubName, string? LogoFile, string LogoSource, LogoState Logo,
    int? LogoWidth, int? LogoHeight, string? PrimaryColor, string ColorSource, string? ImprintUrl, string? PrivacyUrl,
    IReadOnlyList<string> Problems);

/// <summary>
/// One source for the club branding (UC-D-01): the directory <c>Club__BrandingPath</c> holds the same config.json the web
/// app serves, plus logo, favicon and fonts. PDFs and mails take logo and primary colour (<c>branding.colors.brand</c>)
/// from it. <c>Club__LogoPath</c> and <c>Club__PrimaryColor</c> still win when set. Nothing here throws.
/// </summary>
public static class ClubBranding
{
    /// <summary>The logo should be a square of at least this many pixels.</summary>
    public const int MinLogoPixels = 1024;

    /// <summary>The values of config.json that the API uses.</summary>
    public sealed record Config(string? ClubName, string? Logo, string? BrandColor, string? ImprintUrl, string? PrivacyUrl);

    /// <summary>Reads config.json from the directory; null with a problem text if it is missing or not valid JSON.</summary>
    public static Config? ReadConfig(string? directory, out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(directory)) return null;
        try
        {
            var file = Path.Combine(directory, "config.json");
            if (!File.Exists(file)) { problem = "config.json not found in the branding directory"; return null; }
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            var branding = Obj(root, "branding");
            var colors = branding is { } b ? Obj(b, "colors") : null;
            return new Config(Str(root, "clubName"), branding is { } b2 ? Str(b2, "logo") : null,
                colors is { } c ? Str(c, "brand") : null, Str(root, "imprintUrl"), Str(root, "privacyUrl"));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            problem = "config.json cannot be read: " + ex.GetType().Name;
            return null;
        }
    }

    private static JsonElement? Obj(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()!.Trim() : null;

    /// <summary>
    /// Maps the web path of a file ("/club/logo.png") to a file inside the directory. The directory is what the web app
    /// serves under /club/. Returns null if the path is not a plain local path or leaves the directory (".." or a link).
    /// </summary>
    public static string? ResolveInside(string directory, string webPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(webPath) || webPath.Contains("://") || webPath.StartsWith("//") || webPath.Contains('\0') || webPath.Contains('\\')) return null;
            var rel = webPath.Trim().TrimStart('/');
            if (rel.StartsWith("club/", StringComparison.Ordinal)) rel = rel["club/".Length..];
            var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(root, rel));
            if (!full.StartsWith(root, StringComparison.Ordinal)) return null;
            // A link inside the directory must not lead out of it (links within it, as in mounted config maps, are fine).
            var info = new FileInfo(full);
            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(true)?.FullName;
                var realRoot = (new DirectoryInfo(root).LinkTarget is not null ? new DirectoryInfo(root).ResolveLinkTarget(true)?.FullName : null) ?? root;
                if (target is null) return null;
                if (!target.StartsWith(root, StringComparison.Ordinal)
                    && !target.StartsWith(realRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
            }
            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Fills <see cref="ClubOptions.LogoPath"/>, <see cref="ClubOptions.PrimaryColor"/>, the neutral club name and the
    /// privacy link from the branding directory, where the old settings are empty. Never throws.
    /// </summary>
    public static void Apply(ClubOptions o)
    {
        if (string.IsNullOrWhiteSpace(o.BrandingPath)) return;
        var config = ReadConfig(o.BrandingPath, out _);
        if (config is null) return;
        if (string.IsNullOrWhiteSpace(o.LogoPath) && config.Logo is not null) o.LogoPath = ResolveInside(o.BrandingPath, config.Logo);
        if (string.IsNullOrWhiteSpace(o.PrimaryColor) && DocumentBranding.ParseColor(config.BrandColor) is not null) o.PrimaryColor = config.BrandColor;
        if (config.ClubName is not null && (string.IsNullOrWhiteSpace(o.Name) || o.Name == new ClubOptions().Name)) o.Name = config.ClubName;
        if (config.PrivacyUrl is not null && string.IsNullOrWhiteSpace(o.Application.PrivacyUrl) && Uri.TryCreate(config.PrivacyUrl, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
            o.Application.PrivacyUrl = config.PrivacyUrl;
    }

    /// <summary>Looks at the effective branding (after <see cref="Apply"/>) and says what is wrong. Never throws.</summary>
    public static BrandingStatus Inspect(ClubOptions o)
    {
        var problems = new List<string>();
        var dir = string.IsNullOrWhiteSpace(o.BrandingPath) ? null : o.BrandingPath;
        Config? config = null;
        if (dir is not null)
        {
            config = ReadConfig(dir, out var problem);
            if (problem is not null) problems.Add(problem);
        }

        var logoFromSettings = !string.IsNullOrWhiteSpace(o.LogoPath) && !(config?.Logo is not null && dir is not null && o.LogoPath == ResolveInside(dir, config.Logo));
        var logoSource = logoFromSettings ? "settings" : config?.Logo is not null ? "branding" : "none";
        string? file = logoFromSettings ? o.LogoPath : null;
        var state = LogoState.None;
        int? w = null, h = null;
        if (!logoFromSettings && config?.Logo is not null && dir is not null)
        {
            file = ResolveInside(dir, config.Logo);
            if (file is null) { state = LogoState.OutsideDirectory; problems.Add($"logo path '{config.Logo}' is not a file inside the branding directory"); }
        }
        if (file is not null && state == LogoState.None)
        {
            if (!File.Exists(file)) { state = LogoState.Missing; problems.Add("logo file not found: " + file); }
            else if (DocumentBranding.LoadLogoBytes(file) is not { } bytes) { state = LogoState.Unreadable; problems.Add("logo file is not a readable PNG or JPEG of at most 5 MB: " + file); }
            else
            {
                try
                {
                    using var img = XImage.FromStream(new MemoryStream(bytes));
                    (w, h) = (img.PixelWidth, img.PixelHeight);
                }
                catch (Exception) { state = LogoState.Unreadable; }
                if (state == LogoState.None)
                {
                    state = Math.Min(w ?? 0, h ?? 0) < MinLogoPixels ? LogoState.TooSmall : LogoState.Ok;
                    if (state == LogoState.TooSmall) problems.Add($"logo is {w} x {h} px, the source should be at least {MinLogoPixels} x {MinLogoPixels} px");
                }
            }
        }

        var color = !string.IsNullOrWhiteSpace(o.PrimaryColor) ? o.PrimaryColor : null;
        var colorSource = color is null ? "none" : config?.BrandColor is not null && color == config.BrandColor ? "branding" : "settings";
        if (color is not null && DocumentBranding.ParseColor(color) is null) { problems.Add($"primary colour '{color}' is not a hex colour; PDFs and mails use dark grey"); }
        if (config is not null && config.BrandColor is not null && DocumentBranding.ParseColor(config.BrandColor) is null)
            problems.Add($"branding.colors.brand '{config.BrandColor}' is not a hex colour");
        return new(dir, config is not null, config?.ClubName, file, logoSource, state, w, h, color, colorSource, config?.ImprintUrl, config?.PrivacyUrl, problems);
    }
}

/// <summary>Logs once at startup what is wrong with the branding (missing, broken or small logo, bad paths).</summary>
public sealed class BrandingCheck(IOptions<ClubOptions> club, ILogger<BrandingCheck> log) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var status = ClubBranding.Inspect(club.Value);
        foreach (var problem in status.Problems) log.LogWarning("Branding: {Problem}", problem);
        if (status.Problems.Count == 0)
            log.LogInformation("Branding: logo from {LogoSource} ({Logo}), colour from {ColorSource}", status.LogoSource, status.Logo, status.ColorSource);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
