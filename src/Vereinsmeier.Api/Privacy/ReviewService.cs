using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

public sealed record ReviewItemDto(string Key, string Title, string Question, string? Link, bool Done, string? Note, DateTimeOffset? DoneAt, string? DoneBy, List<ReviewFact> Facts);

public sealed record AssessmentDto(Guid Id, string Kind, string Label, string? Subject, string? Decision, string Reason, DateTimeOffset UpdatedAt, string UpdatedBy);

public sealed record SuggestionDto(string Subject, string Reason, bool Assessed);

/// <param name="Open">What is missing before the review can be completed; empty for a completed review.</param>
public sealed record ReviewDto(Guid Id, int Number, DateTimeOffset StartedAt, string StartedBy, bool Completed, DateOnly? CompletedOn, string? CompletedBy, DateOnly? ValidUntil,
    List<ReviewItemDto> Items, DateOnly? BackupTestedOn, string? BackupNote, List<AssessmentDto> Assessments, List<SuggestionDto> Suggestions, List<string> Open, string? Summary);

public sealed record ReviewListItem(Guid Id, int Number, DateOnly StartedOn, bool Completed, DateOnly? CompletedOn, string? CompletedBy, DateOnly? ValidUntil);

public sealed record ReviewStatusDto(string State, DateOnly? LastCompletedOn, DateOnly? ValidUntil, Guid? DraftId, string Message, List<SecurityCheckDto> Security);

public sealed record ReviewItemInput(bool Done, string? Note);

public sealed record BackupTestInput(DateOnly? TestedOn, string? Note);

public sealed record AssessmentInput(ReviewTopic Kind, string? Subject, ReviewDecision? Decision, string? Reason);

public sealed record CompleteReviewInput(string? Summary);

