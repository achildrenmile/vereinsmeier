using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

/// <summary>Suggested content of the entry under "Dienstleister". Everything the club has to check is marked "[bitte prüfen".</summary>
public sealed record ProcessorTemplate(string Name, string Purpose, string DataCategories, string Place, bool ThirdCountry, string Safeguards, string Recipient, string Retention, string Sources);

public sealed record ExternalService(string Key, string Name, ProcessorTemplate? Template = null);

/// <summary>Optional external services of this app. Each is off until <see cref="ExternalServiceGate"/> allows it.</summary>
public static class ExternalServices
{
    /// <summary>Recognition of images and scans (UC-T-05).</summary>
    public const string AiRecognition = "ai-recognition";

    public static readonly IReadOnlyList<ExternalService> All = [new(AiRecognition, "KI-Erkennung von Bildern und Scans", new ProcessorTemplate(
        "Anthropic, PBC (Claude API)",
        "Lesen von fotografierten Listen und Formularen der Mitgliederübernahme als Vorschlag, den eine Person prüft und bestätigt. Nur freigegebene Bilder werden gesendet.",
        "Das freigegebene Bild mit allem, was darauf steht (meist Name, Adresse, E-Mail, Telefon, Geburtsdatum, Rufzeichen). Keine Metadaten, keine Namen oder Kennungen aus der App.",
        "USA. [bitte prüfen: Verarbeitungsort laut Vertrag und Liste der Unterauftragsverarbeiter]",
        true,
        "[bitte prüfen: Der Auftragsverarbeitungsvertrag des Anbieters (Data Processing Addendum) ist Teil seiner Geschäftsbedingungen und nennt die EU-Standardvertragsklauseln (Module 2 und 3). Ob der Anbieter außerdem am EU-US Data Privacy Framework teilnimmt, hat der Verein selbst zu prüfen.]",
        "Auftragsverarbeiter (Empfänger: Anthropic, PBC, und die Unterauftragsverarbeiter laut Liste des Anbieters)",
        "Eingaben und Antworten werden nach Angabe des Anbieters im Normalfall innerhalb von 30 Tagen gelöscht, mit Ausnahmen (zum Beispiel Verstöße gegen Nutzungsbedingungen, rechtliche Pflichten). Eine Vereinbarung ohne Speicherung gibt es auf Anfrage. [bitte prüfen]",
        "https://www.anthropic.com/legal/data-processing-addendum; https://www.anthropic.com/subprocessors; https://privacy.claude.com/en/articles/7996866-how-long-do-you-store-my-organization-s-data (Stand 2026-12-13, vom Verein zu prüfen)"))];
}

/// <param name="Missing">What is missing, in German; empty if the service may be used.</param>
public sealed record ServiceGateResult(bool Allowed, IReadOnlyList<string> Missing);

/// <summary>
/// Answers whether an optional external service may be used (UC-P-02). Call it right before every use, not only when the
/// service is switched on: an entry can become incomplete, end or lose its release. Fails closed: an unknown service or a
/// missing entry is refused, and an error while reading reaches the caller as an exception.
/// </summary>
public sealed class ExternalServiceGate(VereinsDb db, TimeProvider clock)
{
    public async Task<ServiceGateResult> CheckAsync(string serviceKey, CancellationToken ct = default)
    {
        if (ExternalServices.All.All(s => s.Key != serviceKey)) return new(false, ["Der Dienst ist der App nicht bekannt."]);
        var p = await db.Processors.AsNoTracking().SingleOrDefaultAsync(x => x.ServiceKey == serviceKey, ct);
        if (p is null) return new(false, ["Es gibt keinen Eintrag unter „Dienstleister“."]);
        var missing = await MissingAsync(p, ct);
        if (p.ReleasedAt is null) missing.Add("Freigabe durch ein Präsidiumsmitglied");
        return new(missing.Count == 0, missing);
    }

    /// <summary>Throws with the missing items if the service may not be used.</summary>
    public async Task RequireAsync(string serviceKey, CancellationToken ct = default)
    {
        var result = await CheckAsync(serviceKey, ct);
        if (!result.Allowed) throw new DomainException("Der externe Dienst darf nicht verwendet werden. Es fehlt: " + string.Join(", ", result.Missing) + ".");
    }

