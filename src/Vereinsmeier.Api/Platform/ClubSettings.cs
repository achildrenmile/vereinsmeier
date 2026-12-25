using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.CircularMails;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Handover;
using Vereinsmeier.Api.Offices;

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
    /// <summary>JSON object <see cref="MemberTypeOptions"/>; empty: configuration applies.</summary>
    public string MemberTypes { get; set; } = "";
    /// <summary>JSON object <see cref="AuditorOptions"/>; empty: configuration applies.</summary>
    public string Auditors { get; set; } = "";
    /// <summary>JSON object <see cref="CircularMailOptions"/>; empty: configuration applies.</summary>
    public string CircularMail { get; set; } = "";
    /// <summary>JSON object <see cref="OfficeOptions"/>; empty: configuration applies.</summary>
    public string Offices { get; set; } = "";
    /// <summary>JSON object <see cref="Api.Tasks.TaskOptions"/>; empty: configuration applies.</summary>
    public string Tasks { get; set; } = "";
    /// <summary>JSON object <see cref="HandoverOptions"/>; empty: configuration applies.</summary>
    public string Handover { get; set; } = "";
    /// <summary>JSON object <see cref="StatuteSettings"/>; empty: configuration applies.</summary>
    public string Statutes { get; set; } = "";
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
        if (MemberTypes != "") o.MemberTypes = JsonSerializer.Deserialize<MemberTypeOptions>(MemberTypes, Json) ?? o.MemberTypes;
        if (Auditors != "") o.Auditors = JsonSerializer.Deserialize<AuditorOptions>(Auditors, Json) ?? o.Auditors;
        if (CircularMail != "") o.CircularMail = JsonSerializer.Deserialize<CircularMailOptions>(CircularMail, Json) ?? o.CircularMail;
        if (Offices != "") o.Offices = JsonSerializer.Deserialize<OfficeOptions>(Offices, Json) ?? o.Offices;
        if (Tasks != "") o.Tasks = JsonSerializer.Deserialize<Api.Tasks.TaskOptions>(Tasks, Json) ?? o.Tasks;
        if (Handover != "") o.Handover = JsonSerializer.Deserialize<HandoverOptions>(Handover, Json) ?? o.Handover;
        if (Statutes != "") JsonSerializer.Deserialize<StatuteSettings>(Statutes, Json)?.ApplyTo(o);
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
            log.LogWarning("Club settings could not be read, using configuration: {Error}", LogText.Describe(ex));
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

    public const string InvalidIban = "Die eingestellte IBAN des Vereins ist ungültig. Vorschreibungen und Erinnerungen können nicht verschickt werden, bis das Präsidium sie unter „Einstellungen“ richtigstellt.";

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
        ["Acceptance"] = ["verein", "vorname", "nachname", "positionen", "betrag", "iban", "verwendungszweck", "faellig"],
        ["Rejection"] = ["verein", "vorname", "nachname"],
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
    ApplicationOptions Application, CourseOptions? Course, MemberTypeOptions MemberTypes, AuditorOptions Auditors, OfficeOptions Offices, CircularMailOptions CircularMail, Tasks.TaskOptions Tasks,
    StatuteSettings Statutes, int? FixedQuorum,
    bool Overridden, DateTimeOffset? UpdatedAt, string? UpdatedBy,
    IReadOnlyDictionary<string, string[]>? Placeholders = null, BrandingStatus? Branding = null, List<string>? Warnings = null,
    List<DunningLevelOption>? DunningSuggestion = null, List<OpeningCheck>? OpeningChecks = null);

/// <param name="Application">Omitted: the stored values stay.</param>
/// <param name="Course">Omitted (undefined): the stored value stays; JSON null: no course open.</param>
/// <param name="MemberTypes">Omitted: the stored values stay.</param>
/// <param name="Auditors">Omitted: the stored values stay.</param>
/// <param name="CircularMail">Omitted: the stored values stay.</param>
/// <param name="Offices">Omitted: the stored values stay.</param>
/// <param name="Tasks">Omitted: the stored values stay, also for the statutes.</param>
public sealed record ClubSettingsInput(
    string Name, string Iban, string? Bic, decimal ApprovalThreshold,
    List<FeeCategoryOption> FeeCategories, List<DunningLevelOption> DunningLevels, MailTemplateOptions MailTemplates,
    ApplicationOptions? Application = null, JsonElement Course = default,
    MemberTypeOptions? MemberTypes = null, AuditorOptions? Auditors = null, OfficeOptions? Offices = null, CircularMailOptions? CircularMail = null, Tasks.TaskOptions? Tasks = null, StatuteSettings? Statutes = null);

