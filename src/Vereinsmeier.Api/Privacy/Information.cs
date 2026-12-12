using System.Text;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

/// <summary>Public, without login: nothing internal such as the resolution or who published it.</summary>
public sealed record InformationDto(int Number, string Text, DateOnly PublishedOn);

/// <param name="Declarations">Members and applicants who declared to have read this version.</param>
public sealed record InformationListItem(int Number, string Text, DateOnly PublishedOn, string PublishedBy, string? ResolutionLabel, int Declarations);

public sealed record PublishInput(string? Text, Guid? ResolutionId);

/// <summary>Published versions of the privacy information (UC-P-05, Art. 13 GDPR). A new version never touches earlier declarations.</summary>
public sealed class PrivacyInformationService(VereinsDb db, ProcessingRecord record, TimeProvider clock)
{
    /// <summary>Path of the public page in the web app.</summary>
    public const string Path = "/datenschutzinformation";

    public static Task<int?> CurrentNumberAsync(VereinsDb db, CancellationToken ct = default) => db.PrivacyInformation.MaxAsync(i => (int?)i.Number, ct);

    public async Task<InformationDto?> GetAsync(int? number, CancellationToken ct = default) =>
        await db.PrivacyInformation.AsNoTracking().Where(i => number == null || i.Number == number).OrderByDescending(i => i.Number)
            .Select(i => new InformationDto(i.Number, i.Text, i.PublishedOn)).FirstOrDefaultAsync(ct);

    public async Task<List<InformationListItem>> ListAsync(CancellationToken ct = default) =>
        await db.PrivacyInformation.AsNoTracking().OrderByDescending(i => i.Number)
            .Select(i => new InformationListItem(i.Number, i.Text, i.PublishedOn, i.PublishedBy, i.ResolutionLabel,
                db.Declarations.Count(d => d.PrivacyInformationNumber == i.Number))).ToListAsync(ct);

    public async Task<InformationDto> PublishAsync(PublishInput input, string approver, CancellationToken ct = default)
    {
        var text = Input.Required(input.Text, "Der Text der Datenschutzinformation", 50_000);
        if (text.Contains(ProcessingTemplates.Todo, StringComparison.OrdinalIgnoreCase)) throw new DomainException("Bitte ergänze zuerst alle Stellen mit „[bitte ergänzen …]“.");
        var last = await db.PrivacyInformation.AsNoTracking().OrderByDescending(i => i.Number).FirstOrDefaultAsync(ct);
        if (last?.Text == text) throw new DomainException($"Der Text ist gleich wie in Version {last.Number}.");
        var i = new PrivacyInformation
        {
            Number = (last?.Number ?? 0) + 1, Text = text, PublishedOn = ViennaTime.Today(clock), PublishedAt = clock.GetUtcNow(), PublishedBy = approver,
            ResolutionId = input.ResolutionId, ResolutionLabel = await ProcessingRecord.ResolutionLabelAsync(db, input.ResolutionId, ct),
        };
        db.PrivacyInformation.Add(i);
        await ProcessingRecord.SaveVersionAsync(db, ct);
        return new(i.Number, i.Text, i.PublishedOn);
    }

