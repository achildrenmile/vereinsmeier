using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

public sealed record SnapshotProcessor(string Name, ProcessorKind Kind, string Purpose, string Place, bool? ThirdCountry, string Safeguards, DateOnly? AgreementDate);

public sealed record SnapshotEntry(string Title, string Purpose, string LegalBasis, string PersonCategories, string DataCategories, string Recipients,
    List<SnapshotProcessor> Processors, string ThirdCountries, string ErasurePeriods, string SecurityMeasures);

/// <summary>Everything an approved version says, independent of later changes.</summary>
public sealed record RecordSnapshot(string Controller, string ControllerDetails, string? ContactName, string? ContactEmail, string? ContactPhone, List<SnapshotEntry> Entries);

public sealed record ActivityInput(string? Title, string? Purpose, string? LegalBasis, string? PersonCategories, string? DataCategories, string? Recipients,
    string? ThirdCountries, string? ErasureNote, string? SecurityMeasures);

/// <param name="Periods">From the settings, read only.</param>
/// <param name="NeedsReview">The periods changed since a person last checked the entry ("prüfen").</param>
public sealed record ActivityDto(Guid Id, string? TemplateKey, string Title, string Purpose, string LegalBasis, string PersonCategories, string DataCategories,
    string Recipients, string ThirdCountries, string Periods, string ErasureNote, string SecurityMeasures, bool NeedsReview, List<string> Missing,
    List<string> Processors, DateTimeOffset UpdatedAt, string UpdatedBy);

public sealed record RecordVersionDto(int Number, DateOnly ApprovedOn, string ApprovedBy, string? ResolutionLabel)
{
    public static RecordVersionDto From(RecordVersion v) => new(v.Number, v.ApprovedOn, v.ApprovedBy, v.ResolutionLabel);
}

/// <param name="Blockers">What has to be done before the record can be approved.</param>
/// <param name="ContentHash">Sent back with the approval, so that nobody approves changes they have not seen.</param>
public sealed record RecordDto(List<ActivityDto> Entries, List<string> MissingTemplates, List<string> Blockers, string ContentHash, bool ChangedSinceApproval,
    List<RecordVersionDto> Versions);

public sealed record ApproveInput(string? ContentHash, Guid? ResolutionId);

