using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Offices;

/// <param name="AppointedOn">Only with <paramref name="RecordedLater"/>; otherwise the date of the resolution counts.</param>
/// <param name="EndsTermIds">Running terms of the function that end on the first day of this one (re-election or successor).</param>
/// <param name="EndedOn">Only with <paramref name="RecordedLater"/>: the term is already over.</param>
/// <param name="ConfirmedOn">Only with <paramref name="RecordedLater"/>: a co-option that a general assembly confirmed before the register started.</param>
/// <param name="ReportNeeded">Only with <paramref name="RecordedLater"/>: the authority does not know the appointment yet.</param>
public sealed record OfficeTermInput(
    Guid MemberId, string Function, OfficeAppointment Appointment, Guid? ResolutionId, bool RecordedLater, DateOnly? AppointedOn,
    DateOnly StartsOn, DateOnly PlannedEnd, List<Guid>? EndsTermIds = null, DateOnly? EndedOn = null, OfficeEndReason? EndReason = null,
    DateOnly? ConfirmedOn = null, bool ReportNeeded = false, bool ConfirmWarnings = false);

public sealed record OfficeCheckDto(List<string> Errors, List<string> Warnings);

/// <param name="EffectiveOn">Only if the statutes do not require a successor.</param>
public sealed record ResignInput(DateOnly ReceivedOn, DateOnly? EffectiveOn, string? Note, bool ConfirmWarnings = false);

public sealed record EndOfficeInput(DateOnly EndedOn, OfficeEndReason Reason, Guid? ResolutionId, string? Note, bool ConfirmWarnings = false);

/// <param name="ResolutionId">Resolution of the general assembly.</param>
public sealed record ConfirmOfficeInput(Guid ResolutionId);

/// <param name="State">Future, Current, Expired, Resigned or Ended.</param>
/// <param name="EndWarning">What the end of this term means for the size of the Präsidium; has to be confirmed.</param>
/// <param name="RoleSuggestion">"grant", "withdraw" or null; a person changes the role in the identity provider.</param>
/// <param name="CanReport">"Representative" or "Departure": a report that was not created on its own can be added.</param>
public sealed record OfficeTermDto(
    Guid Id, Guid MemberId, string Name, string Function, string Appointment, DateOnly AppointedOn, Guid? ResolutionId, string? ResolutionLabel, bool RecordedLater,
    DateOnly StartsOn, DateOnly PlannedEnd, bool ConfirmationOpen, DateOnly? ConfirmedOn, string? ConfirmationLabel, DateOnly? ResignationReceivedOn,
    DateOnly? EndedOn, string? EndReason, string? EndLabel, string? EndNote, string State, string? EndWarning,
    string? Role, string? RoleSuggestion, DateTimeOffset? RoleGrantedAt, string? RoleGrantedBy, DateTimeOffset? RoleWithdrawnAt, string? RoleWithdrawnBy,
    List<string> Hints, string? CanReport, bool CanDelete,
    DateTimeOffset RecordedAt, string RecordedBy, string? LastChange, DateTimeOffset? ChangedAt, string? ChangedBy,
    bool AppointmentBackdated, bool StartBackdated, bool EndBackdated, bool History);

public sealed record UnrecordedDto(Guid MemberId, string Name, string Function);

public sealed record OfficeOverviewDto(int Minimum, int Persons, int TermYears, bool ResignationNeedsSuccessor, List<OfficeFunctionOption> Functions,
    List<string> Warnings, AssemblyDto Assembly, List<UnrecordedDto> Unrecorded, List<OfficeTermDto> Terms);

/// <summary>UC-G-01: records who holds a function. A resolution appoints, a person records; the app refuses, warns and suggests.</summary>
public sealed class OfficeService(VereinsDb db, OfficeDirectory directory, AuditorDirectory auditors, IOptions<ClubOptions> club, ICurrentActor actor, TimeProvider clock)
{
    private const long LockKey = 7300805;

    private OfficeOptions Options => club.Value.Offices;
    private DateOnly Today => directory.Today;

