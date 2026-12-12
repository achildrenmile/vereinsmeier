using MimeKit;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

public sealed record PrivacySettingsInput(string? ControllerDetails, string? ContactName, string? ContactEmail, string? ContactPhone, int RequestRetentionMonths, int? ReviewReminderMonths = null);

/// <summary>Reads and stores the contact person and the other data protection settings.</summary>
public sealed class PrivacySettingsService(VereinsDb db, PraesidiumMail mail, ICurrentActor actor, TimeProvider clock)
{
    /// <summary>The stored row, or the defaults while nothing was saved.</summary>
    public static async Task<PrivacySettings> LoadAsync(VereinsDb db, CancellationToken ct = default) =>
        await db.PrivacySettings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == PrivacySettings.SingletonId, ct) ?? new PrivacySettings();

    public Task<PrivacySettings> GetAsync(CancellationToken ct = default) => LoadAsync(db, ct);

    public async Task<PrivacySettings> SaveAsync(PrivacySettingsInput input, CancellationToken ct = default)
    {
        var name = Input.Optional(input.ContactName, "Name", 200);
        var email = Input.Email(input.ContactEmail);
        if (name is null != email is null) throw new DomainException("Die Kontaktperson braucht Name und E-Mail-Adresse.");
        if (input.RequestRetentionMonths is < 1 or > 120) throw new DomainException("Die Aufbewahrung beantworteter Anfragen muss zwischen 1 und 120 Monaten liegen.");
        if (input.ReviewReminderMonths is < 1 or > 12) throw new DomainException("Die Erinnerung an die Jahresprüfung muss zwischen 1 und 12 Monaten liegen.");
        var row = await db.PrivacySettings.SingleOrDefaultAsync(s => s.Id == PrivacySettings.SingletonId, ct);
        if (row is null) db.PrivacySettings.Add(row = new PrivacySettings());
        row.ControllerDetails = Input.Optional(input.ControllerDetails, "Angaben zum Verein", 1000) ?? "";
        row.ContactName = name;
        row.ContactEmail = email;
        row.ContactPhone = name is null ? null : Input.Optional(input.ContactPhone, "Telefon", 40);
        row.RequestRetentionMonths = input.RequestRetentionMonths;
        // Not sent (an older page): the stored value stays.
        if (input.ReviewReminderMonths is { } reminder) row.ReviewReminderMonths = reminder;
        row.UpdatedAt = clock.GetUtcNow();
        row.UpdatedBy = actor.Name;
        await db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>The contact person; without one Präsident and Vizepräsidenten, else everyone with a Präsidium function.</summary>
    public async Task<List<string>> RecipientsAsync(CancellationToken ct = default)
    {
        if (mail.Valid([(await GetAsync(ct)).ContactEmail]) is { Count: > 0 } contact) return contact;
        var deciders = await mail.DecidersAsync(ct);
        return deciders.Count > 0 ? deciders : await mail.AllAsync(ct);
    }
}

/// <summary>Cleans and checks text input; errors are in German.</summary>
internal static class Input
{
    public const int Long = 5000;

    public static string? Optional(string? value, string label, int max = Long)
    {
        var v = value?.ReplaceLineEndings("\n").Trim();
        if (string.IsNullOrEmpty(v)) return null;
        return v.Length <= max ? v : throw new DomainException($"{label}: höchstens {max} Zeichen.");
    }

    public static string Required(string? value, string label, int max = Long) =>
        Optional(value, label, max) ?? throw new DomainException($"{label} fehlt.");

    public static string? Email(string? value)
    {
        if (Optional(value, "E-Mail-Adresse", 254)?.ToLowerInvariant() is not { } v) return null;
        return MailboxAddress.TryParse(v, out var parsed) && parsed.Address == v && v.IndexOf('@') > 0 && !v.EndsWith('@')
            ? v : throw new DomainException("Die E-Mail-Adresse ist ungültig.");
    }

    public static string? WebLink(string? value, string label)
    {
        if (Optional(value, label, 1000) is not { } v) return null;
        return Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
            ? v : throw new DomainException($"{label} muss mit http:// oder https:// beginnen.");
    }
}
