using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

/// <param name="KnownAt">Wall clock time in Austria, e.g. "2026-12-11T18:00".</param>
public sealed record BreachInput(string? Title, string? Description, DateTime KnownAt, string? OccurredText, string? DataCategories, string? PersonCategories,
    int? PersonCount, int? RecordCount, string? Consequences, string? Measures);

public sealed record RiskInput(BreachRisk Risk, string? Reason);

/// <param name="ReportedAt">Wall clock time in Austria; null: not reported.</param>
public sealed record ReportDecisionInput(DateTime? ReportedAt, string? Reference, string? LateReason, string? NoReportReason);

public sealed record PersonsInput(DateOnly? InformedOn, string? NotInformedReason);

/// <param name="Open">What is still to be done, in German.</param>
/// <param name="CountdownRunning">Neither reported nor decided against a report.</param>
public sealed record BreachDto(Guid Id, int Number, string Title, string Description, DateTimeOffset KnownAt, string KnownAtLocal, DateTimeOffset DueAt, string DueAtText,
    bool CountdownRunning, bool Overdue, string OccurredText, string DataCategories, string PersonCategories, int? PersonCount, int? RecordCount,
    string Consequences, string Measures, BreachRisk Risk, string RiskReason, string? AssessedBy, DateTimeOffset? AssessedAt, DateTimeOffset? ReportedAt,
    string? ReportReference, string? LateReason, string? NoReportReason, DateOnly? PersonsInformedOn, string? PersonsNotInformedReason,
    DateTimeOffset CreatedAt, string CreatedBy, DateTimeOffset? ClosedAt, string? ClosedBy, List<string> Open);

public sealed record BreachChangeDto(DateTimeOffset At, string Actor, string Action, JsonElement Changes);

/// <summary>
/// Breach register (UC-P-04). Entries are never deleted; each change is in the audit log with old and new value.
/// The app prepares the text for the authority and never sends it.
/// </summary>
public sealed class BreachService(VereinsDb db, IOptionsSnapshot<ClubOptions> club, ICurrentActor actor, TimeProvider clock)
{
    public async Task<List<BreachDto>> ListAsync(CancellationToken ct = default) =>
        (await db.DataBreaches.AsNoTracking().OrderByDescending(b => b.Number).ToListAsync(ct)).Select(Dto).ToList();

    public async Task<BreachDto> AddAsync(BreachInput input, CancellationToken ct = default)
    {
        var b = new DataBreach { CreatedAt = clock.GetUtcNow(), CreatedBy = actor.Name };
        Apply(b, input);
        // The lock keeps two entries made at the same time from getting the same number.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(7300804)", ct);
        b.Number = (await db.DataBreaches.MaxAsync(x => (int?)x.Number, ct) ?? 0) + 1;
        db.DataBreaches.Add(b);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(b);
    }

    public Task<BreachDto> UpdateAsync(Guid id, BreachInput input, CancellationToken ct = default) => ChangeAsync(id, b =>
    {
        Apply(b, input);
        // A corrected time can turn a report in time into a late one.
        if (b.ReportedAt is { } at && at < b.KnownAt) throw new DomainException("Die Meldung kann nicht vor dem Bekanntwerden liegen.");
        if (b.ReportedAt > PrivacyDeadlines.BreachDue(b.KnownAt) && b.LateReason is null)
            throw new DomainException("Mit diesem Zeitpunkt war die Meldung verspätet. Trag bei der Meldung zuerst die Begründung ein.");
    }, ct);

    public Task<BreachDto> AssessAsync(Guid id, RiskInput input, CancellationToken ct = default) => ChangeAsync(id, b =>
    {
        if (input.Risk == BreachRisk.NotAssessed || !Enum.IsDefined(input.Risk)) throw new DomainException("Bitte wähle eine Risikobewertung.");
        // A higher risk needs a new decision on the report; the old reason stays in the audit log.
        // The same goes for a reason not to inform the persons.
        if (input.Risk > b.Risk && b.Risk != BreachRisk.NotAssessed) (b.NoReportReason, b.PersonsNotInformedReason) = (null, null);
        b.Risk = input.Risk;
        b.RiskReason = Input.Required(input.Reason, "Die Begründung der Risikobewertung");
        b.AssessedBy = actor.Name;
        b.AssessedAt = clock.GetUtcNow();
    }, ct);

