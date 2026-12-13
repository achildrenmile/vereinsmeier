using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Applications;

/// <param name="Blocks">While this is not done, the online application cannot be opened; otherwise it is only a warning.</param>
/// <param name="Link">Page of the web app where it is done; null: on the settings page itself.</param>
public sealed record OpeningCheck(string Key, string Text, bool Done, bool Blocks, string? Link);

/// <summary>
/// What has to be ready before the club opens the online application (UC-M-01). Checked only when somebody opens it: a form
/// that is already open stays open, closing is always possible, and the settings page shows what is missing either way.
/// </summary>
public static class OpeningChecks
{
    public const string Information = "information", Record = "record", Framework = "framework", TestMail = "test-mail";

    /// <summary>Kind of the mail that the Präsidium sends itself to try the delivery.</summary>
    public const string TestMailKind = "mail-test";

    public static async Task<List<OpeningCheck>> ListAsync(VereinsDb db, ApplicationOptions options, CancellationToken ct = default) =>
    [
        new(Information, "Die Datenschutzinformation ist veröffentlicht.", await PrivacyInformationService.CurrentNumberAsync(db, ct) is not null, true, "/datenschutz/information"),
        new(Record, "Das Verarbeitungsverzeichnis ist freigegeben und enthält die Aufnahme von Mitgliedern.", await RecordApprovedAsync(db, ct), true, "/datenschutz/verzeichnis"),
        new(Framework, "Der Rahmenbeschluss, der die Aufnahme delegiert, ist eingetragen.", !string.IsNullOrWhiteSpace(options.FrameworkResolution), false, null),
        new(TestMail, "Eine Test-E-Mail wurde erfolgreich verschickt.", await db.OutboxMails.AnyAsync(m => m.Kind == TestMailKind && m.Status == OutboxStatus.Sent, ct), false, null),
    ];

    /// <summary>The latest approved version has the entry about applications, under its title of today or the one of the template.</summary>
    private static async Task<bool> RecordApprovedAsync(VereinsDb db, CancellationToken ct)
    {
        if (await db.RecordVersions.AsNoTracking().OrderByDescending(v => v.Number).Select(v => v.Content).FirstOrDefaultAsync(ct) is not { } content) return false;
        var titles = await db.ProcessingActivities.AsNoTracking().Where(a => a.TemplateKey == ProcessingTemplates.Applications).Select(a => a.Title).ToListAsync(ct);
        titles.Add(ProcessingTemplates.All.Single(t => t.Key == ProcessingTemplates.Applications).Title);
        using var doc = JsonDocument.Parse(content);
        return doc.RootElement.TryGetProperty("entries", out var entries)
            && entries.EnumerateArray().Any(e => e.TryGetProperty("title", out var t) && titles.Contains(t.GetString() ?? ""));
    }
}
