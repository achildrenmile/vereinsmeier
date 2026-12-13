using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Tasks;

/// <param name="ResolutionId">The task comes from this adopted resolution.</param>
/// <param name="MeetingId">The task comes from an agenda item of this meeting; needs <paramref name="AgendaItem"/>.</param>
public sealed record TaskInput(string? Title, string? Note, DateOnly? DueOn, Guid? ResponsibleId, Guid? ResolutionId = null, Guid? MeetingId = null, string? AgendaItem = null);

/// <param name="ResponsibleId">Null: nobody else becomes responsible.</param>
/// <param name="ClosingText">Only for a closed task, to correct its result or reason.</param>
/// <param name="Revision">The state the person has seen.</param>
public sealed record TaskEdit(string? Title, string? Note, DateOnly? DueOn, Guid? ResponsibleId, string? ClosingText, int Revision);

public sealed record TaskClosing(string? Text, int Revision);

/// <param name="Reassign">Why the task needs another person; null: it does not.</param>
/// <param name="Mine">The caller is responsible.</param>
/// <param name="DeletedFrom">Day of the automatic deletion; null: stays.</param>
public sealed record TaskDto(Guid Id, string Title, string? Note, DateOnly DueOn, string Status, bool Overdue, string? Reassign, bool Mine,
    Guid? ResponsibleId, string? Responsible, DateOnly AssignedOn, Guid? ResolutionId, string? Resolution, string? ResolutionTitle,
    Guid? MeetingId, DateTimeOffset? MeetingStartsAt, string? AgendaItem, DateOnly CreatedOn, DateOnly? ClosedOn, string? ClosedBy, string? ClosingText, DateOnly? DeletedFrom, int Revision);

/// <summary>What the responsible person sees of an own task.</summary>
public sealed record MyTaskDto(Guid Id, string Title, string? Note, DateOnly DueOn, string Status, bool Overdue, string? Resolution, string? AgendaItem, DateOnly? ClosedOn, string? ClosingText, int Revision);

public sealed record TaskQuestionDto(Guid ResolutionId, string Label, string Title, DateOnly Date, Guid? MeetingId);

public sealed record AgendaSuggestionDto(Guid TaskId, string Text, bool Overdue);

/// <param name="Closed">True: done and dropped tasks; false: open ones; null: all.</param>
/// <param name="MeetingId">Tasks from the agenda of the meeting and from its resolutions.</param>
public sealed record TaskFilter(bool? Closed = null, Guid? ResolutionId = null, Guid? MeetingId = null);

/// <summary>UC-B-05. Nothing here writes to a resolution or a meeting.</summary>
public sealed class TaskService(VereinsDb db, TaskPeople people, TaskMails mails, IOptionsSnapshot<ClubOptions> club, ICurrentActor actor, TimeProvider clock)
{
    private const string NotFound = "Aufgabe nicht gefunden.";

    private DateOnly Today => ClubTime.Today(clock);

    public async Task<List<TaskDto>> ListAsync(TaskFilter f, Guid? me, CancellationToken ct = default)
    {
        var query = db.Tasks.AsNoTracking();
        if (f.Closed is { } closed) query = query.Where(t => t.Status != ClubTaskStatus.Open == closed);
        if (f.ResolutionId is { } r) query = query.Where(t => t.ResolutionId == r);
        if (f.MeetingId is { } m) query = query.Where(t => t.MeetingId == m || db.Resolutions.Any(x => x.Id == t.ResolutionId && x.MeetingId == m));
        return await DtosAsync(await query.ToListAsync(ct), me, ct);
    }

    /// <summary>Tasks of one person. A task that needs another person is no longer shown to the previous one.</summary>
    public async Task<List<MyTaskDto>> MineAsync(Guid? me, CancellationToken ct = default)
    {
        if (me is null) return [];
        var tasks = await db.Tasks.AsNoTracking().Where(t => t.ResponsibleId == me).ToListAsync(ct);
        var lookup = await people.LookupAsync(tasks, ct);
        return (await DtosAsync(tasks.Where(t => lookup.Unavailable(t) is null).ToList(), me, ct))
            .Select(t => new MyTaskDto(t.Id, t.Title, t.Note, t.DueOn, t.Status, t.Overdue, t.Resolution, t.AgendaItem, t.ClosedOn, t.ClosingText, t.Revision)).ToList();
    }