    /// <summary>Records that a person reported the breach to the authority, or the decision not to report it.</summary>
    public Task<BreachDto> DecideReportAsync(Guid id, ReportDecisionInput input, CancellationToken ct = default) => ChangeAsync(id, b =>
    {
        if (input.ReportedAt is { } local)
        {
            var at = ClubTime.FromLocal(local);
            if (at > clock.GetUtcNow()) throw new DomainException("Der Zeitpunkt der Meldung liegt in der Zukunft.");
            if (at < b.KnownAt) throw new DomainException("Die Meldung kann nicht vor dem Bekanntwerden liegen.");
            var late = Input.Optional(input.LateReason, "Begründung der Verspätung");
            if (at > PrivacyDeadlines.BreachDue(b.KnownAt) && late is null)
                throw new DomainException("Die Meldung erfolgte nach Ablauf der 72 Stunden. Bitte begründe die Verspätung (Art. 33 Abs. 1 DSGVO).");
            b.ReportedAt = at;
            b.ReportReference = Input.Optional(input.Reference, "Geschäftszahl", 200);
            b.LateReason = late;
            b.NoReportReason = null;
            return;
        }
        if (b.Risk == BreachRisk.NotAssessed) throw new DomainException("Bitte bewerte zuerst das Risiko.");
        if (b.Risk == BreachRisk.High) throw new DomainException("Bei einem hohen Risiko ist die Meldung an die Datenschutzbehörde nötig (Art. 33 DSGVO).");
        b.NoReportReason = Input.Optional(input.NoReportReason, "Begründung") ?? throw new DomainException("Ohne Meldung ist eine Begründung nötig.");
        b.ReportedAt = null;
        b.ReportReference = null;
        b.LateReason = null;
    }, ct);

    public Task<BreachDto> PersonsAsync(Guid id, PersonsInput input, CancellationToken ct = default) => ChangeAsync(id, b =>
    {
        if (input.InformedOn > ClubTime.Today(clock)) throw new DomainException("Das Datum liegt in der Zukunft.");
        var reason = Input.Optional(input.NotInformedReason, "Begründung");
        if (input.InformedOn is null && reason is null) throw new DomainException("Bitte gib das Datum der Information an oder begründe, warum die Personen nicht informiert wurden.");
        b.PersonsInformedOn = input.InformedOn;
        b.PersonsNotInformedReason = input.InformedOn is null ? reason : null;
    }, ct);

    public Task<BreachDto> CloseAsync(Guid id, CancellationToken ct = default) => ChangeAsync(id, b =>
    {
        if (b.ClosedAt is not null) throw new DomainException("Der Vorfall ist schon abgeschlossen.");
        if (OpenItems(b) is { Count: > 0 } open) throw new DomainException("Der Vorfall kann noch nicht abgeschlossen werden: " + string.Join(" ", open));
        b.ClosedAt = clock.GetUtcNow();
        b.ClosedBy = actor.Name;
    }, ct);

    /// <summary>The details Art. 33(3) GDPR asks for, to be copied by a person. Missing items are marked.</summary>
    public async Task<string> NotificationTextAsync(Guid id, CancellationToken ct = default)
    {
        var b = await db.DataBreaches.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new DomainException("Vorfall nicht gefunden.");
        var s = await PrivacySettingsService.LoadAsync(db, ct);
        static string Or(string? v) => string.IsNullOrWhiteSpace(v) ? "[noch offen]" : v;
        var now = clock.GetUtcNow();
        var due = PrivacyDeadlines.BreachDue(b.KnownAt);
        var t = new StringBuilder();
        void Part(string title, string text) => t.Append(title).Append('\n').Append(text).Append("\n\n");
        t.Append("Meldung einer Verletzung des Schutzes personenbezogener Daten (Art. 33 DSGVO)\nAn die Österreichische Datenschutzbehörde\n\n");
        Part("Verantwortlicher", $"{club.Value.Name}\n{Or(s.ControllerDetails)}");
        Part("Kontaktperson für weitere Informationen", string.Join("\n", new[] { Or(s.ContactName), Or(s.ContactEmail), s.ContactPhone }.Where(x => x is not null)));
        Part("Bekannt geworden am", ClubTime.Text(b.KnownAt));
        Part("Zeitpunkt oder Zeitraum des Vorfalls", Or(b.OccurredText));
        Part("Art der Verletzung", Or(b.Description));
        Part("Betroffene Datenkategorien", $"{Or(b.DataCategories)}\nUngefähre Zahl der Datensätze: {b.RecordCount?.ToString(System.Globalization.CultureInfo.GetCultureInfo("de-AT")) ?? "[noch offen]"}");
        Part("Betroffene Personengruppen", $"{Or(b.PersonCategories)}\nUngefähre Zahl der Personen: {b.PersonCount?.ToString(System.Globalization.CultureInfo.GetCultureInfo("de-AT")) ?? "[noch offen]"}");
        Part("Wahrscheinliche Folgen", Or(b.Consequences));
        Part("Ergriffene und vorgeschlagene Maßnahmen", Or(b.Measures));
        Part("Risikobewertung", b.Risk == BreachRisk.NotAssessed ? "[noch offen]" : $"{RiskText(b.Risk)}\n{b.RiskReason}");
        Part("Information der betroffenen Personen", b.PersonsInformedOn is { } on ? $"Informiert am {ClubTime.Text(on)}" : b.PersonsNotInformedReason ?? "[noch offen]");
        if ((b.ReportedAt ?? now) > due) Part("Begründung der Verspätung", Or(b.LateReason));
        t.Append("Offene Angaben reichen wir ohne unangemessene weitere Verzögerung nach (Art. 33 Abs. 4 DSGVO).");
        return t.ToString();
    }