    /// <summary>What is missing for a release, without the release itself.</summary>
    internal async Task<List<string>> MissingAsync(Processor p, CancellationToken ct)
    {
        var missing = ProcessorRules.Missing(p, ClubTime.Today(clock));
        if (p.Kind != ProcessorKind.Processor) missing.Add("Einstufung als Auftragsverarbeiter");
        // A link to a deleted entry does not count.
        if (p.ActivityIds.Count > 0 && !await db.ProcessingActivities.AnyAsync(a => p.ActivityIds.Contains(a.Id), ct)) missing.Add(ProcessorRules.ActivityLabel);
        return missing;
    }
}

public static class ProcessorRules
{
    public const string ActivityLabel = "Verknüpfung mit dem Verarbeitungsverzeichnis";

    /// <summary>Missing contents of an entry (UC-P-02). A recipient of its own needs no processing agreement.</summary>
    public static List<string> Missing(Processor p, DateOnly today)
    {
        var missing = new List<string>();
        void Need(string label, bool ok)
        {
            if (!ok) missing.Add(label);
        }
        Need("Name", !string.IsNullOrWhiteSpace(p.Name));
        Need("Zweck", !string.IsNullOrWhiteSpace(p.Purpose));
        Need("Datenkategorien", !string.IsNullOrWhiteSpace(p.DataCategories));
        Need("Ort der Verarbeitung", !string.IsNullOrWhiteSpace(p.Place));
        Need("Angabe, ob Daten in ein Drittland gehen", p.ThirdCountry is not null);
        if (p.ThirdCountry == true) Need("Garantien für das Drittland", !string.IsNullOrWhiteSpace(p.Safeguards));
        if (p.Kind == ProcessorKind.Processor)
        {
            Need("Auftragsverarbeitungsvertrag (Datei oder Link)", p.AgreementFileKey is not null || !string.IsNullOrWhiteSpace(p.AgreementUrl));
            Need("Datum des Auftragsverarbeitungsvertrags", p.AgreementDate is { } d && d <= today);
        }
        Need(ActivityLabel, p.ActivityIds.Count > 0);
        // A template marks what the club has to check; the entry is not complete until it was checked and the mark removed.
        // The safeguards count only for a third country: otherwise the form does not show them and nobody could remove the mark.
        Need("Geprüfte Angaben (Stellen mit „[bitte …“ sind noch zu prüfen)", !new string?[] { p.Name, p.Purpose, p.DataCategories, p.Place, p.ThirdCountry == true ? p.Safeguards : null }.Any(t => t is not null && t.Contains("[bitte", StringComparison.OrdinalIgnoreCase)));
        Need("Aufrechter Vertrag (der Eintrag ist beendet)", p.EndedOn is null);
        return missing;
    }
}

public sealed record ProcessorInput(string? Name, ProcessorKind Kind, string? ServiceKey, string? Purpose, string? DataCategories, string? Place, bool? ThirdCountry,
    string? Safeguards, DateOnly? AgreementDate, string? AgreementUrl, List<Guid>? ActivityIds, DateOnly? EndedOn);

public sealed record ReleaseInput(DateTimeOffset? UpdatedAt);

public sealed record ProcessorDto(Guid Id, string Name, ProcessorKind Kind, string? ServiceKey, string Purpose, string DataCategories, string Place, bool? ThirdCountry,
    string Safeguards, DateOnly? AgreementDate, string? AgreementUrl, bool HasAgreementFile, List<Guid> ActivityIds, DateOnly? EndedOn,
    DateTimeOffset? ReleasedAt, string? ReleasedBy, List<string> Missing, DateTimeOffset UpdatedAt);

public sealed record ServiceStateDto(string Key, string Name, bool Allowed, IReadOnlyList<string> Missing, ProcessorTemplate? Template);

/// <summary>List of processors and recipients. Every change of an entry withdraws its release.</summary>
public sealed class ProcessorService(VereinsDb db, ExternalServiceGate gate, IFileStore files, ICurrentActor actor, TimeProvider clock, ILogger<ProcessorService> log)
{
    public const int MaxFileBytes = 10 * 1024 * 1024;