/// <summary>Record of processing activities (UC-P-01): editable entries and approved, immutable versions.</summary>
public sealed class ProcessingRecord(VereinsDb db, IOptionsSnapshot<ClubOptions> club, ICurrentActor actor, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task<RecordDto> GetAsync(CancellationToken ct = default)
    {
        var (activities, processors, settings) = await LoadAsync(ct);
        var entries = activities.Select(a => ToDto(a, processors, settings)).ToList();
        var hash = Hash(Serialize(Snapshot(activities, processors, settings)));
        var versions = await db.RecordVersions.AsNoTracking().OrderByDescending(v => v.Number).ToListAsync(ct);
        var present = activities.Select(a => a.TemplateKey).ToHashSet();
        return new(entries, ProcessingTemplates.All.Where(t => !present.Contains(t.Key)).Select(t => t.Title).ToList(),
            Blockers(entries, settings), hash, versions.Count > 0 && versions[0].ContentSha256 != hash, versions.Select(RecordVersionDto.From).ToList());
    }

    /// <summary>Adds an entry for every template that is not in the record yet.</summary>
    public async Task<int> AddTemplatesAsync(CancellationToken ct = default)
    {
        var settings = await PrivacySettingsService.LoadAsync(db, ct);
        var present = await db.ProcessingActivities.Where(a => a.TemplateKey != null).Select(a => a.TemplateKey).ToListAsync(ct);
        var position = await NextPositionAsync(ct);
        var added = 0;
        foreach (var t in ProcessingTemplates.All.Where(t => !present.Contains(t.Key)))
        {
            db.ProcessingActivities.Add(Touch(new ProcessingActivity
            {
                TemplateKey = t.Key, Position = position++, Title = t.Title, Purpose = t.Purpose, LegalBasis = t.LegalBasis,
                PersonCategories = t.PersonCategories, DataCategories = t.DataCategories, Recipients = t.Recipients,
                ThirdCountries = ProcessingTemplates.ThirdCountries, SecurityMeasures = ProcessingTemplates.SecurityMeasures,
                ReviewedPeriods = RetentionPeriods.For(t.Key, club.Value, settings),
            }));
            added++;
        }
        await db.SaveChangesAsync(ct);
        return added;
    }

    /// <summary>Incomplete entries can be saved; only the approval needs all contents.</summary>
    public async Task<ActivityDto> AddAsync(ActivityInput input, CancellationToken ct = default)
    {
        var a = new ProcessingActivity { Position = await NextPositionAsync(ct) };
        Apply(a, input);
        db.ProcessingActivities.Add(Touch(a));
        await db.SaveChangesAsync(ct);
        return ToDto(a, [], await PrivacySettingsService.LoadAsync(db, ct));
    }

    public async Task<ActivityDto> UpdateAsync(Guid id, ActivityInput input, CancellationToken ct = default)
    {
        var a = await FindAsync(id, ct);
        Apply(a, input);
        Touch(a);
        await db.SaveChangesAsync(ct);
        return ToDto(a, await db.Processors.AsNoTracking().ToListAsync(ct), await PrivacySettingsService.LoadAsync(db, ct));
    }

    /// <summary>A person has checked the entry against the changed periods; <paramref name="seen"/> is the text that was shown.</summary>
    public async Task ReviewedAsync(Guid id, string? seen, CancellationToken ct = default)
    {
        var a = await FindAsync(id, ct);
        var current = RetentionPeriods.For(a.TemplateKey, club.Value, await PrivacySettingsService.LoadAsync(db, ct));
        if (seen != current) throw new DomainException("Die Löschfristen haben sich gerade geändert. Bitte lade die Seite neu.");
        a.ReviewedPeriods = current;
        Touch(a);
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        db.ProcessingActivities.Remove(await FindAsync(id, ct));
        var endsReleases = false;
        foreach (var p in await db.Processors.Where(p => p.ActivityIds.Contains(id)).ToListAsync(ct))
        {
            p.ActivityIds = p.ActivityIds.Where(x => x != id).ToList();
            ProcessorService.Changed(p, clock, actor);
            if (p.ServiceKey == ExternalServices.AiRecognition) { await Recognition.RecognitionService.EndReleasesAsync(db, ct); endsReleases = true; }
        }
        if (endsReleases) await Recognition.RecognitionService.SaveEndingReleasesAsync(db, ct);
        else await db.SaveChangesAsync(ct);
    }

    /// <summary>Stores the record as a new version with today's date.</summary>
    public async Task<RecordVersionDto> ApproveAsync(ApproveInput input, string approver, CancellationToken ct = default)
    {
        var (activities, processors, settings) = await LoadAsync(ct);
        var blockers = Blockers(activities.Select(a => ToDto(a, processors, settings)).ToList(), settings);
        if (blockers.Count > 0) throw new DomainException("Das Verzeichnis kann noch nicht freigegeben werden: " + string.Join(" ", blockers));
        var content = Serialize(Snapshot(activities, processors, settings));
        if (input.ContentHash != Hash(content)) throw new DomainException("Das Verzeichnis wurde inzwischen geändert. Bitte lade die Seite neu und prüfe es noch einmal.");
        var v = new RecordVersion
        {
            Number = (await db.RecordVersions.MaxAsync(x => (int?)x.Number, ct) ?? 0) + 1,
            ApprovedOn = ClubTime.Today(clock), ApprovedAt = clock.GetUtcNow(), ApprovedBy = approver,
            ResolutionId = input.ResolutionId, ResolutionLabel = await ResolutionLabelAsync(db, input.ResolutionId, ct),
            Content = content, ContentSha256 = Hash(content),
        };
        db.RecordVersions.Add(v);
        await SaveVersionAsync(db, ct);
        return RecordVersionDto.From(v);
    }

    /// <summary>The unique number lets only one of several parallel approvals through; the others hear why.</summary>
    internal static async Task SaveVersionAsync(VereinsDb db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new DomainException("Gerade wurde schon eine neue Version gespeichert. Bitte lade die Seite neu.");
        }
    }

    public async Task<(RecordVersion Version, RecordSnapshot Content)?> VersionAsync(int number, CancellationToken ct = default)
    {
        var v = await db.RecordVersions.AsNoTracking().SingleOrDefaultAsync(x => x.Number == number, ct);
        return v is null ? null : (v, JsonSerializer.Deserialize<RecordSnapshot>(v.Content, Json)!);
    }

    /// <summary>The label of an adopted resolution; null without one.</summary>
    public static async Task<string?> ResolutionLabelAsync(VereinsDb db, Guid? id, CancellationToken ct)
    {
        if (id is null) return null;
        var r = await ResolutionLookup.FindAsync(db, id.Value, ResolutionUse.HistoricalSource, ct) ?? throw new DomainException("Beschluss nicht gefunden.");
        return r.Outcome == ResolutionOutcome.Adopted ? r.Label : throw new DomainException("Der Beschluss wurde nicht angenommen.");
    }

    /// <summary>The latest approved version; null before the first approval.</summary>
    public async Task<RecordSnapshot?> ApprovedAsync(CancellationToken ct = default) =>
        await db.RecordVersions.MaxAsync(v => (int?)v.Number, ct) is { } last ? (await VersionAsync(last, ct))?.Content : null;

    /// <summary>The state being edited, for the draft of the privacy information.</summary>
    public async Task<RecordSnapshot> CurrentAsync(CancellationToken ct = default)
    {
        var (activities, processors, settings) = await LoadAsync(ct);
        return Snapshot(activities, processors, settings);
    }

    private async Task<(List<ProcessingActivity>, List<Processor>, PrivacySettings)> LoadAsync(CancellationToken ct) =>
        (await db.ProcessingActivities.AsNoTracking().OrderBy(a => a.Position).ThenBy(a => a.Id).ToListAsync(ct),
            await db.Processors.AsNoTracking().OrderBy(p => p.Name).ThenBy(p => p.Id).ToListAsync(ct),
            await PrivacySettingsService.LoadAsync(db, ct));

    private static List<Processor> Linked(ProcessingActivity a, List<Processor> processors) =>
        processors.Where(p => p.EndedOn is null && p.ActivityIds.Contains(a.Id)).ToList();

    private RecordSnapshot Snapshot(List<ProcessingActivity> activities, List<Processor> processors, PrivacySettings s) => new(
        club.Value.Name, s.ControllerDetails, s.ContactName, s.ContactEmail, s.ContactPhone,
        activities.Select(a => new SnapshotEntry(a.Title, a.Purpose, a.LegalBasis, a.PersonCategories, a.DataCategories, a.Recipients,
            Linked(a, processors).Select(p => new SnapshotProcessor(p.Name, p.Kind, p.Purpose, p.Place, p.ThirdCountry, p.Safeguards, p.AgreementDate)).ToList(),
            a.ThirdCountries, string.Join("\n", new[] { RetentionPeriods.For(a.TemplateKey, club.Value, s), a.ErasureNote }.Where(x => x != "")), a.SecurityMeasures)).ToList());

    private ActivityDto ToDto(ProcessingActivity a, List<Processor> processors, PrivacySettings s)
    {
        var periods = RetentionPeriods.For(a.TemplateKey, club.Value, s);
        var linked = Linked(a, processors);
        var missing = new List<string>();
        void Need(string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Contains(ProcessingTemplates.Todo, StringComparison.OrdinalIgnoreCase)) missing.Add(label);
        }
        Need("Bezeichnung", a.Title);
        Need("Zweck", a.Purpose);
        Need("Rechtsgrundlage", a.LegalBasis);
        Need("Betroffene Personen", a.PersonCategories);
        Need("Datenkategorien", a.DataCategories);
        Need("Empfänger", a.Recipients);
        Need("Drittländer", a.ThirdCountries);
        Need("Löschfristen", periods + a.ErasureNote);
        Need("Sicherheitsmaßnahmen", a.SecurityMeasures);
        missing.AddRange(linked.Where(p => p.ThirdCountry is null || (p.ThirdCountry == true && string.IsNullOrWhiteSpace(p.Safeguards)))
            .Select(p => $"Angabe zu Drittländern bei „{p.Name}“"));
        return new(a.Id, a.TemplateKey, a.Title, a.Purpose, a.LegalBasis, a.PersonCategories, a.DataCategories, a.Recipients, a.ThirdCountries,
            periods, a.ErasureNote, a.SecurityMeasures, periods != a.ReviewedPeriods, missing, linked.Select(p => p.Name).ToList(), a.UpdatedAt, a.UpdatedBy);
    }

    private static List<string> Blockers(List<ActivityDto> entries, PrivacySettings s)
    {
        var result = new List<string>();
        if (entries.Count == 0) result.Add("Es gibt noch keine Einträge.");
        if (string.IsNullOrWhiteSpace(s.ControllerDetails)) result.Add("Anschrift und Kontakt des Vereins fehlen.");
        if (s.ContactName is null) result.Add("Die Kontaktperson für Datenschutz fehlt.");
        foreach (var e in entries)
        {
            var title = e.Title == "" ? "Eintrag ohne Bezeichnung" : e.Title;
            if (e.Missing.Count > 0) result.Add($"{title}: {string.Join(", ", e.Missing)} ergänzen.");
            if (e.NeedsReview) result.Add($"{title}: geänderte Löschfristen prüfen.");
        }
        return result;
    }

    private static void Apply(ProcessingActivity a, ActivityInput i)
    {
        a.Title = Input.Required(i.Title, "Bezeichnung", 200);
        a.Purpose = Input.Optional(i.Purpose, "Zweck") ?? "";
        a.LegalBasis = Input.Optional(i.LegalBasis, "Rechtsgrundlage") ?? "";
        a.PersonCategories = Input.Optional(i.PersonCategories, "Betroffene Personen") ?? "";
        a.DataCategories = Input.Optional(i.DataCategories, "Datenkategorien") ?? "";
        a.Recipients = Input.Optional(i.Recipients, "Empfänger") ?? "";
        a.ThirdCountries = Input.Optional(i.ThirdCountries, "Drittländer") ?? "";
        a.ErasureNote = Input.Optional(i.ErasureNote, "Löschfristen") ?? "";
        a.SecurityMeasures = Input.Optional(i.SecurityMeasures, "Sicherheitsmaßnahmen") ?? "";
    }

    private ProcessingActivity Touch(ProcessingActivity a)
    {
        a.UpdatedAt = clock.GetUtcNow();
        a.UpdatedBy = actor.Name;
        return a;
    }

    private async Task<int> NextPositionAsync(CancellationToken ct) => (await db.ProcessingActivities.MaxAsync(a => (int?)a.Position, ct) ?? 0) + 1;

    private async Task<ProcessingActivity> FindAsync(Guid id, CancellationToken ct) =>
        await db.ProcessingActivities.FindAsync([id], ct) ?? throw new DomainException("Eintrag nicht gefunden.");

    private static string Serialize(RecordSnapshot s) => JsonSerializer.Serialize(s, Json);

    private static string Hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}
