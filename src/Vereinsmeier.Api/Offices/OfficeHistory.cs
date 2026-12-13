using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Offices;

public sealed record OfficeFieldChange(string Field, string? From, string? To);

/// <param name="What">What was done, in German.</param>
public sealed record OfficeChangeDto(DateTimeOffset At, string By, Guid TermId, string Name, string Function, string What, List<OfficeFieldChange> Fields);

/// <summary>
/// What people did to the terms, read from the audit log: everything is allowed, so everything is visible, also deleted entries.
/// Names come from the member record, so an anonymised person has none here either.
/// </summary>
public static class OfficeHistory
{
    private const int Limit = 200;

    private static readonly Dictionary<string, string> Labels = new()
    {
        [nameof(OfficeTerm.Function)] = "Funktion", [nameof(OfficeTerm.Appointment)] = "Bestellung", [nameof(OfficeTerm.AppointedOn)] = "Bestellt am",
        [nameof(OfficeTerm.ResolutionId)] = "Beschluss", [nameof(OfficeTerm.RecordedLater)] = "Nachgetragen", [nameof(OfficeTerm.StartsOn)] = "Beginn",
        [nameof(OfficeTerm.PlannedEnd)] = "Geplantes Ende", [nameof(OfficeTerm.ConfirmedOn)] = "Bestätigt am", [nameof(OfficeTerm.ConfirmationResolutionId)] = "Beschluss der Bestätigung",
        [nameof(OfficeTerm.ResignationReceivedOn)] = "Rücktritt eingelangt", [nameof(OfficeTerm.EndedOn)] = "Ende", [nameof(OfficeTerm.EndReason)] = "Grund des Endes",
        [nameof(OfficeTerm.EndResolutionId)] = "Beschluss über das Ende", [nameof(OfficeTerm.EndNote)] = "Anmerkung", [nameof(OfficeTerm.EndedWhenRecorded)] = "Nur Vereinsgeschichte",
        [nameof(OfficeTerm.RoleGrantedAt)] = "Rolle vergeben", [nameof(OfficeTerm.RoleWithdrawnAt)] = "Rolle entzogen",
    };

    public static string Text(string? change) => change switch
    {
        OfficeChange.Confirmed => "Bestätigung eingetragen",
        OfficeChange.Resigned => "Rücktritt eingetragen",
        OfficeChange.Ended => "Ende eingetragen",
        OfficeChange.Replaced => "Durch Wiederwahl oder Nachfolge beendet",
        OfficeChange.ResignationUndone => "Rücktritt zurückgenommen",
        OfficeChange.EndUndone => "Ende zurückgenommen, die Funktion läuft wieder",
        OfficeChange.HistoryReopened => "Ende zurückgenommen: Aus einem Eintrag der Vereinsgeschichte wurde eine laufende Funktion",
        OfficeChange.RoleGranted => "Rolle im Zugang als vergeben eingetragen",
        OfficeChange.RoleWithdrawn => "Rolle im Zugang als entzogen eingetragen",
        _ => "Geändert",
    };