    public async Task<TaskDto> CreateAsync(TaskInput input, Guid? me, CancellationToken ct = default)
    {
        var t = new ClubTask { CreatedOn = Today, DueOn = DueDate(input.DueOn) };
        SetTexts(t, input.Title, input.Note);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (input.ResolutionId is { } resolutionId)
        {
            if (input.MeetingId is not null) throw new DomainException("Eine Aufgabe gehört zu einem Beschluss oder zu einem Punkt der Tagesordnung, nicht zu beidem.");
            var r = await db.Resolutions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == resolutionId, ct) ?? throw new DomainException("Beschluss nicht gefunden.");
            if (r.Outcome != ResolutionOutcome.Adopted) throw new DomainException("Aus einem abgelehnten Beschluss folgt keine Aufgabe.");
            t.ResolutionId = r.Id;
            await AnswerAsync(r.Id, TaskAnswer.Task, ct);
        }
        else if (input.MeetingId is { } meetingId)
        {
            var m = await db.Meetings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == meetingId, ct) ?? throw new DomainException("Sitzung nicht gefunden.");
            if (!m.Agenda.Contains(input.AgendaItem ?? "")) throw new DomainException("Diesen Punkt gibt es in der Tagesordnung nicht.");
            (t.MeetingId, t.AgendaItem) = (m.Id, input.AgendaItem);
        }
        await AssignAsync(t, input.ResponsibleId, ct);
        db.Tasks.Add(t);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await DtosAsync([t], me, ct))[0];
    }

    /// <summary>
    /// Changes an open task. Of a closed one only the texts can be corrected, e.g. to remove a name; person, date and
    /// status stay.
    /// </summary>
    public Task<TaskDto> UpdateAsync(Guid id, TaskEdit input, Guid? me, CancellationToken ct = default) => ChangeAsync(id, input.Revision, me, async t =>
    {
        SetTexts(t, input.Title, input.Note);
        if (t.Status != ClubTaskStatus.Open)
        {
            if ((input.DueOn ?? t.DueOn) != t.DueOn || (input.ResponsibleId ?? t.ResponsibleId) != t.ResponsibleId)
                throw new DomainException("Die Aufgabe ist abgeschlossen. Nur die Texte können noch berichtigt werden.");
            t.ClosingText = ClosingText(t.Status, input.ClosingText);
            return;
        }
        if (input.DueOn != t.DueOn) t.DueOn = DueDate(input.DueOn);
        if (input.ResponsibleId is { } person && (person != t.ResponsibleId || (await people.LookupAsync([t], ct)).Unavailable(t) is not null))
            await AssignAsync(t, person, ct);
    }, ct);

    public Task<TaskDto> CloseAsync(Guid id, ClubTaskStatus status, TaskClosing input, Guid? me, CancellationToken ct = default) =>
        ChangeAsync(id, input.Revision, me, t => Close(t, status, input.Text, me), ct);

    /// <summary>The responsible person marks an own task as done. Other tasks do not exist for them.</summary>
    public Task CloseOwnAsync(Guid id, TaskClosing input, Guid me, CancellationToken ct = default) => ChangeAsync(id, input.Revision, me, async t =>
    {
        if (t.ResponsibleId != me || (await people.LookupAsync([t], ct)).Unavailable(t) is not null) throw new DomainException(NotFound);
        await Close(t, ClubTaskStatus.Done, input.Text, me);
    }, ct);

    private Task Close(ClubTask t, ClubTaskStatus status, string? text, Guid? me)
    {
        if (t.Status != ClubTaskStatus.Open) throw new DomainException("Die Aufgabe ist schon abgeschlossen.");
        t.ClosingText = ClosingText(status, text);
        t.Status = status;
        t.ClosedOn = Today;
        t.ClosedBy = actor.Name;
        t.ClosedByMemberId = me;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Adopted resolutions for which nobody has said yet whether a task follows. Resolutions that only admit members are left
    /// out: they are linked to nothing but applicants, or members were admitted with them and nothing else is linked.
    /// </summary>
    public async Task<List<TaskQuestionDto>> QuestionsAsync(CancellationToken ct = default) =>
        (await db.Resolutions.AsNoTracking().Where(r => db.TaskQuestions.Any(q => q.ResolutionId == r.Id && q.Answer == null))
            .Where(r => r.CashEntryIds.Count > 0
                || db.Members.Any(m => r.MemberIds.Contains(m.Id) && m.Status != MemberStatus.Applied && m.AdmissionResolutionId != r.Id)
                || (r.MemberIds.Count == 0 && !db.Members.Any(m => m.AdmissionResolutionId == r.Id)))
            .OrderBy(r => r.Date).ThenBy(r => r.Number).ToListAsync(ct)).Select(r => new TaskQuestionDto(r.Id, r.Label, r.Title, r.Date, r.MeetingId)).ToList();

    public async Task AnswerNoTaskAsync(Guid resolutionId, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await AnswerAsync(resolutionId, TaskAnswer.NoTask, ct)) throw new DomainException("Zu diesem Beschluss gibt es keine offene Frage.");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>The first answer counts; a later task does not change it. False: there is no question.</summary>
    private async Task<bool> AnswerAsync(Guid resolutionId, TaskAnswer answer, CancellationToken ct)
    {
        var q = (await db.TaskQuestions.FromSql($"SELECT * FROM task_questions WHERE resolution_id = {resolutionId} FOR UPDATE").ToListAsync(ct)).SingleOrDefault();
        if (q is null) return false;
        if (q.Answer is null) (q.Answer, q.AnsweredAt) = (answer, clock.GetUtcNow());
        return true;
    }

    /// <summary>Open tasks as agenda items for the next Präsidium meeting, overdue ones first. Without names, because the agenda goes out by mail.</summary>
    public async Task<List<AgendaSuggestionDto>> AgendaSuggestionsAsync(CancellationToken ct = default)
    {
        var today = Today;
        return (await db.Tasks.AsNoTracking().Where(t => t.Status == ClubTaskStatus.Open).OrderBy(t => t.DueOn).ThenBy(t => t.Title).ToListAsync(ct))
            .Select(t => new AgendaSuggestionDto(t.Id, $"Aufgabe: {t.Title} ({(TaskRules.Overdue(t, today) ? "überfällig seit" : "fällig am")} {ClubTime.Text(t.DueOn)})", TaskRules.Overdue(t, today))).ToList();
    }

    private static void SetTexts(ClubTask t, string? title, string? note)
    {
        // One line: the title becomes an agenda item.
        t.Title = string.Join(' ', Input.Required(title, "Die Aufgabe", 200).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        t.Note = Input.Optional(note, "Notiz", 2000);
    }

    private static string? ClosingText(ClubTaskStatus status, string? text) =>
        status == ClubTaskStatus.Dropped ? Input.Required(text, "Der Grund", 2000) : Input.Optional(text, "Ergebnis", 2000);

    private DateOnly DueDate(DateOnly? value)
    {
        if (value is not { } due) throw new DomainException("Bitte gib an, bis wann die Aufgabe fällig ist.");
        if (due < Today) throw new DomainException("Die Fälligkeit darf nicht in der Vergangenheit liegen.");
        return due <= Today.AddYears(10) ? due : throw new DomainException("Die Fälligkeit liegt zu weit in der Zukunft.");
    }

    private async Task AssignAsync(ClubTask t, Guid? memberId, CancellationToken ct)
    {
        var m = await people.RequireAsync(memberId, ct);
        t.ResponsibleId = m.Id;
        t.AsPraesidium = await people.HasFunctionAsync(m, ct);
        t.AssignedOn = Today;
        t.RemindedFor = null;
        await mails.AssignedAsync(t, m, await ResolutionLabelAsync(db, t, ct), Today, ct);
    }

    public static async Task<string?> ResolutionLabelAsync(VereinsDb db, ClubTask t, CancellationToken ct) =>
        t.ResolutionId is { } id ? (await db.Resolutions.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct))?.Label : null;

    /// <summary>The row stays locked until the commit: of two people only the first one can change the state both have seen.</summary>
    public static async Task<ClubTask?> LockAsync(VereinsDb db, Guid id, CancellationToken ct) =>
        (await db.Tasks.FromSql($"SELECT * FROM tasks WHERE id = {id} FOR UPDATE").ToListAsync(ct)).SingleOrDefault();

    private async Task<TaskDto> ChangeAsync(Guid id, int revision, Guid? me, Func<ClubTask, Task> change, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var t = await LockAsync(db, id, ct) ?? throw new DomainException(NotFound);
        await change(t);
        if (t.Revision != revision) throw new DomainException("Die Aufgabe wurde inzwischen geändert. Bitte lade die Seite neu.");
        t.Revision++;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await DtosAsync([t], me, ct))[0];
    }

    /// <summary>Open tasks first, by due date; then closed ones, latest first.</summary>
    private async Task<List<TaskDto>> DtosAsync(IReadOnlyCollection<ClubTask> tasks, Guid? me, CancellationToken ct)
    {
        var lookup = await people.LookupAsync(tasks, ct);
        var resolutionIds = tasks.Select(t => t.ResolutionId).OfType<Guid>().ToList();
        var resolutions = await db.Resolutions.AsNoTracking().Where(r => resolutionIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var meetingIds = tasks.Select(t => t.MeetingId).OfType<Guid>().ToList();
        var meetings = await db.Meetings.AsNoTracking().Where(m => meetingIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.StartsAt, ct);
        var today = Today;
        return tasks.OrderBy(t => t.Status != ClubTaskStatus.Open).ThenBy(t => t.Status == ClubTaskStatus.Open ? t.DueOn.DayNumber : -t.ClosedOn!.Value.DayNumber).ThenBy(t => t.Title, StringComparer.CurrentCulture)
            .Select(t =>
            {
                var r = t.ResolutionId is { } rid ? resolutions.GetValueOrDefault(rid) : null;
                var closer = t.ClosedByMemberId is { } cid ? lookup.Members.GetValueOrDefault(cid) : null;
                return new TaskDto(t.Id, t.Title, t.Note, t.DueOn, t.Status.ToString(), TaskRules.Overdue(t, today), t.Status == ClubTaskStatus.Open ? lookup.Unavailable(t) : null,
                    me is not null && t.ResponsibleId == me, t.ResponsibleId, lookup.Responsible(t)?.FullName, t.AssignedOn, t.ResolutionId, r?.Label, r?.Title,
                    t.MeetingId, t.MeetingId is { } mid && meetings.TryGetValue(mid, out var at) ? at : null, t.AgendaItem, t.CreatedOn, t.ClosedOn, closer?.FullName ?? t.ClosedBy, t.ClosingText,
                    TaskRules.DeletedFrom(t, club.Value), t.Revision);
            }).ToList();
    }
}