    public async Task<List<BreachChangeDto>> HistoryAsync(Guid id, CancellationToken ct = default) =>
        (await db.AuditEntries.AsNoTracking().Where(a => a.Entity == nameof(DataBreach) && a.EntityId == id).OrderBy(a => a.Id).ToListAsync(ct))
        .Select(a => new BreachChangeDto(a.At, a.Actor, a.Action, JsonSerializer.Deserialize<JsonElement>(a.Changes))).ToList();

    public static string RiskText(BreachRisk r) => r switch
    {
        BreachRisk.Unlikely => "Voraussichtlich kein Risiko für die betroffenen Personen",
        BreachRisk.Likely => "Risiko für die betroffenen Personen",
        BreachRisk.High => "Hohes Risiko für die betroffenen Personen",
        _ => "Noch nicht bewertet",
    };

    private static List<string> OpenItems(DataBreach b)
    {
        var open = new List<string>();
        if (b.Risk == BreachRisk.NotAssessed) open.Add("Risiko bewerten.");
        if (b.ReportedAt is null && b.NoReportReason is null)
            open.Add(b.Risk is BreachRisk.Likely or BreachRisk.High ? "An die Datenschutzbehörde melden." : "Über die Meldung entscheiden.");
        if (b.Risk == BreachRisk.High && b.PersonsInformedOn is null && b.PersonsNotInformedReason is null) open.Add("Betroffene Personen informieren.");
        if (b.DataCategories == "" || b.PersonCategories == "") open.Add("Betroffene Daten und Personen angeben.");
        if (b.Consequences == "") open.Add("Folgen beschreiben.");
        if (b.Measures == "") open.Add("Maßnahmen beschreiben.");
        return open;
    }

    private BreachDto Dto(DataBreach b)
    {
        var due = PrivacyDeadlines.BreachDue(b.KnownAt);
        var running = b.ReportedAt is null && b.NoReportReason is null;
        return new(b.Id, b.Number, b.Title, b.Description, b.KnownAt, ClubTime.Local(b.KnownAt).ToString("yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            due, ClubTime.Text(due), running, running && clock.GetUtcNow() > due, b.OccurredText, b.DataCategories, b.PersonCategories, b.PersonCount, b.RecordCount,
            b.Consequences, b.Measures, b.Risk, b.RiskReason, b.AssessedBy, b.AssessedAt, b.ReportedAt, b.ReportReference, b.LateReason, b.NoReportReason,
            b.PersonsInformedOn, b.PersonsNotInformedReason, b.CreatedAt, b.CreatedBy, b.ClosedAt, b.ClosedBy, OpenItems(b));
    }

    private void Apply(DataBreach b, BreachInput i)
    {
        var known = ClubTime.FromLocal(i.KnownAt);
        if (known > clock.GetUtcNow()) throw new DomainException("Der Zeitpunkt des Bekanntwerdens liegt in der Zukunft.");
        if (known < clock.GetUtcNow().AddYears(-10)) throw new DomainException("Bitte gib an, wann der Vorfall bekannt wurde.");
        if (i.PersonCount < 0 || i.RecordCount < 0) throw new DomainException("Die Anzahl darf nicht negativ sein.");
        b.KnownAt = known;
        b.Title = Input.Required(i.Title, "Bezeichnung", 200);
        b.Description = Input.Required(i.Description, "Beschreibung");
        b.OccurredText = Input.Optional(i.OccurredText, "Zeitpunkt des Vorfalls", 500) ?? "";
        b.DataCategories = Input.Optional(i.DataCategories, "Betroffene Daten") ?? "";
        b.PersonCategories = Input.Optional(i.PersonCategories, "Betroffene Personen") ?? "";
        b.PersonCount = i.PersonCount;
        b.RecordCount = i.RecordCount;
        b.Consequences = Input.Optional(i.Consequences, "Folgen") ?? "";
        b.Measures = Input.Optional(i.Measures, "Maßnahmen") ?? "";
    }

    private async Task<BreachDto> ChangeAsync(Guid id, Action<DataBreach> change, CancellationToken ct)
    {
        var b = await db.DataBreaches.FindAsync([id], ct) ?? throw new DomainException("Vorfall nicht gefunden.");
        change(b);
        // A correction can leave something open again.
        if (b.ClosedAt is not null && OpenItems(b).Count > 0) (b.ClosedAt, b.ClosedBy) = (null, null);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The decision may rest on a risk somebody else has just changed.
            throw new DomainException("Der Vorfall wurde inzwischen geändert. Bitte lade die Seite neu und prüfe ihn noch einmal.");
        }
        return Dto(b);
    }
}