    /// <summary>Newest first. Entries in which only the app noted a sent reminder are left out.</summary>
    public static async Task<List<OfficeChangeDto>> ReadAsync(VereinsDb db, CancellationToken ct = default)
    {
        var entries = await db.AuditEntries.AsNoTracking().Where(a => a.Entity == nameof(OfficeTerm)).OrderBy(a => a.Id).ToListAsync(ct);
        var people = new Dictionary<Guid, (Guid Member, string Function)>();
        var found = new List<(AuditEntry Entry, string What, List<(string Field, string? From, string? To)> Fields)>();
        foreach (var e in entries)
        {
            using var doc = JsonDocument.Parse(e.Changes);
            var changes = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (From: p.Value[0].Clone(), To: p.Value[1].Clone()));
            // The first entry of a term holds all of its values.
            if (e.Action == nameof(EntityState.Added)) people[e.EntityId] = (changes[nameof(OfficeTerm.MemberId)].To.GetGuid(), changes[nameof(OfficeTerm.Function)].To.GetString()!);
            var what = e.Action switch
            {
                nameof(EntityState.Added) => "Erfasst",
                nameof(EntityState.Deleted) => "Fehleintrag gelöscht",
                AuditRedaction.Action => "Anonymisiert",
                _ when changes.TryGetValue(nameof(OfficeTerm.LastChange), out var c) => Text(c.To.GetString()),
                // The same kind twice in a row, such as a role noted again: only the time differs.
                _ => changes.ContainsKey(nameof(OfficeTerm.ChangedAt)) ? found.LastOrDefault(f => f.Entry.EntityId == e.EntityId).What ?? Text(null) : null,
            };
            if (what is null) continue;
            found.Add((e, what, changes.Where(c => Labels.ContainsKey(c.Key)).Select(c => (c.Key, Value(c.Key, c.Value.From), Value(c.Key, c.Value.To))).Where(c => c.Item2 != c.Item3).ToList()));
        }
        found.Reverse();
        var shown = found.Take(Limit).ToList();

        var ids = shown.Select(f => people.GetValueOrDefault(f.Entry.EntityId).Member).Distinct().ToList();
        var names = await db.Members.AsNoTracking().Where(m => ids.Contains(m.Id) && m.AnonymisedAt == null).ToDictionaryAsync(m => m.Id, m => m.FullName, ct);
        var resolutions = shown.SelectMany(f => f.Fields).Where(f => f.Field.EndsWith("ResolutionId", StringComparison.Ordinal)).SelectMany(f => new[] { f.From, f.To })
            .Where(v => v is not null).Select(v => Guid.Parse(v!)).Distinct().ToList();
        var labels = await db.Resolutions.AsNoTracking().Where(r => resolutions.Contains(r.Id)).ToDictionaryAsync(r => r.Id.ToString(), r => r.Label, ct);
        string? Shown(string? v) => v is null ? null : labels.GetValueOrDefault(v, v);
        return shown.Select(f =>
        {
            var (member, function) = people.GetValueOrDefault(f.Entry.EntityId, (Guid.Empty, ""));
            return new OfficeChangeDto(f.Entry.At, f.Entry.Actor, f.Entry.EntityId, names.GetValueOrDefault(member, RetentionService.AnonymisedName), function, f.What,
                f.Fields.Select(c => new OfficeFieldChange(Labels[c.Field], Shown(c.From), Shown(c.To))).ToList());
        }).ToList();
    }

    /// <summary>The audit log stores enums as numbers and dates in ISO format.</summary>
    private static string? Value(string field, JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.True => "ja",
        JsonValueKind.False => null,
        JsonValueKind.Number when field == nameof(OfficeTerm.Appointment) => (OfficeAppointment)v.GetInt32() == OfficeAppointment.Elected ? "Wahl" : "Kooptierung",
        JsonValueKind.Number when field == nameof(OfficeTerm.EndReason) => (OfficeEndReason)v.GetInt32() switch
        {
            OfficeEndReason.EndOfTerm => "Ende der Funktionsperiode", OfficeEndReason.Resignation => "Rücktritt", OfficeEndReason.Removal => "Enthebung", _ => "Tod",
        },
        JsonValueKind.String when v.GetString() == AuditRedaction.Placeholder => "(nicht im Protokoll gespeichert)",
        JsonValueKind.String when field.EndsWith("On", StringComparison.Ordinal) || field == nameof(OfficeTerm.PlannedEnd) => DateOnly.TryParse(v.GetString(), out var d) ? ClubTime.Text(d) : v.GetString(),
        JsonValueKind.String when field.EndsWith("At", StringComparison.Ordinal) => v.TryGetDateTimeOffset(out var t) ? ClubTime.Text(t) : v.GetString(),
        _ => v.ToString(),
    };
}