/// <summary>Reads, validates and stores the club settings. Präsidium only (see ADR 0007).</summary>
public sealed partial class SettingsService(VereinsDb db, IOptionsSnapshot<ClubOptions> club, ClubSettingsCache cache, ICurrentActor actor, TimeProvider clock, IConfiguration config)
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex KeyFormat();

    public async Task<ClubSettingsDto> GetAsync(CancellationToken ct = default)
    {
        var row = await db.ClubSettings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == ClubSettings.SingletonId, ct);
        var o = club.Value;
        if (row is not null) row.ApplyTo(o = Copy(o));
        return new(o.Name, o.Iban, o.Bic, o.ApprovalThreshold, o.FeeCategories, o.DunningLevels, o.MailTemplates,
            o.Application, o.Course, o.MemberTypes, o.Auditors, o.Offices, o.CircularMail, o.Tasks, StatuteSettings.From(o), o.PraesidiumQuorum, row is not null, row?.UpdatedAt, row?.UpdatedBy, MailTemplate.Placeholders, ClubBranding.Inspect(o),
            Warnings: BankDetails.IsValidIban(BankDetails.NormalizeIban(o.Iban)) ? null : [BankDetails.InvalidIban],
            DunningSuggestion: row is null ? null : Suggestion(o), OpeningChecks: await OpeningChecks.ListAsync(db, o.Application, ct));
    }

    public async Task<ClubSettingsDto> SaveAsync(ClubSettingsInput input, CancellationToken ct = default)
    {
        // JSON input may omit lists; treat them as empty so validation reports them.
        input = input with { FeeCategories = input.FeeCategories ?? [], DunningLevels = input.DunningLevels ?? [], MailTemplates = input.MailTemplates ?? new() };
        var errors = Validate(input);
        var keys = input.FeeCategories.Select(c => c.Key).ToHashSet();
        errors.AddRange(await CategoriesInUseAsync(keys, ct));

        var row = await db.ClubSettings.SingleOrDefaultAsync(s => s.Id == ClubSettings.SingletonId, ct);
        var application = input.Application is null ? null : Clean(input.Application);
        var opening = false;
        if (application is not null)
        {
            var before = Copy(club.Value);
            row?.ApplyTo(before);
            if (DeclarationTextChanged(Clean(before.Application), application))
                errors.Add("Ein Erklärungstext wurde geändert: Bitte auch die Textversion ändern.");
            else if (errors.Count == 0 && await Privacy.ConsentTexts.RecordAsync(db, Clean(before.Application), application, clock.GetUtcNow(), actor.Name, ct) is { } error)
                errors.Add(error);
            opening = application.OnlineOpen && !before.Application.OnlineOpen;
            if (opening) errors.AddRange(await OpeningProblemsAsync(application, ct));
        }
        if (input.CircularMail is { } circular && errors.Count == 0)
        {
            var before = Copy(club.Value);
            row?.ApplyTo(before);
            input = input with { CircularMail = circular = Clean(circular) };
            // As above: one version must never stand for two texts.
            if ((before.CircularMail.ConsentTextVersion == circular.ConsentTextVersion && before.CircularMail.ConsentText != circular.ConsentText)
                || await db.Declarations.AnyAsync(d => d.Kind == DeclarationKind.Advertising && d.TextVersion == circular.ConsentTextVersion && d.Text != circular.ConsentText, ct))
                errors.Add("Der Text der Einwilligung zu Werbung wurde geändert: Bitte vergib dafür eine neue Textversion.");
        }
        if (input.Offices is { } offices && errors.Count == 0) errors.AddRange(await CheckFunctionsAsync(offices, ct));
        if (errors.Count > 0) throw new DomainException(string.Join(" ", errors));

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
            Level = l.Level, MonthsAfterDue = l.MonthsAfterDue, DaysAfterDue = l.DaysAfterDue, Label = l.Label.Trim(), Text = string.IsNullOrWhiteSpace(l.Text) ? null : l.Text,
        }), ClubSettings.Json);
        row.MailTemplates = JsonSerializer.Serialize(input.MailTemplates, ClubSettings.Json);
        if (application is not null) row.Application = JsonSerializer.Serialize(application, ClubSettings.Json);
        if (input.Course.ValueKind != JsonValueKind.Undefined)
        {
            TryReadCourse(input.Course, out var course);
            row.Course = JsonSerializer.Serialize(course, ClubSettings.Json);
        }
        if (input.MemberTypes is not null) row.MemberTypes = JsonSerializer.Serialize(input.MemberTypes, ClubSettings.Json);
        if (input.Auditors is not null) row.Auditors = JsonSerializer.Serialize(input.Auditors, ClubSettings.Json);
        if (input.CircularMail is not null) row.CircularMail = JsonSerializer.Serialize(input.CircularMail, ClubSettings.Json);
        if (input.Offices is not null) row.Offices = JsonSerializer.Serialize(OfficeFunctions.Clean(input.Offices), ClubSettings.Json);
        if (input.Tasks is not null) row.Tasks = JsonSerializer.Serialize(input.Tasks, ClubSettings.Json);
        if (input.Statutes is not null) row.Statutes = JsonSerializer.Serialize(input.Statutes.Clean(), ClubSettings.Json);
        if (db.Entry(row).State == EntityState.Added || db.ChangeTracker.HasChanges())
        {
            row.UpdatedAt = clock.GetUtcNow();
            row.UpdatedBy = actor.Name;
        }
        await db.SaveChangesAsync(ct);
        cache.Invalidate();
        var o = Copy(club.Value);
        row.ApplyTo(o);
        var checks = await OpeningChecks.ListAsync(db, o.Application, ct);
        var warnings = input.Offices is null ? [] : await SeatWarningsAsync(o.Offices, ct);
        // Only when it is opened: while it is open, the list on the settings page shows what is missing.
        if (opening) warnings.AddRange(checks.Where(c => !c.Done).Select(c => $"Der Online-Antrag ist offen, aber das fehlt noch: {c.Text}"));
        return new(o.Name, o.Iban, o.Bic, o.ApprovalThreshold, o.FeeCategories, o.DunningLevels, o.MailTemplates,
            o.Application, o.Course, o.MemberTypes, o.Auditors, o.Offices, o.CircularMail, o.Tasks, StatuteSettings.From(o), o.PraesidiumQuorum, true, row.UpdatedAt, row.UpdatedBy,
            MailTemplate.Placeholders, ClubBranding.Inspect(o), warnings, Suggestion(o), checks);
    }

    /// <summary>Categories that members or open applications have but that would no longer exist; the next fee run would fail.</summary>
    private async Task<List<string>> CategoriesInUseAsync(HashSet<string> keys, CancellationToken ct)
    {
        var errors = new List<string>();
        var inUse = await db.Members.Where(m => m.Status == MemberStatus.Applied || m.Status == MemberStatus.Active)
            .Select(m => m.FeeCategory).Distinct().ToListAsync(ct);
        var missing = inUse.Where(k => !keys.Contains(k)).ToList();
        if (missing.Count > 0) errors.Add($"Beitragskategorie wird noch von Mitgliedern verwendet: {string.Join(", ", missing)}.");
        var openApplications = await db.MembershipApplications
            .Where(a => a.Status == ApplicationStatus.Unconfirmed || a.Status == ApplicationStatus.Applied || a.Status == ApplicationStatus.Accepted)
            .Select(a => a.FeeCategory).Distinct().ToListAsync(ct);
        missing = openApplications.Where(k => !keys.Contains(k)).ToList();
        if (missing.Count > 0) errors.Add($"Beitragskategorie wird noch von offenen Anträgen verwendet: {string.Join(", ", missing)}.");
        return errors;
    }

    /// <summary>The default reminder periods, if the saved ones differ and nobody has answered the hint yet. Nothing is taken over without a click.</summary>
    private static List<DunningLevelOption>? Suggestion(ClubOptions o)
    {
        var levels = new ClubOptions().DunningLevels;
        return o.DunningHintDone || o.DunningLevels.Select(Period).Order().SequenceEqual(levels.Select(Period).Order()) ? null : levels;

        static (int, int, int) Period(DunningLevelOption l) => (l.Level, l.MonthsAfterDue, l.DaysAfterDue);
    }

    /// <summary>
    /// Saves the settings of the handover on their own, so the large settings form does not need to know them. Without a stored
    /// row the current values of the configuration are stored next to it, because a row replaces the configuration as a whole.
    /// </summary>
    public async Task<HandoverOptions> SaveHandoverAsync(HandoverOptions input, CancellationToken ct = default)
    {
        input ??= new();
        input.StandardItems ??= [];
        var errors = HandoverOptions.Validate(input);
        if (errors.Count > 0) throw new DomainException(string.Join(" ", errors));
        var row = await db.ClubSettings.SingleOrDefaultAsync(s => s.Id == ClubSettings.SingletonId, ct);
        if (row is null)
        {
            var o = club.Value;
            db.ClubSettings.Add(row = new ClubSettings
            {
                Name = o.Name, Iban = o.Iban, Bic = o.Bic, ApprovalThreshold = o.ApprovalThreshold,
                FeeCategories = JsonSerializer.Serialize(o.FeeCategories, ClubSettings.Json), DunningLevels = JsonSerializer.Serialize(o.DunningLevels, ClubSettings.Json),
                MailTemplates = JsonSerializer.Serialize(o.MailTemplates, ClubSettings.Json),
            });
        }
        row.Handover = JsonSerializer.Serialize(HandoverOptions.Clean(input), ClubSettings.Json);
        row.UpdatedAt = clock.GetUtcNow();
        row.UpdatedBy = actor.Name;
        await db.SaveChangesAsync(ct);
        cache.Invalidate();
        return HandoverOptions.Clean(input);
    }

    /// <summary>Fewer seats than people are allowed, because only the Präsidium knows who has to go; it has to be told.</summary>
    private async Task<List<string>> SeatWarningsAsync(OfficeOptions offices, CancellationToken ct)
    {
        var holders = await OfficeDirectory.PraesidiumAsync(db, offices, ClubTime.Today(clock), ct);
        return offices.Functions.Select(f => (f, Count: holders.Count(m => OfficeFunctions.Has(m.PraesidiumFunction, f.Name)))).Where(x => x.Count > x.f.Seats)
            .Select(x => $"Die Funktion „{x.f.Name}“ haben derzeit {x.Count} Personen, eingestellt {(x.f.Seats == 1 ? "ist eine" : $"sind {x.f.Seats}")}. Es bleibt dabei, bis jemand ein Ende einträgt (Funktionen & Meldungen).").ToList();
    }

    /// <summary>Functions in use stay, and the function with the casting vote has to exist.</summary>
    private async Task<List<string>> CheckFunctionsAsync(OfficeOptions offices, CancellationToken ct)
    {
        var errors = new List<string>();
        var today = ClubTime.Today(clock);
        var used = await db.OfficeTerms.Where(t => t.EndedOn == null || t.EndedOn > today).Select(t => t.Function).Distinct().ToListAsync(ct);
        var missing = used.Where(f => !offices.Functions.Any(x => x.Name.Trim() == f)).ToList();
        if (missing.Count > 0) errors.Add($"Funktion im Präsidium hat noch laufende Funktionsperioden: {string.Join(", ", missing)}.");
        if (!offices.Functions.Any(x => OfficeFunctions.Same(x.Name, club.Value.ChairFunction)))
            errors.Add($"Die Funktion „{club.Value.ChairFunction}“ entscheidet bei Stimmengleichheit und muss bei den Funktionen im Präsidium stehen.");
        return errors;
    }

    private async Task<IEnumerable<string>> OpeningProblemsAsync(ApplicationOptions application, CancellationToken ct) =>
        (await OpeningChecks.ListAsync(db, application, ct)).Where(c => c is { Blocks: true, Done: false }).Select(c => $"Der Online-Antrag kann noch nicht geöffnet werden. Das fehlt: {c.Text}");

    /// <summary>Removes the stored settings; the configuration values apply again.</summary>
    public async Task ResetAsync(CancellationToken ct = default)
    {
        var row = await db.ClubSettings.SingleOrDefaultAsync(s => s.Id == ClubSettings.SingletonId, ct);
        if (row is null) return;
        // As in Program.cs: configured categories replace the defaults.
        var configured = config.GetSection("Club:FeeCategories") is var section && section.Exists() ? section.Get<List<FeeCategoryOption>>() : null;
        var inUse = await CategoriesInUseAsync((configured ?? new ClubOptions().FeeCategories).Select(c => c.Key).ToHashSet(), ct);
        if (inUse.Count > 0) throw new DomainException($"In der Grundeinstellung fehlt etwas, das noch gebraucht wird. {string.Join(" ", inUse)}");
        // Going back to the configuration must not open the form past the checks.
        var before = Copy(club.Value);
        row.ApplyTo(before);
        if (!before.Application.OnlineOpen && config.GetValue<bool>("Club:Application:OnlineOpen") && (await OpeningProblemsAsync(before.Application, ct)).ToList() is { Count: > 0 } problems)
            throw new DomainException(string.Join(" ", problems));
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
        else if (!InputRules.IsAmount(input.ApprovalThreshold)) errors.Add("Die Freigabegrenze ist zu hoch oder hat mehr als zwei Nachkommastellen.");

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
        if (levels.Any(l => l.DaysAfterDue is < 0 or > 365 || l.MonthsAfterDue is < 0 or > 24 || l.DaysAfterDue + l.MonthsAfterDue < 1)) errors.Add("Mahnstufen brauchen mindestens 1 Tag oder 1 Monat nach Fälligkeit (höchstens 24 Monate und 365 Tage).");
        if (levels.Any(l => string.IsNullOrWhiteSpace(l.Label))) errors.Add("Jede Mahnstufe braucht eine Bezeichnung.");
        var ordered = levels.OrderBy(l => l.Level).ToList();
        if (ordered.Zip(ordered.Skip(1)).Any(p => !Dunning.Later(p.Second, p.First))) errors.Add("Höhere Mahnstufen müssen später kommen.");

        var t = input.MailTemplates ?? new MailTemplateOptions();
        var texts = new (string Kind, string Label, string? Text, bool Required)[]
        {
            ("FeeNotice", "Betreff Vorschreibung", t.FeeNoticeSubject, true), ("FeeNotice", "Text Vorschreibung", t.FeeNoticeBody, true),
            ("Dunning", "Betreff Mahnung", t.DunningSubject, true), ("Dunning", "Text Mahnung", t.DunningBody, true),
            ("LoanReminder", "Betreff Rückgabe", t.LoanReminderSubject, true), ("LoanReminder", "Text Rückgabe", t.LoanReminderBody, true),
            ("Acceptance", "Betreff Aufnahme", t.AcceptanceSubject, true), ("Acceptance", "Text Aufnahme", t.AcceptanceBody, true),
            ("Rejection", "Betreff Ablehnung", t.RejectionSubject, true), ("Rejection", "Text Ablehnung", t.RejectionBody, true),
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
        if (input.Application is { } a) ValidateApplication(a, errors);
        if (input.MemberTypes is { } types)
        {
            MemberTypeRule?[] rules = [types.Supporting, types.Ordinary, types.Honorary];
            if (rules.Any(r => r is null || !Enum.IsDefined(r.DecidedBy))) errors.Add("Die Angaben zu den Mitgliedsarten sind unvollständig.");
            else if (!rules.Any(r => r!.CanVote)) errors.Add("Mindestens eine Mitgliedsart muss in der Generalversammlung stimmberechtigt sein.");
        }
        if (input.Auditors is { } auditors)
        {
            if (auditors.TermYears is < 1 or > 20) errors.Add("Die Funktionsperiode der Rechnungsprüfer/innen muss zwischen 1 und 20 Jahren liegen.");
            if (auditors.ReminderDays is < 1 or > 365) errors.Add("Die Erinnerung vor dem Ende der Funktionsperiode muss zwischen 1 und 365 Tagen liegen.");
            if (auditors.ChangeHintAfterTerms is < 0 or > 20) errors.Add("Der Hinweis auf einen Wechsel muss zwischen 0 (aus) und 20 Funktionsperioden liegen.");
        }
        if (input.CircularMail is { } circular)
        {
            if (!string.IsNullOrWhiteSpace(circular.ReplyTo) && EmailAddress.Normalize(circular.ReplyTo) is null)
                errors.Add("Die Antwortadresse für Rundschreiben ist ungültig.");
            if (circular.RecipientRetentionMonths is < 1 or > 120) errors.Add("Die Aufbewahrung der Empfängerlisten muss zwischen 1 und 120 Monaten liegen.");
            if (string.IsNullOrWhiteSpace(circular.ConsentText) || circular.ConsentText.Length > 2000) errors.Add("Der Text der Einwilligung zu Werbung fehlt oder ist zu lang.");
            if (string.IsNullOrWhiteSpace(circular.ConsentTextVersion) || circular.ConsentTextVersion.Trim().Length > 50) errors.Add("Die Textversion der Einwilligung zu Werbung fehlt oder ist zu lang.");
        }
        if (input.Offices is { } offices) errors.AddRange(OfficeFunctions.Validate(offices));
        if (input.Tasks is { RetentionMonths: < 1 or > 120 }) errors.Add("Die Aufbewahrung erledigter Aufgaben muss zwischen 1 und 120 Monaten liegen.");
        if (input.Statutes is { } statutes) errors.AddRange(statutes.Validate());
        if (input.Course.ValueKind != JsonValueKind.Undefined)
        {
            if (!TryReadCourse(input.Course, out var course)) errors.Add("Die Angaben zum Kurs sind ungültig.");
            else if (course is not null)
            {
                if (string.IsNullOrWhiteSpace(course.Name)) errors.Add("Der Kursname fehlt.");
                else if (course.Name.Length > 200) errors.Add("Der Kursname ist zu lang.");
                if (course.Fee is < 0 or > 100_000 || decimal.Round(course.Fee, 2) != course.Fee)
                    errors.Add("Die Kursgebühr muss zwischen 0 und 100.000 € liegen und höchstens zwei Nachkommastellen haben.");
            }
        }
        return errors;
    }

    private static void ValidateApplication(ApplicationOptions a, List<string> errors)
    {
        foreach (var (label, text) in new[] { ("Statuten", a.StatutesText), ("Datenschutz", a.PrivacyText), ("Fotos", a.PhotoText) })
            if (string.IsNullOrWhiteSpace(text)) errors.Add($"Der Erklärungstext „{label}“ fehlt.");
        if (string.IsNullOrWhiteSpace(a.TextVersion)) errors.Add("Die Textversion fehlt.");
        else if (a.TextVersion.Trim().Length > 50) errors.Add("Die Textversion ist zu lang.");
        foreach (var (label, url) in new[] { ("Statuten", a.StatutesUrl), ("Datenschutz", a.PrivacyUrl) })
            if (!string.IsNullOrWhiteSpace(url) && !(Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https"))
                errors.Add($"Der Link „{label}“ muss mit http:// oder https:// beginnen.");
        if (new[] { a.ConfirmationDays, a.PaymentReminderDays, a.PaymentLapseDays, a.OnboardingReminderDays }.Any(d => d is < 1 or > 365))
            errors.Add("Fristen müssen zwischen 1 und 365 Tagen liegen.");
        if (a.ClosedRetentionMonths is < 1 or > 120) errors.Add("Die Aufbewahrung abgelehnter Anträge muss zwischen 1 und 120 Monaten liegen.");
        if (a.PaymentReminderDays >= a.PaymentLapseDays) errors.Add("Die Zahlungserinnerung muss vor dem Verfall des Antrags kommen.");
    }

    /// <summary>False if the JSON is not a course; JSON null yields no course.</summary>
    private static bool TryReadCourse(JsonElement json, out CourseOptions? course)
    {
        try
        {
            course = json.Deserialize<CourseOptions>(ClubSettings.Json);
            if (course is not null) course.Name = (course.Name ?? "").Trim();
            return true;
        }
        catch (JsonException)
        {
            course = null;
            return false;
        }
    }

    private static CircularMailOptions Clean(CircularMailOptions c) => new()
    {
        ReplyTo = Privacy.Input.Email(c.ReplyTo), RecipientRetentionMonths = c.RecipientRetentionMonths,
        ConsentText = (c.ConsentText ?? "").ReplaceLineEndings("\n").Trim(), ConsentTextVersion = (c.ConsentTextVersion ?? "").Trim(),
    };

    private static ApplicationOptions Clean(ApplicationOptions a)
    {
        static string? Optional(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        static string Text(string? s) => (s ?? "").ReplaceLineEndings("\n").Trim();
        return new()
        {
            OnlineOpen = a.OnlineOpen, FrameworkResolution = Optional(a.FrameworkResolution), StatutesUrl = Optional(a.StatutesUrl), PrivacyUrl = Optional(a.PrivacyUrl),
            TextVersion = Text(a.TextVersion), StatutesText = Text(a.StatutesText), PrivacyText = Text(a.PrivacyText), PhotoText = Text(a.PhotoText),
            ConfirmationDays = a.ConfirmationDays, PaymentReminderDays = a.PaymentReminderDays, PaymentLapseDays = a.PaymentLapseDays,
            ClosedRetentionMonths = a.ClosedRetentionMonths, OnboardingReminderDays = a.OnboardingReminderDays,
        };
    }

    /// <summary>A declaration refers to its text by version, so one version must never stand for two texts.</summary>
    private static bool DeclarationTextChanged(ApplicationOptions before, ApplicationOptions after) =>
        before.TextVersion == after.TextVersion
        && (before.StatutesText, before.PrivacyText, before.PhotoText) != (after.StatutesText, after.PrivacyText, after.PhotoText);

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
