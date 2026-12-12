using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Platform;

/// <summary>
/// Club settings edited in the app (one row). When present, its values replace the "Club" section
/// of the configuration for every consumer of <see cref="ClubOptions"/>. Changes are audited.
/// </summary>
public sealed class ClubSettings : IAudited
{
    public static readonly Guid SingletonId = new("00000000-0000-0000-0000-000000000001");

    public Guid Id { get; set; } = SingletonId;
    public string Name { get; set; } = "";
    public string Iban { get; set; } = "";
    public string? Bic { get; set; }
    public decimal ApprovalThreshold { get; set; }
    /// <summary>JSON array of <see cref="FeeCategoryOption"/>; text so the audit log shows old and new value.</summary>
    public string FeeCategories { get; set; } = "[]";
    /// <summary>JSON array of <see cref="DunningLevelOption"/>.</summary>
    public string DunningLevels { get; set; } = "[]";
    /// <summary>JSON object <see cref="MailTemplateOptions"/>.</summary>
    public string MailTemplates { get; set; } = "{}";
    /// <summary>JSON object <see cref="ApplicationOptions"/>; empty: configuration applies.</summary>
    public string Application { get; set; } = "";
    /// <summary>JSON object <see cref="CourseOptions"/>, "null" for no open course; empty: configuration applies.</summary>
    public string Course { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void ApplyTo(ClubOptions o)
    {
        o.Name = Name;
        o.Iban = Iban;
        o.Bic = Bic;
        o.ApprovalThreshold = ApprovalThreshold;
        o.FeeCategories = JsonSerializer.Deserialize<List<FeeCategoryOption>>(FeeCategories, Json) ?? o.FeeCategories;
        o.DunningLevels = JsonSerializer.Deserialize<List<DunningLevelOption>>(DunningLevels, Json) ?? o.DunningLevels;
        o.MailTemplates = JsonSerializer.Deserialize<MailTemplateOptions>(MailTemplates, Json) ?? o.MailTemplates;
        if (Application != "") o.Application = JsonSerializer.Deserialize<ApplicationOptions>(Application, Json) ?? o.Application;
        if (Course != "") o.Course = JsonSerializer.Deserialize<CourseOptions>(Course, Json);
    }
}

/// <summary>
/// Reads the settings row with a short cache (Club:SettingsCacheSeconds, default 30). A save in this
/// process invalidates it at once; other processes (worker) see the change after the cache time.
/// </summary>
public sealed class ClubSettingsCache(IServiceScopeFactory scopes, TimeProvider clock, IConfiguration config, ILogger<ClubSettingsCache> log)
{
    private readonly Lock gate = new();
    private ClubSettings? value;
    private DateTimeOffset? loadedAt;
    private CancellationTokenSource changed = new();

    private TimeSpan Ttl => TimeSpan.FromSeconds(config.GetValue("Club:SettingsCacheSeconds", 30));

    public ClubSettings? Current
    {
        get
        {
            var fire = false;
            ClubSettings? result;
            lock (gate)
            {
                var now = clock.GetUtcNow();
                if (loadedAt is null || now - loadedAt >= Ttl)
                {
                    var fresh = Load(out var ok);
                    if (ok)
                    {
                        fire = loadedAt is not null && fresh?.UpdatedAt != value?.UpdatedAt;
                        value = fresh;
                    }
                    loadedAt = now;
                }
                result = value;
            }
            if (fire) Fire();
            return result;
        }
    }

    public void Invalidate()
    {
        lock (gate) loadedAt = null;
        Fire();
    }

    public IChangeToken ChangeToken() => new CancellationChangeToken(changed.Token);

    private void Fire()
    {
        var old = Interlocked.Exchange(ref changed, new CancellationTokenSource());
        old.Cancel();
        old.Dispose();
    }

    private ClubSettings? Load(out bool ok)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            ok = true;
            return db.ClubSettings.AsNoTracking().SingleOrDefault(s => s.Id == ClubSettings.SingletonId);
        }
        catch (Exception ex)
        {
            // E.g. before the first migration: keep the configured values.
            log.LogWarning("Club settings could not be read, using configuration: {Error}", ex.GetType().Name + ": " + ex.Message);
            ok = false;
            return null;
        }
    }
}

/// <summary>Applies the settings row after the configuration binding.</summary>
public sealed class ClubSettingsPostConfigure(ClubSettingsCache cache) : IPostConfigureOptions<ClubOptions>
{
    public void PostConfigure(string? name, ClubOptions options)
    {
        if (name == Options.DefaultName) cache.Current?.ApplyTo(options);
    }
}

