using System.Diagnostics;
using Xunit;

namespace Vereinsmeier.Tests;

/// <summary>deploy/branding/login-theme.py: login theme files from the branding directory, repeatable, with --check.</summary>
public class BrandingScriptTests
{
    private static readonly string Script = Path.Combine(RepoRoot(), "deploy", "branding", "login-theme.py");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Vereinsmeier.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        ExternalProgram.Require("python3");
        var psi = new ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add(Script);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, stdout.Result, stderr.Result);
    }

    private static string Work() => System.IO.Directory.CreateTempSubdirectory("vm-login").FullName;

    private static (string Branding, string Out, string Env, string[] Args) Setup(string? config = null, string[]? extra = null)
    {
        var branding = ClubBrandingTests.Directory(config);
        File.WriteAllText(Path.Combine(branding, "fonts.css"), "@font-face { font-family: Seewinkel; src: url(\"Seewinkel.woff2\"); }");
        File.WriteAllText(Path.Combine(branding, "Seewinkel.woff2"), "font");
        var work = Work();
        var (o, env) = (Path.Combine(work, "club"), Path.Combine(work, "vm-theme.env"));
        return (branding, o, env, [branding, "--out", o, "--env-file", env, "--app-url", "https://app.seewinkel.example", .. extra ?? []]);
    }

    private const string Config = """
        {
          "clubName": "Segelclub Seewinkel",
          "branding": { "logo": "/club/logo.png", "emblem": "/club/emblem.png", "stylesheet": "/club/fonts.css", "fontFamily": "Seewinkel, \"Segoe UI\", sans-serif",
                        "colors": { "brand": "#0b7285", "brandDark": "#095c6b", "accent": "#e8590c" } },
          "imprintUrl": "https://seewinkel.example/impressum?lang=de&x=1",
          "privacyUrl": "https://seewinkel.example/datenschutz"
        }
        """;

    [RequiresProgramFact("python3")]
    public void Creates_css_js_env_and_copies_the_files()
    {
        var s = Setup(Config);
        var r = Run(s.Args);
        Assert.Equal(0, r.Code);
        var css = File.ReadAllText(Path.Combine(s.Out, "club.css"));
        Assert.Contains("--club-brand: #0b7285;", css);
        Assert.Contains("--club-brand-dark: #095c6b;", css);
        Assert.Contains("--club-accent: #e8590c;", css);
        Assert.Contains("--club-font: Seewinkel, \"Segoe UI\", sans-serif;", css);
        Assert.Matches(@"--club-logo: url\(""\.\./club/logo\.png\?v=[0-9a-f]{10}""\);", css);
        Assert.Matches(@"--club-emblem: url\(""\.\./club/emblem\.png\?v=[0-9a-f]{10}""\);", css);
        Assert.Contains("--club-emblem-display: block;", css);
        Assert.Matches(@"@import url\(""\.\./club/fonts\.css\?v=[0-9a-f]{10}""\);", css);
        Assert.Contains("\"imprintUrl\": \"https://seewinkel.example/impressum?lang=de\\u0026x=1\"", File.ReadAllText(Path.Combine(s.Out, "club.js")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(s.Branding, "logo.png")), File.ReadAllBytes(Path.Combine(s.Out, "logo.png")));
        Assert.True(File.Exists(Path.Combine(s.Out, "Seewinkel.woff2")));
        Assert.False(File.Exists(Path.Combine(s.Out, "config.json")));
        var env = File.ReadAllLines(s.Env);
        Assert.Contains("VM_THEME_CLUB_NAME=Segelclub Seewinkel", env);
        Assert.Contains("VM_THEME_BRAND=#0b7285", env);
        Assert.Contains("VM_THEME_LOGO_URL=https://app.seewinkel.example/club/logo.png", env);
        Assert.Contains("VM_THEME_EMBLEM_URL=https://app.seewinkel.example/club/emblem.png", env);
        Assert.Contains("VM_THEME_PRIVACY_URL=https://seewinkel.example/datenschutz", env);
    }

    [RequiresProgramFact("python3")]
    public void Addresses_of_theme_files_carry_a_hash_of_their_content()
    {
        var s = Setup(Config);
        Assert.Equal(0, Run(s.Args).Code);
        var css = File.ReadAllText(Path.Combine(s.Out, "club.css"));
        var fonts = File.ReadAllText(Path.Combine(s.Out, "fonts.css"));
        var logoHash = System.Text.RegularExpressions.Regex.Match(css, @"logo\.png\?v=([0-9a-f]{10})""\)").Groups[1].Value;
        Assert.NotEmpty(logoHash);
        Assert.Matches(@"emblem\.png\?v=[0-9a-f]{10}", css);
        Assert.Matches(@"@import url\(""\.\./club/fonts\.css\?v=[0-9a-f]{10}""\)", css);
        Assert.Matches(@"url\(""Seewinkel\.woff2\?v=[0-9a-f]{10}""\)", fonts); // a reference inside a copied stylesheet
        var env = File.ReadAllLines(s.Env).Single(l => l.StartsWith("VM_THEME_VERSION="));
        Assert.Matches("^VM_THEME_VERSION=[0-9a-f]{10}$", env);

        // The theme's theme.properties takes the version from this variable for every file of the theme.
        var props = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "keycloak", "themes", "vereinsmeier", "login", "theme.properties"));
        foreach (var file in new[] { "css/vereinsmeier.css", "club/club.css", "js/light.js", "club/club.js", "js/legal.js", "js/sending.js" })
            Assert.Contains($"{file}?v=${{env.VM_THEME_VERSION:", props);
    }

    [RequiresProgramFact("python3")]
    public void The_version_changes_with_the_content_and_check_notices_it()
    {
        var s = Setup(Config);
        Assert.Equal(0, Run(s.Args).Code);
        string Version() => File.ReadAllLines(s.Env).Single(l => l.StartsWith("VM_THEME_VERSION="));
        var first = Version();
        var cssBefore = File.ReadAllText(Path.Combine(s.Out, "club.css"));

        Assert.Equal(0, Run(s.Args).Code);
        Assert.Equal(first, Version()); // same content, same version

        File.WriteAllText(Path.Combine(s.Branding, "config.json"), Config.Replace("#0b7285", "#7048e8"));
        var check = Run([.. s.Args, "--check"]);
        Assert.Equal(1, check.Code);
        Assert.Contains("VM_THEME_VERSION", check.Out);
        Assert.Equal(0, Run(s.Args).Code);
        Assert.NotEqual(first, Version());
        Assert.NotEqual(cssBefore, File.ReadAllText(Path.Combine(s.Out, "club.css")));

        // A changed image gets a new address as well.
        var logoRef = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(s.Out, "club.css")), @"logo\.png\?v=[0-9a-f]{10}").Value;
        File.WriteAllBytes(Path.Combine(s.Branding, "logo.png"), ClubBrandingTests.Png(16));
        Assert.Equal(0, Run(s.Args).Code);
        Assert.NotEqual(logoRef, System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(s.Out, "club.css")), @"logo\.png\?v=[0-9a-f]{10}").Value);
    }

    [RequiresProgramFact("python3")]
    public void A_changed_theme_file_changes_the_version_and_check_notices_a_login_that_fell_behind()
    {
        var theme = Path.Combine(Work(), "theme");
        CopyDirectory(Path.Combine(RepoRoot(), "deploy", "keycloak", "themes", "vereinsmeier"), theme);
        var s = Setup(Config, ["--theme-dir", theme]);
        Assert.Equal(0, Run(s.Args).Code);
        Assert.Equal(0, Run([.. s.Args, "--check"]).Code);

        // The theme is upgraded (here: a changed script) but the script was not run again.
        File.AppendAllText(Path.Combine(theme, "login", "resources", "js", "legal.js"), "\n// changed\n");
        var check = Run([.. s.Args, "--check"]);
        Assert.Equal(1, check.Code);
        Assert.Contains("VM_THEME_VERSION", check.Out);
        Assert.Equal(0, Run(s.Args).Code);
        Assert.Equal(0, Run([.. s.Args, "--check"]).Code);
    }

    private static void CopyDirectory(string from, string to)
    {
        System.IO.Directory.CreateDirectory(to);
        foreach (var f in System.IO.Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        foreach (var d in System.IO.Directory.GetDirectories(from)) CopyDirectory(d, Path.Combine(to, Path.GetFileName(d)));
    }

    [RequiresProgramFact("python3")]
    public void Is_repeatable_and_check_passes_afterwards()
    {
        var s = Setup(Config);
        Assert.Equal(0, Run(s.Args).Code);
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(s.Out, "club.css"));
        var again = Run(s.Args);
        Assert.Equal(0, again.Code);
        Assert.Contains("0 written", again.Out);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(s.Out, "club.css")));
        var check = Run([.. s.Args, "--check"]);
        Assert.Equal(0, check.Code);
        Assert.Contains("up to date", check.Out);
    }

    [RequiresProgramFact("python3")]
    public void Check_changes_nothing_lists_the_differences_and_fails()
    {
        var s = Setup(Config);
        var first = Run([.. s.Args, "--check"]);
        Assert.Equal(1, first.Code);
        Assert.Contains("missing:", first.Out);
        Assert.False(System.IO.Directory.Exists(s.Out));
        Assert.False(File.Exists(s.Env));

        Assert.Equal(0, Run(s.Args).Code);
        File.AppendAllText(Path.Combine(s.Out, "club.css"), "/* hand edited */\n");
        File.Delete(Path.Combine(s.Out, "logo.png"));
        File.WriteAllText(Path.Combine(s.Out, "old.txt"), "x");
        var before = File.ReadAllText(Path.Combine(s.Out, "club.css"));
        var check = Run([.. s.Args, "--check"]);
        Assert.Equal(1, check.Code);
        Assert.Contains("differs:", check.Out);
        Assert.Contains("club.css", check.Out);
        Assert.Contains("missing:", check.Out);
        Assert.Contains("logo.png", check.Out);
        Assert.Contains("stale:", check.Out);
        Assert.Equal(before, File.ReadAllText(Path.Combine(s.Out, "club.css")));
        Assert.False(File.Exists(Path.Combine(s.Out, "logo.png")));
        Assert.True(File.Exists(Path.Combine(s.Out, "old.txt")));

        // Running it again repairs the login; --prune also removes the stale file.
        Assert.Equal(0, Run([.. s.Args, "--prune"]).Code);
        Assert.Equal(0, Run([.. s.Args, "--check"]).Code);
    }

    [RequiresProgramFact("python3")]
    public void A_changed_colour_is_noticed_by_check()
    {
        var s = Setup(Config);
        Assert.Equal(0, Run(s.Args).Code);
        File.WriteAllText(Path.Combine(s.Branding, "config.json"), Config.Replace("#0b7285", "#1c7ed6"));
        var check = Run([.. s.Args, "--check"]);
        Assert.Equal(1, check.Code);
        Assert.Contains("#1c7ed6", check.Out);
        Assert.Contains("VM_THEME_BRAND", check.Out);
    }

    [RequiresProgramFact("python3")]
    public void Hostile_values_are_escaped_or_left_out()
    {
        var hostile = """
            {
              "clubName": "Seewinkel\nVM_THEME_BRAND=evil",
              "branding": { "logo": "/club/../../etc/passwd", "stylesheet": "https://evil.example/x.css",
                            "fontFamily": "x; } body { display:none",
                            "colors": { "brand": "red; } body { display:none", "accent": "#e8590c" } },
              "imprintUrl": "javascript:alert(1)",
              "privacyUrl": "https://seewinkel.example/</script><script>alert(1)"
            }
            """;
        var s = Setup(hostile);
        var r = Run(s.Args);
        // The club name with a line break cannot be written into an environment file.
        Assert.Equal(2, r.Code);
        Assert.Contains("control character", r.Err);

        var clean = hostile.Replace("Seewinkel\\nVM_THEME_BRAND=evil", "Seewinkel <b>\\\"Segler\\\"</b> $HOME");
        File.WriteAllText(Path.Combine(s.Branding, "config.json"), clean);
        r = Run(s.Args);
        Assert.Equal(0, r.Code);
        var css = File.ReadAllText(Path.Combine(s.Out, "club.css"));
        Assert.DoesNotContain("display:none", css);
        Assert.DoesNotContain("evil.example", css);
        Assert.DoesNotContain("passwd", css);
        Assert.Contains("--club-accent: #e8590c;", css);
        Assert.Contains("--club-brand: #1e3a5f;", css); // the unusable colour falls back to the neutral one
        var js = File.ReadAllText(Path.Combine(s.Out, "club.js"));
        Assert.Contains("\"imprintUrl\": null", js);
        Assert.DoesNotContain("<script", js);
        Assert.DoesNotContain("javascript:", js);
        Assert.Contains("\"privacyUrl\": null", js);
        Assert.Contains("VM_THEME_CLUB_NAME=Seewinkel <b>\"Segler\"</b> $HOME", File.ReadAllLines(s.Env));
        Assert.Contains("VM_THEME_CLUB_NAME='Seewinkel <b>\"Segler\"</b> $HOME'", File.ReadAllLines(Env(Run([.. s.Args[..^0], "--env-format", "shell"]), s)));
    }

    private static string Env((int Code, string Out, string Err) r, (string Branding, string Out, string Env, string[] Args) s)
    {
        Assert.Equal(0, r.Code);
        return s.Env;
    }

    [RequiresProgramFact("python3")]
    public void A_logo_outside_the_directory_is_not_used_or_copied()
    {
        var s = Setup(Config.Replace("/club/logo.png", "../secret.png"));
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(s.Branding)!, "secret.png"), ClubBrandingTests.Png(8));
        Assert.Equal(0, Run(s.Args).Code);
        Assert.Contains("--club-logo: none;", File.ReadAllText(Path.Combine(s.Out, "club.css")));
        Assert.DoesNotContain("VM_THEME_LOGO_URL", File.ReadAllText(s.Env));
    }

    [RequiresProgramFact("python3")]
    public void Without_images_the_neutral_variables_stay_and_a_changed_emblem_is_noticed_by_check()
    {
        var s = Setup(Config.Replace("\"logo\": \"/club/logo.png\", \"emblem\": \"/club/emblem.png\", ", ""));
        Assert.Equal(0, Run(s.Args).Code);
        var css = File.ReadAllText(Path.Combine(s.Out, "club.css"));
        // The generated file replaces the theme's club/club.css, so it carries every variable with the neutral value.
        Assert.Contains("--club-logo: none;", css);
        Assert.Contains("--club-logo-display: none;", css);
        Assert.Contains("--club-emblem: none;", css);
        Assert.Contains("--club-emblem-display: none;", css);
        Assert.DoesNotContain("EMBLEM_URL", File.ReadAllText(s.Env));

        var t = Setup(Config);
        Assert.Equal(0, Run(t.Args).Code);
        File.WriteAllBytes(Path.Combine(t.Branding, "emblem.png"), ClubBrandingTests.Png(8));
        var check = Run([.. t.Args, "--check"]);
        Assert.Equal(1, check.Code);
        Assert.Contains("emblem.png", check.Out);
    }

    [RequiresProgramFact("python3")]
    public void A_broken_config_stops_with_exit_code_2_and_writes_nothing()
    {
        var s = Setup("{ not json");
        var r = Run(s.Args);
        Assert.Equal(2, r.Code);
        Assert.False(System.IO.Directory.Exists(s.Out));
    }
}