    public async Task<List<ProcessorDto>> ListAsync(CancellationToken ct = default)
    {
        var result = new List<ProcessorDto>();
        foreach (var p in await db.Processors.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct)) result.Add(await DtoAsync(p, ct));
        return result;
    }

    public async Task<List<ServiceStateDto>> ServicesAsync(CancellationToken ct = default)
    {
        var result = new List<ServiceStateDto>();
        foreach (var s in ExternalServices.All)
        {
            var state = await gate.CheckAsync(s.Key, ct);
            result.Add(new(s.Key, s.Name, state.Allowed, state.Missing, s.Template));
        }
        return result;
    }

    public async Task<ProcessorDto> SaveAsync(Guid? id, ProcessorInput i, CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        var p = id is { } known ? await FindAsync(known, ct) : new Processor();
        var key = Input.Optional(i.ServiceKey, "Dienst", 50);
        if (key is not null && ExternalServices.All.All(s => s.Key != key)) throw new DomainException("Diesen Dienst gibt es in der App nicht.");
        if (key is not null && await db.Processors.AnyAsync(x => x.ServiceKey == key && x.Id != p.Id, ct)) throw new DomainException("Für diesen Dienst gibt es schon einen Eintrag.");
        if (i.AgreementDate > today) throw new DomainException("Das Datum des Vertrags liegt in der Zukunft.");
        if (i.EndedOn > today) throw new DomainException("Das Ende liegt in der Zukunft.");
        var activities = (i.ActivityIds ?? []).Distinct().ToList();
        if (await db.ProcessingActivities.CountAsync(a => activities.Contains(a.Id), ct) != activities.Count)
            throw new DomainException("Ein verknüpfter Eintrag des Verzeichnisses wurde nicht gefunden.");

        p.Name = Input.Required(i.Name, "Name", 200);
        p.Kind = i.Kind;
        p.ServiceKey = key;
        p.Purpose = Input.Optional(i.Purpose, "Zweck") ?? "";
        p.DataCategories = Input.Optional(i.DataCategories, "Datenkategorien") ?? "";
        p.Place = Input.Optional(i.Place, "Ort der Verarbeitung", 500) ?? "";
        p.ThirdCountry = i.ThirdCountry;
        p.Safeguards = Input.Optional(i.Safeguards, "Garantien") ?? "";
        p.AgreementDate = i.AgreementDate;
        p.AgreementUrl = Input.WebLink(i.AgreementUrl, "Der Link zum Vertrag");
        p.ActivityIds = activities;
        p.EndedOn = i.EndedOn;
        Changed(p);
        if (id is null) db.Processors.Add(p);
        await EndRecognitionReleasesAsync(p, ct);
        await SaveAsync(p, ct);
        return await DtoAsync(p, ct);
    }

    /// <param name="seen"><see cref="Processor.UpdatedAt"/> of the entry that was shown, so that nobody releases a change they have not seen.</param>
    public async Task<ProcessorDto> ReleaseAsync(Guid id, DateTimeOffset? seen, CancellationToken ct = default)
    {
        var p = await FindAsync(id, ct);
        if (seen != p.UpdatedAt) throw new DomainException("Der Eintrag wurde inzwischen geändert. Bitte lade die Seite neu und prüfe ihn noch einmal.");
        if (p.ServiceKey is null) throw new DomainException("Eine Freigabe gibt es nur für externe Dienste, die die App selbst verwendet.");
        var missing = await gate.MissingAsync(p, ct);
        if (missing.Count > 0) throw new DomainException("Der Dienst kann nicht freigegeben werden. Es fehlt: " + string.Join(", ", missing) + ".");
        p.ReleasedAt = clock.GetUtcNow();
        p.ReleasedBy = actor.Name;
        await db.SaveChangesAsync(ct);
        return await DtoAsync(p, ct);
    }

    public async Task<ProcessorDto> WithdrawAsync(Guid id, CancellationToken ct = default)
    {
        var p = await FindAsync(id, ct);
        p.ReleasedAt = null;
        p.ReleasedBy = null;
        await EndRecognitionReleasesAsync(p, ct);
        await SaveAsync(p, ct);
        return await DtoAsync(p, ct);
    }

    /// <summary>Pictures released for recognition lose their release together with the approval of the service, in the same transaction.</summary>
    private async Task EndRecognitionReleasesAsync(Processor p, CancellationToken ct)
    {
        if (p.ServiceKey == ExternalServices.AiRecognition || db.Entry(p).Property(x => x.ServiceKey).OriginalValue == ExternalServices.AiRecognition)
            await Recognition.RecognitionService.EndReleasesAsync(db, ct);
    }

    /// <summary>Saves; for the entry of the recognition service the release of waiting pictures ends in the same transaction and wins against a worker.</summary>
    private Task SaveAsync(Processor p, CancellationToken ct) =>
        p.ServiceKey == ExternalServices.AiRecognition || db.Entry(p).Property(x => x.ServiceKey).OriginalValue == ExternalServices.AiRecognition
            ? Recognition.RecognitionService.SaveEndingReleasesAsync(db, ct) : db.SaveChangesAsync(ct);

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var p = await FindAsync(id, ct);
        if (p.ReleasedAt is not null) throw new DomainException("Bitte zieh zuerst die Freigabe zurück.");
        db.Processors.Remove(p);
        await EndRecognitionReleasesAsync(p, ct);
        await SaveAsync(p, ct);
        await DeleteFileAsync(p.AgreementFileKey);
    }

    public async Task<ProcessorDto> SetFileAsync(Guid id, byte[] content, CancellationToken ct = default)
    {
        var p = await FindAsync(id, ct);
        if (content.Length is 0 or > MaxFileBytes) throw new DomainException("Die Datei ist leer oder größer als 10 MB.");
        var type = ApplicationRules.Sniff(content) ?? throw new DomainException("Der Vertrag muss eine PDF-, JPEG- oder PNG-Datei sein.");
        var old = p.AgreementFileKey;
        var key = $"privacy/agreements/{Guid.NewGuid():N}{new ProofFile([], type).Extension}";
        await files.SaveAsync(key, new MemoryStream(content), ct);
        try
        {
            p.AgreementFileKey = key;
            p.AgreementContentType = type;
            Changed(p);
            await EndRecognitionReleasesAsync(p, ct);
            await SaveAsync(p, ct);
        }
        catch
        {
            await DeleteFileAsync(key);
            throw;
        }
        await DeleteFileAsync(old);
        return await DtoAsync(p, ct);
    }

    public async Task<(Stream Content, string ContentType, string FileName)?> FileAsync(Guid id, CancellationToken ct = default)
    {
        var p = await db.Processors.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p?.AgreementFileKey is not { } key || await files.OpenAsync(key, ct) is not { } stream) return null;
        return (stream, p.AgreementContentType ?? "application/octet-stream", "Vertrag" + Path.GetExtension(key));
    }

    private void Changed(Processor p) => Changed(p, clock, actor);

    /// <summary>Every change of an entry withdraws its release.</summary>
    internal static void Changed(Processor p, TimeProvider clock, ICurrentActor actor)
    {
        p.ReleasedAt = null;
        p.ReleasedBy = null;
        // Postgres stores microseconds; the value is compared after a round trip.
        var now = clock.GetUtcNow();
        p.UpdatedAt = now.AddTicks(-(now.Ticks % 10));
        p.UpdatedBy = actor.Name;
    }

    private async Task DeleteFileAsync(string? key)
    {
        if (key is null) return;
        try
        {
            await files.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogError(ex, "Agreement file {Key} could not be deleted; please remove it by hand", key);
        }
    }

    private async Task<ProcessorDto> DtoAsync(Processor p, CancellationToken ct) =>
        new(p.Id, p.Name, p.Kind, p.ServiceKey, p.Purpose, p.DataCategories, p.Place, p.ThirdCountry, p.Safeguards, p.AgreementDate, p.AgreementUrl,
            p.AgreementFileKey is not null, p.ActivityIds, p.EndedOn, p.ReleasedAt, p.ReleasedBy,
            p.ServiceKey is null ? ProcessorRules.Missing(p, ClubTime.Today(clock)) : await gate.MissingAsync(p, ct), p.UpdatedAt);

    private async Task<Processor> FindAsync(Guid id, CancellationToken ct) =>
        await db.Processors.FindAsync([id], ct) ?? throw new DomainException("Eintrag nicht gefunden.");
}