/// <summary>The yearly review of data protection (UC-P-06): checklist with the facts the app knows, assessment with reasons, completion.</summary>
public sealed class PrivacyReviewService(VereinsDb db, ProcessingRecord record, ProcessorService processors, OfficeService offices, RetentionService retention, Handover.HandoverService handover,
    ICurrentActor actor, TimeProvider clock)
{
    private const long LockKey = 7300831;
    private DateOnly Today => ClubTime.Today(clock);

    /// <summary>Starting, completing and the reminder run one after the other.</summary>
    public static Task LockAsync(VereinsDb db, CancellationToken ct) => db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockKey})", ct);

    public static async Task<DateOnly?> LastCompletedOnAsync(VereinsDb db, CancellationToken ct = default) =>
        await db.PrivacyReviews.Where(r => r.CompletedAt != null).MaxAsync(r => r.CompletedOn, ct);

    public async Task<ReviewStatusDto> StatusAsync(CancellationToken ct = default)
    {
        var last = await LastCompletedOnAsync(db, ct);
        var draft = await db.PrivacyReviews.AsNoTracking().Where(r => r.CompletedAt == null).Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
        var state = ReviewRules.State(last, Today);
        var until = last is { } l ? ReviewRules.ValidUntil(l) : (DateOnly?)null;
        var message = state switch
        {
            ReviewState.Never => "Die Jahresprüfung des Datenschutzes wurde noch nie gemacht.",
            ReviewState.Due => $"Die letzte Jahresprüfung war am {ClubTime.Text(last!.Value)}. Sie ist seit {ClubTime.Text(until!.Value)} überfällig.",
            _ => $"Letzte Jahresprüfung am {ClubTime.Text(last!.Value)}, die nächste ist bis {ClubTime.Text(until!.Value)} zu machen.",
        };
        return new(state.ToString(), last, until, draft, message, await SecurityChecks.ListAsync(db, Today, ct));
    }

    public async Task<List<ReviewListItem>> ListAsync(CancellationToken ct = default) =>
        (await db.PrivacyReviews.AsNoTracking().OrderByDescending(r => r.Number).ToListAsync(ct))
        .Select(r => new ReviewListItem(r.Id, r.Number, ClubTime.Date(r.StartedAt), r.CompletedAt is not null, r.CompletedOn, r.CompletedBy, r.CompletedOn is { } c ? ReviewRules.ValidUntil(c) : null)).ToList();

    public async Task<ReviewDto?> GetAsync(Guid id, CancellationToken ct = default) =>
        await db.PrivacyReviews.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct) is { } review ? await DtoAsync(review, ct) : null;

    public async Task<ReviewDto> StartAsync(CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ct);
        if (await db.PrivacyReviews.Where(r => r.CompletedAt == null).Select(r => (int?)r.Number).FirstOrDefaultAsync(ct) is { } open)
            throw new DomainException($"Die Jahresprüfung Nr. {open} läuft schon. Bitte schließe sie ab oder verwirf sie.");
        var now = clock.GetUtcNow();
        var review = new PrivacyReview
        {
            Number = (await db.PrivacyReviews.MaxAsync(r => (int?)r.Number, ct) ?? 0) + 1,
            StartedAt = now, StartedBy = actor.Name,
        };
        review.Set(ReviewItems.All.Select(i => new ReviewItemState(i.Key, false, null, null, null)).ToList());
        // The two questions are always there; the decision stays empty until a person gives it.
        review.Set(new[] { ReviewTopic.DataProtectionOfficer, ReviewTopic.ImpactAssessment }
            .Select(k => new ReviewAssessment(Guid.NewGuid(), k, null, null, "", now, actor.Name)).ToList());
        db.PrivacyReviews.Add(review);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await DtoAsync(review, ct);
    }

    public async Task DiscardAsync(Guid id, CancellationToken ct = default)
    {
        var review = await DraftAsync(id, ct);
        db.PrivacyReviews.Remove(review);
        await SaveAsync(ct);
    }

    public async Task<ReviewDto> SetItemAsync(Guid id, string key, ReviewItemInput input, CancellationToken ct = default)
    {
        var review = await DraftAsync(id, ct);
        if (ReviewItems.Find(key) is null) throw new DomainException("Diesen Punkt gibt es nicht.");
        var note = Input.Optional(input.Note, "Notiz", 1000);
        if (key == ReviewItems.Backup && input.Done && (review.BackupTestedOn is null || string.IsNullOrWhiteSpace(review.BackupNote)))
            throw new DomainException("Bitte trage zuerst Datum und Notiz zum Test der Datenwiederherstellung ein.");
        if (key == ReviewItems.Security && input.Done)
        {
            var checks = await SecurityChecks.ListAsync(db, Today, ct);
            if (checks.Where(c => c.DoneOn is null).Select(c => c.Label).ToList() is { Count: > 0 } never)
                throw new DomainException($"Bitte trage zuerst das Datum ein: {string.Join(", ", never)}.");
            if (note is null && checks.Any(c => c.Overdue))
                throw new DomainException("Ein Datum ist älter als zwölf Monate. Bitte schreib in die Notiz, wann die Prüfung nachgeholt wird.");
        }
        var items = review.Items();
        var at = items.FindIndex(i => i.Key == key);
        var state = new ReviewItemState(key, input.Done, note, input.Done ? clock.GetUtcNow() : null, input.Done ? actor.Name : null);
        if (at < 0) items.Add(state);
        else items[at] = state;
        review.Set(items);
        await SaveAsync(ct);
        return await DtoAsync(review, ct);
    }

    public async Task<ReviewDto> SetBackupAsync(Guid id, BackupTestInput input, CancellationToken ct = default)
    {
        var review = await DraftAsync(id, ct);
        if (input.TestedOn is not { } on) throw new DomainException("Das Datum des Tests fehlt.");
        if (ReviewRules.BackupDateProblem(on, await LastCompletedOnAsync(db, ct), Today) is { } problem) throw new DomainException(problem);
        review.BackupTestedOn = on;
        review.BackupNote = Input.Required(input.Note, "Notiz zum Test", 1000);
        await SaveAsync(ct);
        return await DtoAsync(review, ct);
    }

    public async Task<ReviewDto> SetAssessmentAsync(Guid id, AssessmentInput input, CancellationToken ct = default)
    {
        var review = await DraftAsync(id, ct);
        var subject = input.Kind == ReviewTopic.NewProcessing ? Input.Required(input.Subject, "Bezeichnung der Verarbeitung", 120) : null;
        if (input.Decision is not null && !Enum.IsDefined(input.Decision.Value)) throw new DomainException("Unbekannte Entscheidung.");
        if (!Enum.IsDefined(input.Kind)) throw new DomainException("Unbekannte Einschätzung.");
        var reason = Input.Optional(input.Reason, "Begründung", 2000) ?? "";
        var list = review.AssessmentList();
        var at = list.FindIndex(a => a.Kind == input.Kind && string.Equals(a.Subject, subject, StringComparison.OrdinalIgnoreCase));
        var value = new ReviewAssessment(at < 0 ? Guid.NewGuid() : list[at].Id, input.Kind, subject, input.Decision, reason, clock.GetUtcNow(), actor.Name);
        if (at < 0) list.Add(value);
        else list[at] = value;
        review.Set(list);
        await SaveAsync(ct);
        return await DtoAsync(review, ct);
    }

    public async Task<ReviewDto> DeleteAssessmentAsync(Guid id, Guid assessmentId, CancellationToken ct = default)
    {
        var review = await DraftAsync(id, ct);
        var list = review.AssessmentList();
        if (list.FirstOrDefault(a => a.Id == assessmentId) is not { } a) throw new DomainException("Diese Einschätzung gibt es nicht.");
        if (a.Kind != ReviewTopic.NewProcessing) throw new DomainException("Diese Frage gehört immer zur Prüfung. Bitte entscheide sie und gib den Grund an.");
        list.Remove(a);
        review.Set(list);
        await SaveAsync(ct);
        return await DtoAsync(review, ct);
    }

    public async Task<ReviewDto> CompleteAsync(Guid id, CompleteReviewInput input, string by, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ct);
        var review = await DraftAsync(id, ct);
        var (facts, suggestions) = await FactsAsync(ct);
        var open = ReviewRules.Open(review, Unassessed(review, suggestions), Today, await LastCompletedOnAsync(db, ct));
        if (open.Count > 0) throw new DomainException("Die Prüfung ist noch nicht vollständig: " + string.Join("; ", open) + ".");
        review.Summary = Input.Optional(input.Summary, "Zusammenfassung", 2000);
        review.Set(facts);
        // The real day of completion: nothing is backdated.
        review.CompletedAt = clock.GetUtcNow();
        review.CompletedOn = Today;
        review.CompletedBy = by;
        await SaveAsync(ct);
        await tx.CommitAsync(ct);
        return await DtoAsync(review, ct);
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new DomainException("Die Prüfung wurde inzwischen geändert. Bitte lade die Seite neu und versuche es noch einmal.");
        }
    }

    private async Task<PrivacyReview> DraftAsync(Guid id, CancellationToken ct)
    {
        var review = await db.PrivacyReviews.FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw new DomainException("Prüfung nicht gefunden.");
        return review.CompletedAt is null ? review : throw new DomainException("Die Prüfung ist abgeschlossen und kann nicht mehr geändert werden. Für das nächste Jahr beginnst du eine neue.");
    }

    private static List<string> Unassessed(PrivacyReview review, IEnumerable<SuggestionDto> suggestions)
    {
        var done = review.AssessmentList().Where(a => a.Kind == ReviewTopic.NewProcessing).Select(a => a.Subject).ToList();
        return suggestions.Where(s => !done.Contains(s.Subject, StringComparer.OrdinalIgnoreCase)).Select(s => s.Subject).ToList();
    }

    private async Task<ReviewDto> DtoAsync(PrivacyReview r, CancellationToken ct)
    {
        var completed = r.CompletedAt is not null;
        Dictionary<string, List<ReviewFact>> facts;
        List<SuggestionDto> suggestions;
        if (completed)
        {
            // Facts of the day of completion; what the app knows today is not part of the old review.
            facts = r.FactMap();
            suggestions = [];
        }
        else (facts, suggestions) = await FactsAsync(ct);

        var items = r.Items();
        var dto = ReviewItems.All.Where(i => !completed || items.Any(x => x.Key == i.Key)).Select(i =>
        {
            var s = items.FirstOrDefault(x => x.Key == i.Key);
            return new ReviewItemDto(i.Key, i.Title, i.Question, i.Link, s?.Done ?? false, s?.Note, s?.DoneAt, s?.DoneBy, facts.GetValueOrDefault(i.Key) ?? []);
        }).ToList();
        var assessments = r.AssessmentList().Select(a => new AssessmentDto(a.Id, a.Kind.ToString(), ReviewRules.Label(a.Kind), a.Subject, a.Decision?.ToString(), a.Reason, a.UpdatedAt, a.UpdatedBy)).ToList();
        var assessed = r.AssessmentList().Where(a => a.Kind == ReviewTopic.NewProcessing).Select(a => a.Subject).ToList();
        suggestions = suggestions.Select(s => s with { Assessed = assessed.Contains(s.Subject, StringComparer.OrdinalIgnoreCase) }).ToList();
        var open = completed ? [] : ReviewRules.Open(r, Unassessed(r, suggestions), Today, await LastCompletedOnAsync(db, ct));
        return new(r.Id, r.Number, r.StartedAt, r.StartedBy, completed, r.CompletedOn, r.CompletedBy, r.CompletedOn is { } c ? ReviewRules.ValidUntil(c) : null,
            dto, r.BackupTestedOn, r.BackupNote, assessments, suggestions, open, r.Summary);
    }

    /// <summary>What the app knows about each point, and the new processing it sees. Only reads.</summary>
    private async Task<(Dictionary<string, List<ReviewFact>> Facts, List<SuggestionDto> Suggestions)> FactsAsync(CancellationToken ct)
    {
        var today = Today;
        var facts = new Dictionary<string, List<ReviewFact>>();

        var rec = await record.GetAsync(ct);
        var f = facts[ReviewItems.Record] = [];
        if (rec.Versions.Count == 0) f.Add(new("Das Verzeichnis wurde noch nie freigegeben.", true));
        else
        {
            var v = rec.Versions[0];
            f.Add(new($"Letzte Freigabe: Version {v.Number} am {ClubTime.Text(v.ApprovedOn)}.", v.ApprovedOn.AddMonths(ReviewRules.Months) < today));
            if (v.ApprovedOn.AddMonths(ReviewRules.Months) < today) f.Add(new("Die Freigabe ist älter als zwölf Monate.", true));
        }
        if (rec.ChangedSinceApproval) f.Add(new("Seit der letzten Freigabe wurde das Verzeichnis geändert.", true));
        if (rec.Blockers.Count > 0) f.Add(new($"Im Verzeichnis ist noch etwas offen ({rec.Blockers.Count}).", true));
        if (rec.MissingTemplates.Count > 0) f.Add(new($"Es fehlen Einträge: {string.Join(", ", rec.MissingTemplates)}.", true));

        var list = await processors.ListAsync(ct);
        var active = list.Where(p => p.EndedOn is null).ToList();
        var incomplete = active.Count(p => p.Missing.Count > 0);
        f = facts[ReviewItems.Processors] = [new($"{active.Count} aktive Einträge, {list.Count - active.Count} beendet.")];
        if (incomplete > 0) f.Add(new($"{incomplete} aktive Einträge sind unvollständig oder nicht freigegeben.", true));

        var overview = await offices.OverviewAsync(ct);
        var roles = overview.Terms.Count(t => t.RoleSuggestion is not null);
        f = facts[ReviewItems.Accounts] = [];
        if (roles > 0) f.Add(new($"{roles} Rollen im Zugang von Präsidiumsmitgliedern sind zu prüfen (Vorschlag: Rolle vergeben oder entziehen).", true));
        if (overview.Unrecorded.Count > 0) f.Add(new($"{overview.Unrecorded.Count} Präsidiumsmitglieder haben keine eingetragene Funktionsperiode.", true));
        if (f.Count == 0) f.Add(new("Die App kennt keine Abweichung zwischen Funktionsperioden und Rollen. Sie sieht nur die vermerkten Rollen, nicht alle Konten im Anmeldedienst."));

        var candidates = await retention.PreviewAsync(30, ct);
        var due = candidates.Where(c => c.Due).ToList();
        var settings = await PrivacySettingsService.LoadAsync(db, ct);
        var requestsLate = (await db.DataSubjectRequests.AsNoTracking().Where(r => r.AnsweredOn != null).Select(r => r.AnsweredOn!.Value).ToListAsync(ct))
            .Count(a => a.AddMonths(settings.RequestRetentionMonths) <= today);
        f = facts[ReviewItems.Deletions] = [];
        if (due.Count > 0) f.Add(new($"{due.Count} Löschungen oder Anonymisierungen sind fällig, davon {due.Count(c => c.BlockedBy is not null)} blockiert.", true));
        if (candidates.Count > due.Count) f.Add(new($"{candidates.Count - due.Count} weitere werden in den nächsten 30 Tagen fällig."));
        if (requestsLate > 0) f.Add(new($"{requestsLate} beantwortete Anfragen sind länger aufbewahrt als eingestellt.", true));
        if (f.Count == 0) f.Add(new("Es ist nichts fällig."));

        var open = await db.DataSubjectRequests.AsNoTracking().Where(r => r.AnsweredOn == null).ToListAsync(ct);
        var overdue = open.Count(r => PrivacyDeadlines.RequestDue(r.ReceivedOn, r.ExtensionMonths) < today);
        f = facts[ReviewItems.Requests] = [new(open.Count == 0 ? "Es gibt keine offenen Anfragen." : $"{open.Count} offene Anfragen.", false)];
        if (overdue > 0) f.Add(new($"{overdue} davon mit abgelaufener Frist.", true));

        var info = await db.PrivacyInformation.AsNoTracking().OrderByDescending(i => i.Number).FirstOrDefaultAsync(ct);
        f = facts[ReviewItems.Information] = [];
        if (info is null) f.Add(new("Es ist noch keine Datenschutzinformation veröffentlicht.", true));
        else
        {
            f.Add(new($"Veröffentlicht: Version {info.Number} vom {ClubTime.Text(info.PublishedOn)}.", info.PublishedOn.AddMonths(ReviewRules.Months) < today));
            if (info.PublishedOn.AddMonths(ReviewRules.Months) < today) f.Add(new("Die Veröffentlichung ist älter als zwölf Monate.", true));
            if (rec.Versions.Count > 0 && rec.Versions[0].ApprovedOn > info.PublishedOn)
                f.Add(new("Das Verzeichnis wurde nach der letzten Veröffentlichung neu freigegeben. Bitte prüfen, ob die Information noch passt.", true));
        }

        // Numbers only: the facts are stored with the completed review and stay after a person is anonymised.
        var entrusted = await handover.EntriesAsync(ct);
        f = facts[ReviewItems.Entrusted] = [];
        if (entrusted.Count == 0) f.Add(new("Es ist noch nichts erfasst, was Personen anvertraut ist.", true));
        else f.Add(new($"{entrusted.Count} {(entrusted.Count == 1 ? "Eintrag" : "Einträge")}, zuletzt geändert am {ClubTime.Text(ClubTime.Date(entrusted.Max(e => e.UpdatedAt)))}."));
        if (entrusted.Count(e => e.Important && e.SingleHolder) is > 0 and var single) f.Add(new($"Wichtige Zugänge mit höchstens einem Halter: {single}.", true));
        if (entrusted.Count(e => e.HolderGone) is > 0 and var gone) f.Add(new($"Einträge, bei denen ein Halter nicht mehr im Verein ist: {gone}.", true));
        if (await db.HandoverChecklists.CountAsync(c => c.Status == Handover.HandoverStatus.Open, ct) is > 0 and var running) f.Add(new($"Offene Übergaben: {running}.", true));
        facts[ReviewItems.Security] = (await SecurityChecks.ListAsync(db, today, ct)).Select(c => new ReviewFact(c.Message, c.Overdue)).ToList();
        facts[ReviewItems.Backup] = [];

        var suggestions = new List<SuggestionDto>();
        if (active.Any(p => p.ServiceKey == ExternalServices.AiRecognition))
            suggestions.Add(new(ExternalServices.All.Single(s => s.Key == ExternalServices.AiRecognition).Name, await db.RecognitionSettings.AsNoTracking().AnyAsync(s => s.Enabled, ct)
                ? "Der Dienst ist bei den Dienstleistern eingetragen, und die Bilderkennung ist eingeschaltet." : "Der Dienst ist bei den Dienstleistern eingetragen.", false));
        var youth = await db.Members.AsNoTracking().CountAsync(m => m.Status == MemberStatus.Active && m.BirthDate != null && m.BirthDate > today.AddYears(-18), ct);
        if (youth > 0) suggestions.Add(new(ReviewSubjects.Youth, $"{youth} aktive Mitglieder sind unter 18.", false));
        return (facts, suggestions);
    }
}