public class ThemeDefaultsTests
{
    [RequiresProgramFact("python3")]
    public void The_scripts_defaults_match_the_neutral_club_css_of_the_theme()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Vereinsmeier.slnx"))) dir = dir.Parent;
        var theme = File.ReadAllText(Path.Combine(dir!.FullName, "deploy", "keycloak", "themes", "vereinsmeier", "login", "resources", "club", "club.css"));
        var neutral = Directory.CreateTempSubdirectory("vm-neutral").FullName;
        File.WriteAllText(Path.Combine(neutral, "config.json"), "{}");
        var outDir = Path.Combine(neutral, "out");
        ExternalProgram.Require("python3");
        var psi = new System.Diagnostics.ProcessStartInfo("python3") { RedirectStandardOutput = true };
        foreach (var a in new[] { "-I", Path.Combine(dir.FullName, "deploy", "branding", "login-theme.py"), neutral, "--out", outDir }) psi.ArgumentList.Add(a);
        using (var p = System.Diagnostics.Process.Start(psi)!) { p.StandardOutput.ReadToEnd(); p.WaitForExit(); Assert.Equal(0, p.ExitCode); }
        var generated = File.ReadAllText(Path.Combine(outDir, "club.css"));
        foreach (var line in theme.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("--club-")))
            Assert.Contains(line, generated);
    }
}
