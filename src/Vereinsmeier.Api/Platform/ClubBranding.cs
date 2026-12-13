using System.Text.Json;
using Microsoft.Extensions.Options;
using PdfSharp.Drawing;
using Vereinsmeier.Api.Documents;

namespace Vereinsmeier.Api.Platform;

/// <summary>State of a branding image (logo or emblem) used for PDFs and mails.</summary>
public enum LogoState { None, Ok, Missing, Unreadable, OutsideDirectory, TooSmall, WrongFormat }

/// <summary>One branding image as the settings page shows it.</summary>
/// <param name="File">The file in use, or null.</param>
/// <param name="Source">"settings" (Club__LogoPath), "branding" (config.json) or "none".</param>
/// <param name="MailTooLarge">The file is too large to be an inline image in mails; mails then show the name only.</param>
public sealed record BrandingImage(string? File, string Source, LogoState State, int? Width, int? Height, bool MailTooLarge);

/// <summary>What <see cref="ClubBranding.Inspect"/> found; shown read-only on the settings page.</summary>
/// <param name="Directory">The branding directory (<c>Club__BrandingPath</c>), or null.</param>
/// <param name="ConfigFound">config.json in that directory was read.</param>
public sealed record BrandingStatus(
    string? Directory, bool ConfigFound, string? ClubName, string? LogoFile, string LogoSource, LogoState Logo,
    int? LogoWidth, int? LogoHeight, BrandingImage Emblem, bool LogoMailTooLarge, string? PrimaryColor, string ColorSource,
    string? ImprintUrl, string? PrivacyUrl, IReadOnlyList<string> Problems);

/// <summary>
/// One source for the club branding (UC-D-01): the directory <c>Club__BrandingPath</c> holds the same config.json the web
/// app serves, plus logo, favicon and fonts. PDFs and mails take logo and primary colour (<c>branding.colors.brand</c>)
/// from it. <c>Club__LogoPath</c> and <c>Club__PrimaryColor</c> still win when set. Nothing here throws.
/// </summary>
public static class ClubBranding
{
    /// <summary>
    /// Smallest size that still gives a sharp PDF header (1.8 cm at 300 dpi is about 210 px) and a sharp large logo on a
    /// high-resolution screen (128 CSS px at 2x). The logo is judged by its shorter side, the emblem by its height.
    /// </summary>
    public const int MinLogoPixels = 256;

    /// <summary>Size to recommend: sharp everywhere, also for later uses.</summary>
    public const int RecommendedLogoPixels = 1024;

    /// <summary>Inline images in mails above this size are left out; the club name stays readable.</summary>
    public const int MaxMailImageBytes = 200 * 1024;

    /// <summary>The values of config.json that the API uses.</summary>
    public sealed record Config(string? ClubName, string? Logo, string? Emblem, string? BrandColor, string? ImprintUrl, string? PrivacyUrl);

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
            return new Config(Str(root, "clubName"), branding is { } b2 ? Str(b2, "logo") : null, branding is { } b3 ? Str(b3, "emblem") : null,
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
        if (string.IsNullOrWhiteSpace(o.EmblemPath) && config.Emblem is not null) o.EmblemPath = ResolveInside(o.BrandingPath, config.Emblem);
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

        var logo = InspectImage("logo", o.LogoPath, config?.Logo, dir, shorterSide: true, problems);
        var emblem = InspectImage("emblem", o.EmblemPath, config?.Emblem, dir, shorterSide: false, problems);
        var color = !string.IsNullOrWhiteSpace(o.PrimaryColor) ? o.PrimaryColor : null;
        var colorSource = color is null ? "none" : config?.BrandColor is not null && color == config.BrandColor ? "branding" : "settings";
        if (color is not null && DocumentBranding.ParseColor(color) is null) problems.Add($"primary colour '{color}' is not a hex colour; PDFs and mails use dark grey");
        if (config?.BrandColor is not null && DocumentBranding.ParseColor(config.BrandColor) is null)
            problems.Add($"branding.colors.brand '{config.BrandColor}' is not a hex colour");
        // Required by law on every page (§ 5 ECG, § 25 MedienG); the web app takes the link from the same config.json.
        if ((dir is null || config is not null) && !IsLink(config?.ImprintUrl)) problems.Add(MissingImprint);
        return new(dir, config is not null, config?.ClubName, logo.File, logo.Source, logo.State, logo.Width, logo.Height, emblem, logo.MailTooLarge,
            color, colorSource, config?.ImprintUrl, config?.PrivacyUrl, problems);
    }

    public const string MissingImprint = "Impressum fehlt: \"imprintUrl\" in config.json is empty or not a web address";

    private static bool IsLink(string? url) => url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    private static BrandingImage InspectImage(string what, string? effectivePath, string? configPath, string? dir, bool shorterSide, List<string> problems)
    {
        var fromSettings = !string.IsNullOrWhiteSpace(effectivePath) && !(configPath is not null && dir is not null && effectivePath == ResolveInside(dir, configPath));
        var source = fromSettings ? "settings" : configPath is not null ? "branding" : "none";
        var file = fromSettings ? effectivePath : null;
        var state = LogoState.None;
        if (!fromSettings && configPath is not null && dir is not null)
        {
            file = ResolveInside(dir, configPath);
            if (file is null) { state = LogoState.OutsideDirectory; problems.Add($"{what} path '{configPath}' is not a file inside the branding directory"); }
        }
        if (file is null || state != LogoState.None) return new(file, source, state, null, null, false);
        if (!File.Exists(file)) { problems.Add($"{what} file not found: {file}"); return new(file, source, LogoState.Missing, null, null, false); }
        if (DocumentBranding.LoadLogoBytes(file) is not { } bytes)
        {
            var wrong = IsOtherImage(file);
            problems.Add(wrong
                ? $"{what} file is not PNG or JPEG (WEBP and SVG do not work in PDFs): {file}"
                : $"{what} file is not a readable PNG or JPEG of at most 5 MB: {file}");
            return new(file, source, wrong ? LogoState.WrongFormat : LogoState.Unreadable, null, null, false);
        }
        int w, h;
        try
        {
            using var img = XImage.FromStream(new MemoryStream(bytes));
            (w, h) = (img.PixelWidth, img.PixelHeight);
        }
        catch (Exception)
        {
            problems.Add($"{what} file cannot be decoded: {file}");
            return new(file, source, LogoState.Unreadable, null, null, false);
        }
        var tooLarge = bytes.Length > MaxMailImageBytes;
        if (tooLarge) problems.Add($"{what} is {bytes.Length / 1024} KB; mails show it only up to {MaxMailImageBytes / 1024} KB, PDFs and the web app are not affected");
        var small = (shorterSide ? Math.Min(w, h) : h) < MinLogoPixels;
        if (small) problems.Add($"{what} is {w} x {h} px; for a sharp PDF and screen it needs at least {MinLogoPixels} px {(shorterSide ? "on the shorter side" : "in height")} ({RecommendedLogoPixels} px recommended)");
        return new(file, source, small ? LogoState.TooSmall : LogoState.Ok, w, h, tooLarge);
    }

    private static bool IsOtherImage(string file)
    {
        try
        {
            using var f = File.OpenRead(file);
            var head = new byte[16];
            var n = f.Read(head, 0, head.Length);
            var text = System.Text.Encoding.ASCII.GetString(head, 0, n);
            return (text.StartsWith("RIFF") && text.Contains("WEBP")) || text.StartsWith("GIF8") || text.StartsWith("<?xml") || text.StartsWith("<svg") || text.StartsWith("BM");
        }
        catch (Exception) { return false; }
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