/// <summary>Lets <see cref="IOptionsMonitor{TOptions}"/> users see saved settings.</summary>
public sealed class ClubSettingsChangeTokenSource(ClubSettingsCache cache) : IOptionsChangeTokenSource<ClubOptions>
{
    public string Name => Options.DefaultName;
    public IChangeToken GetChangeToken() => cache.ChangeToken();
}

/// <summary>
/// <see cref="IOptions{TOptions}"/> is normally computed once per process. This one rebuilds the
/// options when the settings row changed, so services using IOptions&lt;ClubOptions&gt; need no change.
/// </summary>
public sealed class LiveClubOptions(IOptionsFactory<ClubOptions> factory, ClubSettingsCache cache) : IOptions<ClubOptions>
{
    private Tuple<ClubSettings?, ClubOptions>? built;

    public ClubOptions Value
    {
        get
        {
            var source = cache.Current;
            var b = built;
            if (b is not null && ReferenceEquals(b.Item1, source)) return b.Item2;
            var value = factory.Create(Options.DefaultName);
            built = Tuple.Create(source, value);
            return value;
        }
    }
}

public static class ClubSettingsRegistration
{
    public static IServiceCollection AddClubSettings(this IServiceCollection services)
    {
        services.AddSingleton<ClubSettingsCache>();
        services.AddSingleton<IPostConfigureOptions<ClubOptions>, ClubSettingsPostConfigure>();
        services.AddSingleton<IOptionsChangeTokenSource<ClubOptions>, ClubSettingsChangeTokenSource>();
        services.AddSingleton<IOptions<ClubOptions>, LiveClubOptions>();
        services.AddScoped<SettingsService>();
        return services;
    }
}

/// <summary>IBAN normalisation and BIC format; the IBAN check digits are verified by <see cref="Fees.Iban"/>.</summary>
public static partial class BankDetails
{
    [GeneratedRegex("^[A-Z]{6}[A-Z0-9]{2}([A-Z0-9]{3})?$")]
    private static partial Regex BicFormat();

    public static string NormalizeIban(string? iban) => (iban ?? "").Replace(" ", "").ToUpperInvariant();

    public static bool IsValidIban(string? iban) => !string.IsNullOrWhiteSpace(iban) && Fees.Iban.IsValid(iban);

    public static bool IsValidBic(string? bic) => BicFormat().IsMatch((bic ?? "").Replace(" ", "").ToUpperInvariant());
}

/// <summary>Placeholders in mail texts: {name} is replaced, unknown placeholders stay visible.</summary>
public static partial class MailTemplate
{
    public static readonly IReadOnlyDictionary<string, string[]> Placeholders = new Dictionary<string, string[]>
    {
        ["FeeNotice"] = ["verein", "vorname", "nachname", "jahr", "betrag", "faellig", "iban", "verwendungszweck"],
        ["Dunning"] = ["verein", "vorname", "nachname", "jahr", "betrag", "faellig", "iban", "verwendungszweck", "stufe"],
        ["LoanReminder"] = ["verein", "vorname", "nachname", "gegenstand", "inventarnummer", "ausgeliehen", "rueckgabe"],
    };

    [GeneratedRegex(@"\{([a-z_]+)\}")]
    private static partial Regex Placeholder();

    public static string Render(string template, IReadOnlyDictionary<string, string> values) =>
        Placeholder().Replace(template, m => values.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);

    public static IEnumerable<string> Unknown(string template, IEnumerable<string> allowed)
    {
        var set = allowed.ToHashSet();
        return Placeholder().Matches(template).Select(m => m.Groups[1].Value).Where(p => !set.Contains(p)).Distinct();
    }
}

public sealed record ClubSettingsDto(
    string Name, string Iban, string? Bic, decimal ApprovalThreshold,
    List<FeeCategoryOption> FeeCategories, List<DunningLevelOption> DunningLevels, MailTemplateOptions MailTemplates,
    bool Overridden, DateTimeOffset? UpdatedAt, string? UpdatedBy,
    IReadOnlyDictionary<string, string[]>? Placeholders = null);

public sealed record ClubSettingsInput(
    string Name, string Iban, string? Bic, decimal ApprovalThreshold,
    List<FeeCategoryOption> FeeCategories, List<DunningLevelOption> DunningLevels, MailTemplateOptions MailTemplates);