    /// <summary>A text built from the current record, to be checked and edited by a person.</summary>
    public async Task<string> DraftAsync(CancellationToken ct = default)
    {
        static string Or(string? v, string what) => string.IsNullOrWhiteSpace(v) ? $"{ProcessingTemplates.Todo}: {what}]" : v;
        var s = await record.CurrentAsync(ct);
        var t = new StringBuilder("Datenschutzinformation\n\n");
        t.Append("Verantwortlich\n").Append(s.Controller).Append('\n').Append(Or(s.ControllerDetails, "Anschrift und Kontakt des Vereins")).Append("\n\n");
        t.Append("Kontakt für Datenschutz\n").Append(Or(s.ContactEmail, "Kontaktadresse für Datenschutz")).Append("\n\n");
        if (s.Entries.Count == 0) t.Append(Or(null, "Zwecke, Rechtsgrundlagen, Empfänger und Speicherdauer aus dem Verarbeitungsverzeichnis")).Append("\n\n");
        foreach (var e in s.Entries)
        {
            t.Append(e.Title).Append('\n');
            t.Append("Zweck: ").Append(e.Purpose).Append('\n');
            t.Append("Daten: ").Append(e.DataCategories).Append('\n');
            t.Append("Rechtsgrundlage: ").Append(e.LegalBasis).Append('\n');
            t.Append("Empfänger: ").Append(e.Recipients);
            foreach (var p in e.Processors) t.Append("; ").Append(p.Name).Append(p.Place == "" ? "" : $" ({p.Place})");
            t.Append("\nDrittländer: ").Append(e.ThirdCountries).Append('\n');
            t.Append("Speicherdauer: ").Append(e.ErasurePeriods.Replace("\n", " ")).Append("\n\n");
        }
        t.Append("Deine Rechte\nDu hast das Recht auf Auskunft, Berichtigung, Löschung, Einschränkung der Verarbeitung, Datenübertragbarkeit und Widerspruch. "
            + "Eine Einwilligung kannst du jederzeit widerrufen; was bis dahin geschehen ist, bleibt rechtmäßig. "
            + "Schreib dafür an die Kontaktadresse oben. Mitglieder sehen ihre Daten und Einwilligungen auch unter „Mein Bereich“.\n\n");
        t.Append("Beschwerde\nDu kannst dich bei der Österreichischen Datenschutzbehörde beschweren (dsb.gv.at).\n\n");
        t.Append("Pflichtangaben und automatisierte Entscheidungen\nOhne die Pflichtangaben im Antrag können wir dich nicht aufnehmen. Automatisierte Entscheidungen gibt es nicht.");
        return t.ToString();
    }
}

/// <summary>Keeps every version of the declaration texts, so one version label never stands for two texts.</summary>
public static class ConsentTexts
{
    /// <summary>
    /// Adds the texts in use and the new ones to the history; the caller saves. Returns an error if the label of
    /// <paramref name="after"/> was already used for other texts.
    /// </summary>
    public static async Task<string?> RecordAsync(VereinsDb db, ApplicationOptions before, ApplicationOptions after, DateTimeOffset now, string actor, CancellationToken ct)
    {
        var known = await db.ConsentTextVersions.AsNoTracking().Where(v => v.Version == before.TextVersion || v.Version == after.TextVersion).ToListAsync(ct);
        var used = known.SingleOrDefault(v => v.Version == after.TextVersion);
        var differs = (used is not null && (used.StatutesText, used.PrivacyText, used.PhotoText) != (after.StatutesText, after.PrivacyText, after.PhotoText))
            || await db.Declarations.AnyAsync(d => d.TextVersion == after.TextVersion
                && ((d.Kind == DeclarationKind.Statutes && d.Text != after.StatutesText) || (d.Kind == DeclarationKind.Privacy && d.Text != after.PrivacyText)
                    || (d.Kind == DeclarationKind.Photo && d.Text != after.PhotoText)), ct);
        if (differs && before.TextVersion != after.TextVersion)
            return $"Die Textversion „{after.TextVersion}“ wurde schon für andere Erklärungstexte verwendet. Bitte vergib eine neue.";
        foreach (var o in new[] { before, after }.DistinctBy(o => o.TextVersion))
            if (known.All(v => v.Version != o.TextVersion) && !string.IsNullOrWhiteSpace(o.TextVersion))
                db.ConsentTextVersions.Add(new ConsentTextVersion
                {
                    Version = o.TextVersion, StatutesText = o.StatutesText, PrivacyText = o.PrivacyText, PhotoText = o.PhotoText, RecordedAt = now, RecordedBy = actor,
                });
        return null;
    }
}

public enum PhotoConsentState { None, Given, Withdrawn }

public sealed record PhotoConsentDto(Guid MemberId, PhotoConsentState State, DateTimeOffset Since);

/// <summary>Current photo consent per member for the member list; members without an entry never gave one.</summary>
public static class PhotoConsents
{
    public static async Task<List<PhotoConsentDto>> ListAsync(VereinsDb db, CancellationToken ct = default) =>
        (await db.Declarations.AsNoTracking().Where(d => d.Kind == DeclarationKind.Photo && d.MemberId != null).ToListAsync(ct))
        .GroupBy(d => d.MemberId!.Value)
        // The latest declaration counts; a withdrawal wins over one given at the same time.
        .Select(g => g.OrderByDescending(d => d.GivenAt).ThenByDescending(d => d.RevokedAt).First())
        .Select(d => new PhotoConsentDto(d.MemberId!.Value, d.RevokedAt is null ? PhotoConsentState.Given : PhotoConsentState.Withdrawn, d.RevokedAt ?? d.GivenAt)).ToList();
}