    /// <summary>Terms and their reports change one at a time, so two people cannot fill the same seat.</summary>
    public static Task LockAsync(VereinsDb db, CancellationToken ct) => db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockKey})", ct);

    private async Task<T> LockedAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ct);
        // Recording an auditor checks the functions; it has to see this change or come first.
        await AuditorService.LockAsync(db, ct);
        var result = await work();
        await db.SaveChangesAsync(ct);
        await directory.SyncAsync(ct: ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private Task ChangeAsync(Guid id, Func<OfficeTerm, Task> change, CancellationToken ct) => LockedAsync(async () =>
    {
        await change(await FindAsync(id, ct));
        return true;
    }, ct);

    /// <summary>Checks an entry without saving. The same checks run again when it is saved.</summary>
    public async Task<OfficeCheckDto> CheckAsync(OfficeTermInput input, CancellationToken ct = default) => (await ValidateAsync(input, ct)).Check;

    public Task<OfficeTerm> CreateAsync(OfficeTermInput input, CancellationToken ct = default) => LockedAsync(async () =>
    {
        var (term, replaced, check) = await ValidateAsync(input, ct);
        if (check.Errors.Count > 0) throw new DomainException(string.Join(" ", check.Errors));
        if (check.Warnings.Count > 0 && !input.ConfirmWarnings) throw new DomainException("Bitte zuerst die Hinweise bestätigen: " + string.Join(" ", check.Warnings));
        foreach (var t in replaced)
        {
            Replace(t, term.StartsOn);
            t.EndRecordedAt = clock.GetUtcNow();
            Changed(t, OfficeChange.Replaced);
        }
        db.OfficeTerms.Add(term);
        if (!input.RecordedLater || (input.ReportNeeded && term.EndedOn is null))
            db.AuthorityReports.Add(AuthorityReportService.ForTerm(term, AuthorityReportKind.Representative, clock.GetUtcNow(), actor.Name));
        return term;
    }, ct);

    private static void Replace(OfficeTerm t, DateOnly on) =>
        (t.EndedOn, t.EndReason) = (on, t.ResignationReceivedOn is null ? OfficeEndReason.EndOfTerm : OfficeEndReason.Resignation);

    /// <summary>Who did what last; also in the audit entry of the change.</summary>
    private void Changed(OfficeTerm t, string what) => (t.LastChange, t.ChangedAt, t.ChangedBy) = (what, clock.GetUtcNow(), actor.Name);

    private async Task<(OfficeTerm Term, List<OfficeTerm> Replaced, OfficeCheckDto Check)> ValidateAsync(OfficeTermInput input, CancellationToken ct)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var today = Today;
        OfficeRules.RequirePlausible(today, input.StartsOn, input.PlannedEnd, input.AppointedOn, input.EndedOn, input.ConfirmedOn);
        if (!Enum.IsDefined(input.Appointment)) throw new DomainException("Unbekannte Art der Bestellung.");
        var function = Options.Functions.FirstOrDefault(f => OfficeFunctions.Same(f.Name, input.Function)) ?? throw new DomainException("Diese Funktion gibt es in den Einstellungen nicht.");
        var term = new OfficeTerm
        {
            MemberId = input.MemberId, Function = function.Name, Appointment = input.Appointment, RecordedLater = input.RecordedLater,
            StartsOn = input.StartsOn, PlannedEnd = input.PlannedEnd, RecordedAt = clock.GetUtcNow(), RecordedBy = actor.Name,
        };
        await AppointmentAsync(term, input, errors, warnings, today, ct);

        if (term.StartsOn < term.AppointedOn) errors.Add("Die Funktionsperiode kann nicht vor der Bestellung beginnen.");
        if (term.PlannedEnd <= term.StartsOn) errors.Add("Das geplante Ende muss nach dem Beginn liegen.");
        if (term.PlannedEnd > term.StartsOn.AddYears(Options.TermYears)) warnings.Add($"Die Funktionsperiode ist länger als in den Einstellungen vorgesehen ({Options.TermYears} Jahre).");

        var member = await db.Members.AsNoTracking().FirstOrDefaultAsync(m => m.Id == input.MemberId, ct);
        if (member is null || member.AnonymisedAt is not null || !(member.Status == MemberStatus.Active || (member.Status == MemberStatus.Left && term.EndedWhenRecorded)))
            errors.Add("Bitte ein aktives Mitglied wählen.");
        else if (!term.EndedWhenRecorded && member.Type != MemberType.Ordinary)
            warnings.Add($"{member.FullName} ist {MemberTypes.Label(member.Type)}. Nach den meisten Statuten können nur ordentliche Mitglieder ins Präsidium gewählt werden.");

        var replaced = new List<OfficeTerm>();
        foreach (var id in (input.EndsTermIds ?? []).Distinct())
        {
            var t = await db.OfficeTerms.FindAsync([id], ct);
            if (t is null || !OfficeFunctions.Same(t.Function, term.Function) || t.EndedOn is not null || t.StartsOn >= term.StartsOn)
                errors.Add("Die bisherige Funktionsperiode kann damit nicht beendet werden. Bitte lade die Seite neu.");
            else replaced.Add(t);
        }
        // A term that is over says nothing about today, so it does not meet the entries without a term.
        errors.AddRange(await ConflictsAsync(term, member?.FullName ?? "Diese Person", replaced.Select(t => t.Id).ToList(), ct));

        if (member is not null)
        {
            var until = OfficeRules.OccupiedUntil(term, today);
            var others = (await db.OfficeTerms.AsNoTracking().Where(t => t.MemberId == member.Id).ToListAsync(ct))
                .Where(t => !OfficeFunctions.Same(t.Function, term.Function) && t.StartsOn < until && OfficeRules.OccupiedUntil(t, today) > term.StartsOn).Select(t => t.Function).Distinct().ToList();
            if (others.Count > 0) warnings.Add($"{member.FullName} hat im selben Zeitraum auch die Funktion „{string.Join("“, „", others)}“.");
            if (!term.EndedWhenRecorded && member.PraesidiumFunction is { Length: > 0 } entered && !OfficeFunctions.Has(entered, term.Function)
                && (await directory.UnrecordedAsync(ct)).Any(m => m.Id == member.Id))
                warnings.Add($"Bei {member.FullName} ist bisher ohne Funktionsperiode „{entered}“ eingetragen. Dieser Eintrag wird ersetzt.");
            var email = member.Email.ToLowerInvariant();
            if (!term.EndedWhenRecorded && email != "" && await db.AuditorTerms.AnyAsync(t => t.MemberId == null && t.Email == email && t.EndedOn == null && t.PlannedEnd >= today, ct))
                warnings.Add("Die E-Mail-Adresse gehört auch zu einer externen Person in der Rechnungsprüfung. Diese verliert damit den Zugriff auf die Finanzdaten.");
        }
        return (term, replaced, new(errors, warnings));
    }

    /// <summary>The seat is taken, or the person audits the club at the same time.</summary>
    private async Task<List<string>> ConflictsAsync(OfficeTerm term, string name, List<Guid> replaced, CancellationToken ct)
    {
        var errors = new List<string>();
        var same = (await db.OfficeTerms.AsNoTracking().ToListAsync(ct)).Where(t => t.Id != term.Id && OfficeFunctions.Same(t.Function, term.Function)).ToList();
        foreach (var t in same.Where(t => replaced.Contains(t.Id))) t.EndedOn = term.StartsOn;
        if (OfficeRules.SeatsTaken(term, same.Where(t => t.MemberId == term.MemberId), 1, Today))
            errors.Add($"{name} hat die Funktion „{term.Function}“ in diesem Zeitraum bereits.");
        else
        {
            // Entered before there were terms: the start is not known, but the seat is taken from today on.
            var unrecorded = (await directory.UnrecordedAsync(ct)).Where(m => m.Id != term.MemberId && OfficeFunctions.Has(m.PraesidiumFunction, term.Function)).ToList();
            var all = same.Concat(unrecorded.Select(m => new OfficeTerm { MemberId = m.Id, Function = term.Function, StartsOn = Today, PlannedEnd = DateOnly.MaxValue })).ToList();
            if (OfficeRules.SeatsTaken(term, all, directory.Seats(term.Function), Today))
                errors.Add($"Die Funktion „{term.Function}“ ist in diesem Zeitraum bereits besetzt. " + (unrecorded.Count == 0 ? "Bitte zuerst das Ende der bisherigen Funktionsperiode angeben."
                    : $"Ohne Funktionsperiode eingetragen: {string.Join(", ", unrecorded.Select(m => m.FullName))}. Bitte das zuerst nachtragen oder „Stimmt nicht mehr“ wählen."));
        }

        var assemblies = await auditors.AssembliesAsync(ct);
        // Whoever stops auditing on the day of the election may start on that day.
        if ((await db.AuditorTerms.AsNoTracking().Where(t => t.MemberId == term.MemberId).ToListAsync(ct))
            .Any(a => AuditorRules.LastDay(a, assemblies) > term.StartsOn && (term.EndedOn is not { } end || a.StartsOn < end)))
            errors.Add($"{name} ist in diesem Zeitraum Rechnungsprüfer/in. Rechnungsprüfer/innen dürfen nicht dem Präsidium angehören; bitte zuerst diese Funktionsperiode beenden.");
        return errors;
    }

    /// <summary>The resolution gives the date. Without one the appointment is recorded with its real dates and a mark; if the register already existed then, a person confirms that.</summary>
    private async Task AppointmentAsync(OfficeTerm term, OfficeTermInput input, List<string> errors, List<string> warnings, DateOnly today, CancellationToken ct)
    {
        if (!input.RecordedLater)
        {
            if (input.EndedOn is not null || input.ConfirmedOn is not null) errors.Add("Ende und Bestätigung werden nach dem Erfassen eingetragen.");
            if (input.ResolutionId is not { } id || await ResolutionLookup.FindAsync(db, id, ResolutionUse.HistoricalSource, ct) is not { } r)
            {
                errors.Add("Bitte den Beschluss der Bestellung wählen.");
                term.AppointedOn = term.StartsOn;
                return;
            }
            var body = input.Appointment == OfficeAppointment.Elected ? ResolutionBody.GeneralAssembly : ResolutionBody.Praesidium;
            if (r.Body != body || r.Outcome != ResolutionOutcome.Adopted)
                errors.Add(body == ResolutionBody.GeneralAssembly
                    ? "Die Wahl braucht einen angenommenen Beschluss der Generalversammlung."
                    : "Die Kooptierung braucht einen angenommenen Präsidiumsbeschluss.");
            (term.ResolutionId, term.AppointedOn) = (r.Id, r.Date);
            return;
        }

        if (input.ResolutionId is not null) errors.Add("Eine nachgetragene Bestellung hat keinen Beschluss im Register.");
        if (input.AppointedOn is not { } on)
        {
            errors.Add("Bitte das tatsächliche Datum der Bestellung angeben.");
            term.AppointedOn = term.StartsOn;
            return;
        }
        term.AppointedOn = on;
        if (on > today) errors.Add("Das Datum der Bestellung liegt in der Zukunft.");
        if (on < today.AddYears(-100)) errors.Add("Das Datum der Bestellung liegt zu weit zurück.");
        var first = await db.Resolutions.Where(r => !r.Historic).MinAsync(r => (DateOnly?)r.Date, ct);
        if (on >= first) warnings.Add($"Ab {ClubTime.Text(first.Value)} gibt es ein Beschlussregister. Diese Bestellung wird ohne Beschluss gespeichert und als „nachgetragen“ gekennzeichnet.");
        if (input.ConfirmedOn is { } confirmed)
        {
            if (input.Appointment != OfficeAppointment.Coopted) errors.Add("Nur eine Kooptierung wird bestätigt.");
            if (confirmed < on || confirmed > today) errors.Add("Das Datum der Bestätigung passt nicht zur Kooptierung.");
            if (confirmed >= first) errors.Add("Die Bestätigung steht im Beschlussregister. Bitte sie nach dem Erfassen mit dem Beschluss eintragen.");
            term.ConfirmedOn = confirmed;
        }
        if (input.EndedOn is { } ended)
        {
            if (ended > today) errors.Add("Das Ende liegt in der Zukunft.");
            if (ended <= term.StartsOn) errors.Add("Das Ende muss nach dem Beginn der Funktionsperiode liegen.");
            if (input.EndReason is not { } reason || !Enum.IsDefined(reason)) errors.Add("Bitte den Grund für das Ende wählen.");
            (term.EndedOn, term.EndReason, term.EndedWhenRecorded, term.EndRecordedAt) = (ended, input.EndReason, true, term.RecordedAt);
        }
    }

    /// <summary>A general assembly confirmed the co-option.</summary>
    public Task ConfirmAsync(Guid id, Guid resolutionId, CancellationToken ct = default) => ChangeAsync(id, async t =>
    {
        if (t.Appointment != OfficeAppointment.Coopted) throw new DomainException("Nur eine Kooptierung wird bestätigt.");
        if (t.ConfirmedOn is not null) throw new DomainException("Die Kooptierung ist bereits bestätigt.");
        if (t.EndedOn <= Today) throw new DomainException("Diese Funktionsperiode ist bereits beendet.");
        var r = await ResolutionLookup.FindAsync(db, resolutionId, ResolutionUse.HistoricalSource, ct);
        MemberLifecycleRules.RequireAdoptedResolution(r, ResolutionBody.GeneralAssembly, "Die Bestätigung der Kooptierung");
        if (r!.Date < t.AppointedOn) throw new DomainException("Der Beschluss ist älter als die Kooptierung.");
        (t.ConfirmedOn, t.ConfirmationResolutionId) = (r.Date, r.Id);
        Changed(t, OfficeChange.Confirmed);
    }, ct);

    /// <summary>
    /// Records a declared resignation. If the statutes ask for a successor, the function stays until one is recorded;
    /// otherwise it ends on the effective date.
    /// </summary>
    public Task ResignAsync(Guid id, ResignInput input, CancellationToken ct = default) => ChangeAsync(id, async t =>
    {
        RequireOpen(t);
        OfficeRules.RequirePlausible(Today, input.ReceivedOn, input.EffectiveOn);
        if (t.ResignationReceivedOn is not null) throw new DomainException("Der Rücktritt ist bereits eingetragen.");
        if (input.ReceivedOn > Today) throw new DomainException("Das Datum des Einlangens liegt in der Zukunft.");
        if (input.ReceivedOn < t.AppointedOn) throw new DomainException("Der Rücktritt kann nicht vor der Bestellung eingelangt sein.");
        if (Options.ResignationNeedsSuccessor)
        {
            if (input.EffectiveOn is not null) throw new DomainException("Laut Einstellungen wird ein Rücktritt erst mit der Nachfolge wirksam.");
        }
        else
        {
            if (input.EffectiveOn is not { } effective) throw new DomainException("Bitte angeben, ab wann der Rücktritt wirksam ist.");
            if (effective < input.ReceivedOn || effective < t.StartsOn) throw new DomainException("Der Rücktritt kann nicht vor dem Einlangen oder vor dem Beginn der Funktionsperiode wirksam werden.");
            await RequireConfirmedAsync(t, input.ConfirmWarnings, ct);
            (t.EndedOn, t.EndReason, t.EndRecordedAt) = (effective, OfficeEndReason.Resignation, clock.GetUtcNow());
        }
        t.ResignationReceivedOn = input.ReceivedOn;
        t.EndNote = Note(input.Note);
        Changed(t, OfficeChange.Resigned);
    }, ct);

    /// <summary>Records the real end. The app never ends a term on its own.</summary>
    public Task EndAsync(Guid id, EndOfficeInput input, CancellationToken ct = default) => ChangeAsync(id, async t =>
    {
        RequireOpen(t);
        if (!Enum.IsDefined(input.Reason)) throw new DomainException("Bitte den Grund für das Ende wählen.");
        if (input.EndedOn > Today) throw new DomainException("Das Ende liegt in der Zukunft. Bitte erst eintragen, wenn die Funktion geendet hat.");
        if (input.EndedOn < t.StartsOn) throw new DomainException("Das Ende liegt vor dem Beginn der Funktionsperiode.");
        if (input.Reason == OfficeEndReason.Resignation)
        {
            if (t.ResignationReceivedOn is not { } received) throw new DomainException("Bitte zuerst den Rücktritt mit dem Tag des Einlangens eintragen.");
            if (input.EndedOn < received) throw new DomainException("Das Ende liegt vor dem Einlangen des Rücktritts.");
        }
        if (input is { Reason: OfficeEndReason.Removal, ResolutionId: { } rid })
        {
            if (await ResolutionLookup.FindAsync(db, rid, ResolutionUse.HistoricalSource, ct) is not { Outcome: ResolutionOutcome.Adopted } r) throw new DomainException("Bitte einen angenommenen Beschluss wählen.");
            if (input.EndedOn < r.Date) throw new DomainException("Die Enthebung kann nicht vor dem Beschluss wirksam werden.");
            t.EndResolutionId = r.Id;
        }
        else if (input.ResolutionId is not null) throw new DomainException("Ein Beschluss gehört nur zu einer Enthebung.");
        await RequireConfirmedAsync(t, input.ConfirmWarnings, ct);
        (t.EndedOn, t.EndReason, t.EndRecordedAt) = (input.EndedOn, input.Reason, clock.GetUtcNow());
        t.EndNote = Note(input.Note) ?? t.EndNote;
        Changed(t, OfficeChange.Ended);
    }, ct);

    /// <summary>
    /// Takes back a resignation or an end that was entered by mistake. The audit log keeps both. A term recorded as club history
    /// becomes a running one; the page says so before and the entry is marked <see cref="OfficeChange.HistoryReopened"/>.
    /// </summary>
    public Task UndoEndAsync(Guid id, CancellationToken ct = default) => ChangeAsync(id, async t =>
    {
        if (t.EndedOn is null && t.ResignationReceivedOn is null) throw new DomainException("Für diese Funktionsperiode ist kein Ende eingetragen.");
        var member = await db.Members.AsNoTracking().FirstOrDefaultAsync(m => m.Id == t.MemberId, ct);
        if (member is not { AnonymisedAt: null }) throw new DomainException("Die Person ist schon anonymisiert.");
        Changed(t, t.EndedWhenRecorded ? OfficeChange.HistoryReopened : t.EndedOn is null ? OfficeChange.ResignationUndone : OfficeChange.EndUndone);
        (t.EndedOn, t.EndReason, t.EndRecordedAt, t.EndResolutionId, t.EndNote, t.ResignationReceivedOn, t.EndedWhenRecorded) = (null, null, null, null, null, null, false);
        // It runs again, so the reminders have to come again.
        (t.ReminderSentAt, t.ConfirmationReminderSentAt) = (null, null);
        if (await ConflictsAsync(t, member.FullName, [], ct) is { Count: > 0 } errors) throw new DomainException(string.Join(" ", errors));
        db.AuthorityReports.RemoveRange(await db.AuthorityReports.Where(r => r.OfficeTermId == id && r.Kind == AuthorityReportKind.Departure && r.Status != AuthorityReportStatus.Done).ToListAsync(ct));
    }, ct);

    /// <summary>Notes that a person changed the role in the identity provider. The app itself changes no role.</summary>
    public Task NoteRoleAsync(Guid id, bool granted, CancellationToken ct = default) => ChangeAsync(id, t =>
    {
        if (RoleOf(t.Function) is null) throw new DomainException("Zu dieser Funktion gehört keine Rolle im Zugang.");
        if (granted)
        {
            if (!OfficeRules.HoldsOn(t, Today)) throw new DomainException("Die Rolle wird nur für eine laufende Funktion vergeben.");
            (t.RoleGrantedAt, t.RoleGrantedBy) = (clock.GetUtcNow(), actor.Name);
        }
        else (t.RoleWithdrawnAt, t.RoleWithdrawnBy) = (clock.GetUtcNow(), actor.Name);
        Changed(t, granted ? OfficeChange.RoleGranted : OfficeChange.RoleWithdrawn);
        return Task.CompletedTask;
    }, ct);

    /// <summary>Only for an entry made by mistake: it must not have been reported to the authority. The audit log keeps the deletion.</summary>
    public Task DeleteAsync(Guid id, CancellationToken ct = default) => ChangeAsync(id, async t =>
    {
        var reports = await db.AuthorityReports.Where(r => r.OfficeTermId == id).ToListAsync(ct);
        if (reports.Any(r => r.Status == AuthorityReportStatus.Done)) throw new DomainException("Diese Funktionsperiode wurde der Vereinsbehörde schon gemeldet. Bitte das Ende eintragen statt löschen.");
        var related = reports.Select(r => r.Id).Append(id).ToList();
        await db.OutboxMails.Where(o => o.RelatedId != null && related.Contains(o.RelatedId.Value)).ExecuteDeleteAsync(ct);
        db.AuthorityReports.RemoveRange(reports);
        db.OfficeTerms.Remove(t);
        // Without another term the person has no function any more; history entries say nothing about today.
        if (!t.EndedWhenRecorded) await directory.SyncAsync(t.MemberId, ct);
    }, ct);

    /// <summary>The function entered before there were terms is out of date.</summary>
    public Task<bool> ClearUnrecordedAsync(Guid memberId, CancellationToken ct = default) => LockedAsync(async () =>
    {
        if ((await directory.UnrecordedAsync(ct)).All(m => m.Id != memberId)) throw new DomainException("Bei dieser Person gibt es keine Funktion ohne Funktionsperiode.");
        (await db.Members.SingleAsync(m => m.Id == memberId, ct)).PraesidiumFunction = null;
        return true;
    }, ct);

    private static void RequireOpen(OfficeTerm t)
    {
        if (t.EndedOn is not null) throw new DomainException("Für diese Funktionsperiode ist schon ein Ende eingetragen.");
    }

    private static string? Note(string? note) => Input.Optional(note, "Anmerkung", 500);

    private async Task RequireConfirmedAsync(OfficeTerm t, bool confirmed, CancellationToken ct)
    {
        if (confirmed) return;
        var terms = await db.OfficeTerms.AsNoTracking().Where(x => x.MemberId == t.MemberId).ToListAsync(ct);
        if (EndWarning(t, terms, (await HoldersAsync(ct)), Today) is { } warning) throw new DomainException("Bitte zuerst bestätigen: " + warning);
    }

    /// <summary>Active members with a function today.</summary>
    private async Task<HashSet<Guid>> HoldersAsync(CancellationToken ct) =>
        (await directory.PraesidiumAsync(ct)).Select(m => m.Id).ToHashSet();

    private static string? EndWarning(OfficeTerm t, IEnumerable<OfficeTerm> ofMember, HashSet<Guid> holders, DateOnly today)
    {
        if (!holders.Contains(t.MemberId) || !OfficeRules.HoldsOn(t, today) || ofMember.Any(x => x.Id != t.Id && OfficeRules.HoldsOn(x, today))) return null;
        var left = holders.Count - 1;
        return left >= OfficeRules.MinimumPersons ? null
            : $"Danach {(left == 0 ? "gehört niemand mehr" : "gehört nur noch eine Person")} dem Präsidium an. Das Vereinsgesetz verlangt mindestens zwei (§ 5 Abs. 3 VerG).";
    }

    private string? RoleOf(string function) => Options.Functions.FirstOrDefault(f => OfficeFunctions.Same(f.Name, function))?.Role;

    public async Task<OfficeOverviewDto> OverviewAsync(CancellationToken ct = default)
    {
        var today = Today;
        var soon = today.AddDays(Options.ReminderDays);
        var all = await db.OfficeTerms.AsNoTracking().OrderByDescending(t => t.StartsOn).ThenByDescending(t => t.RecordedAt).ToListAsync(ct);
        var memberIds = all.Select(t => t.MemberId).Distinct().ToList();
        var members = await db.Members.AsNoTracking().Where(m => memberIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var resolutionIds = all.SelectMany(t => new[] { t.ResolutionId, t.ConfirmationResolutionId, t.EndResolutionId }).OfType<Guid>().Distinct().ToList();
        var labels = await db.Resolutions.AsNoTracking().Where(r => resolutionIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Label, ct);
        var reports = (await db.AuthorityReports.AsNoTracking().Where(r => r.OfficeTermId != null).ToListAsync(ct)).ToLookup(r => r.OfficeTermId!.Value);
        var assemblies = await auditors.AssembliesAsync(ct);
        var assembly = await directory.AssemblyAsync(ct);
        var holders = await HoldersAsync(ct);
        var unrecorded = await directory.UnrecordedAsync(ct);
        var toElect = await directory.ToElectAsync(soon, ct);

        string? Label(Guid? id) => id is { } x ? labels.GetValueOrDefault(x) : null;
        var warnings = new List<string>();
        var terms = new List<OfficeTermDto>();
        foreach (var t in all)
        {
            var member = members.GetValueOrDefault(t.MemberId);
            var name = member is { AnonymisedAt: null } ? member.FullName : RetentionService.AnonymisedName;
            var who = $"{name} ({t.Function})";
            var active = member?.Status == MemberStatus.Active;
            var holds = OfficeRules.HoldsOn(t, today);
            var hints = new List<string>();
            var confirmationOpen = t.Appointment == OfficeAppointment.Coopted && t.ConfirmedOn is null && (t.EndedOn is null || t.EndedOn > today);
            if (confirmationOpen)
            {
                var since = assemblies.Where(a => a > t.AppointedOn).ToList();
                hints.Add($"{who}: Bestätigung durch Generalversammlung offen."
                    + (since.Count > 0 ? $" Seit der Kooptierung gab es am {ClubTime.Text(since[^1])} eine Generalversammlung. Bitte den Beschluss eintragen oder das Ende." : ""));
            }
            if (holds && !active && t.EndedOn is null) hints.Add($"{who} ist kein aktives Mitglied mehr. Bitte das Ende der Funktion eintragen.");
            else if (holds && t is { ResignationReceivedOn: { } received, EndedOn: null })
                hints.Add($"{who} hat den Rücktritt erklärt (eingelangt am {ClubTime.Text(received)}). Die Funktion bleibt, bis eine Nachfolge eingetragen ist.");
            else if (OfficeRules.Expired(t, today))
                hints.Add($"{who}: Die Funktionsperiode ist seit {ClubTime.Text(t.PlannedEnd)} abgelaufen. Bitte eintragen, was geschehen ist: Wiederwahl, Nachfolge oder Ende.");
            else if (holds && t.EndedOn is null && t.PlannedEnd <= soon && toElect.Any(x => OfficeFunctions.Same(x.Function, t.Function)))
                hints.Add($"{who}: Die Funktionsperiode endet am {ClubTime.Text(t.PlannedEnd)}. Bitte die Wahl auf die Tagesordnung der nächsten Generalversammlung setzen.");
            warnings.AddRange(hints);

            var ownReports = reports[t.Id].ToList();
            terms.Add(new(t.Id, t.MemberId, name, t.Function, t.Appointment.ToString(), t.AppointedOn, t.ResolutionId, Label(t.ResolutionId), t.RecordedLater,
                t.StartsOn, t.PlannedEnd, confirmationOpen, t.ConfirmedOn, Label(t.ConfirmationResolutionId), t.ResignationReceivedOn,
                t.EndedOn, t.EndReason?.ToString(), Label(t.EndResolutionId), t.EndNote, State(t, today), EndWarning(t, all.Where(x => x.MemberId == t.MemberId), holders, today),
                RoleOf(t.Function), RoleSuggestion(t, all, members, today), t.RoleGrantedAt, t.RoleGrantedBy, t.RoleWithdrawnAt, t.RoleWithdrawnBy, hints,
                member is not { AnonymisedAt: null } || t.EndedWhenRecorded ? null
                    : t.EndedOn <= today
                        ? ownReports.Any(r => r.Kind == AuthorityReportKind.Departure) || all.Any(x => OfficeFunctions.Same(x.Function, t.Function) && x.StartsOn >= t.EndedOn) ? null : nameof(AuthorityReportKind.Departure)
                    : ownReports.Any(r => r.Kind == AuthorityReportKind.Representative) ? null : nameof(AuthorityReportKind.Representative),
                ownReports.All(r => r.Status != AuthorityReportStatus.Done),
                t.RecordedAt, t.RecordedBy, t.LastChange, t.ChangedAt, t.ChangedBy, OfficeRules.Backdated(t.AppointedOn, t.RecordedAt), OfficeRules.Backdated(t.StartsOn, t.RecordedAt),
                OfficeRules.Backdated(t.EndedOn, t.EndRecordedAt), t.EndedWhenRecorded));
        }

        foreach (var f in Options.Functions)
        {
            var count = all.Where(t => OfficeFunctions.Same(t.Function, f.Name) && OfficeRules.HoldsOn(t, today)).Select(t => t.MemberId)
                .Concat(unrecorded.Where(m => OfficeFunctions.Has(m.PraesidiumFunction, f.Name)).Select(m => m.Id)).Distinct().Count();
            if (count > 1 && OfficeFunctions.Same(f.Name, club.Value.ChairFunction))
                warnings.Insert(0, $"Die Funktion „{f.Name}“ haben {count} Personen. Bei Stimmengleichheit entscheidet niemand, bis das geklärt ist.");
            if (count > f.Seats) warnings.Add($"Die Funktion „{f.Name}“ haben derzeit {count} Personen, vorgesehen {(f.Seats == 1 ? "ist eine" : $"sind {f.Seats}")}. Bitte das Ende der bisherigen Funktionsperiode eintragen.");
            else if (count == 0 && unrecorded.Count == 0) warnings.Add($"Die Funktion „{f.Name}“ ist nicht besetzt.");
        }
        if (holders.Count < OfficeRules.MinimumPersons)
            warnings.Insert(0, $"Dem Präsidium gehört {(holders.Count == 0 ? "niemand" : "nur eine Person")} an; das Vereinsgesetz verlangt mindestens zwei (§ 5 Abs. 3 VerG).");
        if (unrecorded.Count > 0) warnings.Add($"Ohne Funktionsperiode: {string.Join(", ", unrecorded.Select(m => $"{m.FullName} ({m.PraesidiumFunction})"))}. Bitte Wahl oder Kooptierung mit dem tatsächlichen Datum nachtragen.");
        var unknown = unrecorded.SelectMany(m => OfficeFunctions.Split(m.PraesidiumFunction)).Where(x => !Options.Functions.Any(f => OfficeFunctions.Same(f.Name, x))).Distinct().ToList();
        if (unknown.Count > 0) warnings.Add($"Nicht in den Einstellungen: „{string.Join("“, „", unknown)}“. Ob diese Funktion schon besetzt ist, kann die App nicht prüfen.");
        if (AssemblyWarning(assembly, today) is { } ga) warnings.Add(ga);
        if (terms.Any(t => t.RoleSuggestion is not null)) warnings.Add("Rollen im Zugang von Präsidiumsmitgliedern sind zu prüfen.");
        return new(OfficeRules.MinimumPersons, holders.Count, Options.TermYears, Options.ResignationNeedsSuccessor, Options.Functions, warnings, assembly,
            unrecorded.Select(m => new UnrecordedDto(m.Id, m.FullName, m.PraesidiumFunction!)).ToList(), terms);
    }

    public string? AssemblyWarning(AssemblyDto a, DateOnly today) => AssemblyWarning(a, Options, today);

    /// <summary>Without a known assembly there is no due date and none is guessed: the text says what is missing and what the law asks for.</summary>
    public static string? AssemblyWarning(AssemblyDto a, OfficeOptions options, DateOnly today)
    {
        var rule = options.AssemblyYears == 1 ? "jedes Jahr" : $"mindestens alle {options.AssemblyYears} Jahre";
        if (a.Last is null)
            return a.Planned is not null ? null
                : $"In der App ist keine frühere Generalversammlung bekannt, daher auch nicht, bis wann die nächste fällig ist. Sie ist {rule} einzuberufen (§ 5 Abs. 2 VerG, Statuten). "
                    + "Bitte seht im letzten Protokoll nach und plant sie rechtzeitig. Ist die letzte Wahl mit ihrem Datum als Funktionsperiode nachgetragen, rechnet die App den Termin aus.";
        if (a.Due is not { } due || due.AddDays(-options.ReminderDays) > today || a.Planned <= due) return null;
        return $"Die letzte Generalversammlung war am {ClubTime.Text(a.Last.Value)}. Sie ist {rule} einzuberufen (§ 5 Abs. 2 VerG, Statuten); "
            + (due < today ? $"die nächste war bis {ClubTime.Text(due)} fällig." : $"die nächste ist bis {ClubTime.Text(due)} fällig.")
            + (a.Planned is { } p ? $" Geplant ist sie erst für {ClubTime.Text(p)}." : "");
    }

    private static string State(OfficeTerm t, DateOnly today) =>
        t.EndedOn <= today ? "Ended" : t.ResignationReceivedOn is not null ? "Resigned" : t.StartsOn > today ? "Future" : OfficeRules.Expired(t, today) ? "Expired" : "Current";

    /// <summary>One suggestion per person and role, at the running or latest term, until somebody noted the change.</summary>
    private string? RoleSuggestion(OfficeTerm t, List<OfficeTerm> all, Dictionary<Guid, Member> members, DateOnly today)
    {
        if (RoleOf(t.Function) is not { } role || t.EndedWhenRecorded || members.GetValueOrDefault(t.MemberId) is not { AnonymisedAt: null } member) return null;
        var same = all.Where(x => x.MemberId == t.MemberId && !x.EndedWhenRecorded && RoleOf(x.Function) == role && x.StartsOn <= today).ToList();
        var granted = same.Max(x => x.RoleGrantedAt);
        var withdrawn = same.Max(x => x.RoleWithdrawnAt);
        var hasRole = granted is not null && (withdrawn is null || withdrawn < granted);
        var holding = member.Status == MemberStatus.Active ? same.Where(x => OfficeRules.HoldsOn(x, today)).ToList() : [];
        // "all" is sorted by start, latest first.
        if (t.Id != (holding.FirstOrDefault() ?? same.FirstOrDefault())?.Id) return null;
        if (holding.Count > 0) return hasRole ? null : "grant";
        // The role may exist without a note, so an ended term is listed until somebody notes the withdrawal.
        return hasRole || withdrawn is null ? "withdraw" : null;
    }

    private async Task<OfficeTerm> FindAsync(Guid id, CancellationToken ct) =>
        await db.OfficeTerms.FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw new DomainException("Funktionsperiode nicht gefunden.");
}