/// <summary>Reads, validates and stores the club settings. Präsidium only (see ADR 0007).</summary>
public sealed partial class SettingsService(VereinsDb db, IOptionsSnapshot<ClubOptions> club, ClubSettingsCache cache, ICurrentActor actor, TimeProvider clock)
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex KeyFormat();

    public async Task<ClubSettingsDto> GetAsync(CancellationToken ct = default)
    {
        var row = await db.ClubSettings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == ClubSettings.SingletonId, ct);
        var o = club.Value;
        if (row is not null) row.ApplyTo(o = Copy(o));
        return new(o.Name, o.Iban, o.Bic, o.ApprovalThreshold, o.FeeCategories, o.DunningLevels, o.MailTemplates,
            row is not null, row?.UpdatedAt, row?.UpdatedBy, MailTemplate.Placeholders);
    }

    public async Task<ClubSettingsDto> SaveAsync(ClubSettingsInput input, CancellationToken ct = default)
    {
        // JSON input may omit lists; treat them as empty so validation reports them.
        input = input with { FeeCategories = input.FeeCategories ?? [], DunningLevels = input.DunningLevels ?? [], MailTemplates = input.MailTemplates ?? new() };
        var errors = Validate(input);
        var keys = input.FeeCategories.Select(c => c.Key).ToHashSet();
        var inUse = await db.Members.Where(m => m.Status == MemberStatus.Applied || m.Status == MemberStatus.Active)
            .Select(m => m.FeeCategory).Distinct().ToListAsync(ct);
        var missing = inUse.Where(k => !keys.Contains(k)).ToList();
        if (missing.Count > 0) errors.Add($"Beitragskategorie wird noch von Mitgliedern verwendet: {string.Join(", ", missing)}.");
        if (errors.Count > 0) throw new DomainException(string.Join(" ", errors));

        var row = await db.ClubSettings.SingleOrDefaultAsync(s => s.Id == ClubSettings.SingletonId, ct);
        if (row is null) db.ClubSettings.Add(row = new ClubSettings());
        row.Name = input.Name.Trim();
        row.Iban = BankDetails.NormalizeIban(input.Iban);
        row.Bic = string.IsNullOrWhiteSpace(input.Bic) ? null : input.Bic.Replace(" ", "").ToUpperInvariant();
        row.ApprovalThreshold = input.ApprovalThreshold;
        row.FeeCategories = JsonSerializer.Serialize(input.FeeCategories.Select(c => new FeeCategoryOption
        {
            Key = c.Key.Trim(), Label = c.Label.Trim(), Amount = c.Amount, MaxAge = c.MaxAge, RequiresProof = c.RequiresProof,
            FallbackKey = string.IsNullOrWhiteSpace(c.FallbackKey) ? "single" : c.FallbackKey.Trim(),
        }), ClubSettings.Json);
        row.DunningLevels = JsonSerializer.Serialize(input.DunningLevels.OrderBy(l => l.Level).Select(l => new DunningLevelOption
        {
            Level = l.Level, DaysAfterDue = l.DaysAfterDue, Label = l.Label.Trim(), Text = string.IsNullOrWhiteSpace(l.Text) ? null : l.Text,
        }), ClubSettings.Json);
        row.MailTemplates = JsonSerializer.Serialize(input.MailTemplates, ClubSettings.Json);
        if (db.Entry(row).State == EntityState.Added || db.ChangeTracker.HasChanges())
        {
            row.UpdatedAt = clock.GetUtcNow();
            row.UpdatedBy = actor.Name;
        }
        await db.SaveChangesAsync(ct);
        cache.Invalidate();
        var o = Copy(club.Value);
        row.ApplyTo(o);
        return new(o.Name, o.Iban, o.Bic, o.ApprovalThreshold, o.FeeCategories, o.DunningLevels, o.MailTemplates, true, row.UpdatedAt, row.UpdatedBy,
            MailTemplate.Placeholders);
    }

    /// <summary>Removes the stored settings; the configuration values apply again.</summary>
    public async Task ResetAsync(CancellationToken ct = default)
    {
        var row = await db.ClubSettings.SingleOrDefaultAsync(s => s.Id == ClubSettings.SingletonId, ct);
        if (row is null) return;
        db.ClubSettings.Remove(row);
        await db.SaveChangesAsync(ct);
        cache.Invalidate();
    }

    public static List<string> Validate(ClubSettingsInput input)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(input.Name)) errors.Add("Der Vereinsname fehlt.");
        if (!BankDetails.IsValidIban(input.Iban)) errors.Add("Die IBAN ist ungültig (Prüfziffer oder Format).");
        if (!string.IsNullOrWhiteSpace(input.Bic) && !BankDetails.IsValidBic(input.Bic)) errors.Add("Der BIC ist ungültig.");
        if (input.ApprovalThreshold < 0) errors.Add("Die Freigabegrenze darf nicht negativ sein.");

        var cats = input.FeeCategories ?? [];
        if (cats.Count == 0) errors.Add("Mindestens eine Beitragskategorie ist nötig.");
        if (cats.Any(c => !KeyFormat().IsMatch(c.Key?.Trim() ?? ""))) errors.Add("Kategorie-Schlüssel: nur Kleinbuchstaben, Ziffern und Bindestrich.");
        if (cats.GroupBy(c => c.Key?.Trim()).Any(g => g.Count() > 1)) errors.Add("Kategorie-Schlüssel müssen eindeutig sein.");
        if (cats.Any(c => string.IsNullOrWhiteSpace(c.Label))) errors.Add("Jede Beitragskategorie braucht eine Bezeichnung.");
        if (cats.Any(c => c.Amount < 0 || c.Amount > 100_000)) errors.Add("Beiträge müssen zwischen 0 und 100.000 € liegen.");
        if (cats.Any(c => c.MaxAge is < 0 or > 150)) errors.Add("Das Höchstalter ist ungültig.");
        if (!FallbacksResolve(cats)) errors.Add("Kategorien mit Altersgrenze oder Nachweis brauchen eine Ersatzkategorie ohne solche Bedingung.");

        var levels = input.DunningLevels ?? [];
        if (levels.GroupBy(l => l.Level).Any(g => g.Count() > 1) || levels.Any(l => l.Level < 1)) errors.Add("Mahnstufen müssen eindeutig und ab 1 nummeriert sein.");
        if (levels.Any(l => l.DaysAfterDue < 1)) errors.Add("Mahnstufen brauchen mindestens 1 Tag nach Fälligkeit.");
        if (levels.Any(l => string.IsNullOrWhiteSpace(l.Label))) errors.Add("Jede Mahnstufe braucht eine Bezeichnung.");
        var ordered = levels.OrderBy(l => l.Level).ToList();
        if (ordered.Zip(ordered.Skip(1)).Any(p => p.Second.DaysAfterDue <= p.First.DaysAfterDue)) errors.Add("Höhere Mahnstufen müssen später kommen.");

        var t = input.MailTemplates ?? new MailTemplateOptions();
        var texts = new (string Kind, string Label, string? Text, bool Required)[]
        {
            ("FeeNotice", "Betreff Vorschreibung", t.FeeNoticeSubject, true), ("FeeNotice", "Text Vorschreibung", t.FeeNoticeBody, true),
            ("Dunning", "Betreff Mahnung", t.DunningSubject, true), ("Dunning", "Text Mahnung", t.DunningBody, true),
            ("LoanReminder", "Betreff Rückgabe", t.LoanReminderSubject, true), ("LoanReminder", "Text Rückgabe", t.LoanReminderBody, true),
        }.Concat(levels.Select(l => ("Dunning", $"Text Mahnstufe {l.Level}", l.Text, false)));
        foreach (var (kind, label, text, required) in texts)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                if (required) errors.Add($"{label} fehlt.");
                continue;
            }
            var unknown = MailTemplate.Unknown(text, MailTemplate.Placeholders[kind]).ToList();
            if (unknown.Count > 0) errors.Add($"{label}: unbekannte Platzhalter {string.Join(", ", unknown.Select(u => "{" + u + "}"))}.");
        }
        return errors;
    }

    private static bool FallbacksResolve(List<FeeCategoryOption> cats)
    {
        var byKey = cats.Where(c => c.Key is not null).GroupBy(c => c.Key.Trim()).ToDictionary(g => g.Key, g => g.First());
        foreach (var start in cats)
        {
            var current = start;
            for (var i = 0; ; i++)
            {
                if (current.MaxAge is null && !current.RequiresProof) break;
                if (i > cats.Count || !byKey.TryGetValue(string.IsNullOrWhiteSpace(current.FallbackKey) ? "single" : current.FallbackKey.Trim(), out var next))
                    return false;
                current = next;
            }
        }
        return true;
    }

    private static ClubOptions Copy(ClubOptions o) =>
        JsonSerializer.Deserialize<ClubOptions>(JsonSerializer.Serialize(o, ClubSettings.Json), ClubSettings.Json)!;
}
