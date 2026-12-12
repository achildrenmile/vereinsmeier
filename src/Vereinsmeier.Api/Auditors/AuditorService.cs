using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Auditors;

/// <param name="AppointedOn">Only with <paramref name="RecordedLater"/>; otherwise the date of the resolution counts.</param>
/// <param name="ConfirmedIndependence">A person checked what the app cannot know (ADR 0009).</param>
/// <param name="ConfirmWarnings">The warnings of the check were read and accepted.</param>
public sealed record AuditorTermInput(
    Guid? MemberId, string? Name, string? Email, AuditorAppointment Appointment, Guid? ResolutionId, bool RecordedLater, DateOnly? AppointedOn,
    DateOnly StartsOn, DateOnly PlannedEnd, int FirstFiscalYear, int LastFiscalYear, bool ConfirmedIndependence = false, bool ConfirmWarnings = false);

/// <param name="RolesChecked">The roles of the login account could be read from the identity provider.</param>
public sealed record AuditorCheckDto(List<string> Errors, List<string> Warnings, bool RolesChecked);

public sealed record AuditorEndInput(DateOnly EndedOn, string? Note);

public sealed record AuditorContactInput(string Name, string Email);

/// <param name="RoleSuggestion">"grant", "withdraw" or null; a person changes the role in the identity provider.</param>
public sealed record AuditorTermDto(
    Guid Id, Guid? MemberId, string Name, string? Email, string Appointment, DateOnly AppointedOn, Guid? ResolutionId, string? ResolutionLabel, bool RecordedLater,
    DateOnly StartsOn, DateOnly PlannedEnd, DateOnly LastDay, int FirstFiscalYear, int LastFiscalYear, DateOnly? EndedOn, string? EndNote, string State,
    DateTimeOffset? ReminderSentAt, DateTimeOffset? RoleGrantedAt, string? RoleGrantedBy, DateTimeOffset? RoleWithdrawnAt, string? RoleWithdrawnBy,
    string? RoleSuggestion, List<string> Hints, bool CanDelete);

public sealed record AuditorOverviewDto(int Minimum, int Valid, int TermYears, List<string> Warnings, AuditOverviewDto LastYear, List<AuditorTermDto> Terms);

/// <summary>UC-K-05: records auditor terms. A resolution appoints, a person checks; the app refuses and warns.</summary>
public sealed class AuditorService(VereinsDb db, AuditorDirectory directory, AuditorIndependence independence, AuditService audits,
    IOptions<ClubOptions> club, ICurrentActor actor, TimeProvider clock)
{
    private const long LockKey = 0x766D_0005;

    private DateOnly Today => directory.Today;

    /// <summary>Checks an entry without saving. The same checks run again when it is saved.</summary>
    public async Task<AuditorCheckDto> CheckAsync(AuditorTermInput input, CancellationToken ct = default) => (await ValidateAsync(input, ct)).Check;

    public async Task<AuditorTerm> CreateAsync(AuditorTermInput input, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(ct);
        var (term, check) = await ValidateAsync(input, ct);
        if (check.Errors.Count > 0) throw new DomainException(string.Join(" ", check.Errors));
        if (!input.ConfirmedIndependence) throw new DomainException("Bitte bestätigen, dass die Unabhängigkeit geprüft wurde.");
        if (check.Warnings.Count > 0 && !input.ConfirmWarnings) throw new DomainException("Bitte zuerst die Hinweise bestätigen: " + string.Join(" ", check.Warnings));
        db.AuditorTerms.Add(term);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return term;
    }

    private async Task<(AuditorTerm Term, AuditorCheckDto Check)> ValidateAsync(AuditorTermInput input, CancellationToken ct)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var today = Today;
        if (!Enum.IsDefined(input.Appointment)) throw new DomainException("Unbekannte Art der Bestellung.");
        var term = new AuditorTerm
        {
            Appointment = input.Appointment, RecordedLater = input.RecordedLater, StartsOn = input.StartsOn, PlannedEnd = input.PlannedEnd,
            FirstFiscalYear = input.FirstFiscalYear, LastFiscalYear = input.LastFiscalYear, RecordedAt = clock.GetUtcNow(), RecordedBy = actor.Name,
        };

        Member? member = null;
        if (input.MemberId is { } memberId)
        {
            member = await db.Members.FindAsync([memberId], ct);
            if (member is null || member.Status != MemberStatus.Active) errors.Add("Bitte ein aktives Mitglied wählen oder die Person als extern erfassen.");
            term.MemberId = memberId;
        }
        else
        {
            term.Name = (input.Name ?? "").Trim();
            if (term.Name.Length is 0 or > 200) errors.Add("Bitte den Namen angeben (höchstens 200 Zeichen).");
            term.Email = NormalizeEmail(input.Email);
            if (term.Email is null) errors.Add("Bitte eine gültige E-Mail-Adresse angeben.");
        }

        await AppointmentAsync(term, input, errors, today, ct);

        if (term.StartsOn < term.AppointedOn) errors.Add("Die Funktionsperiode kann nicht vor der Bestellung beginnen.");
        if (term.PlannedEnd <= term.StartsOn) errors.Add("Das geplante Ende muss nach dem Beginn liegen.");
        if (term.LastFiscalYear < term.FirstFiscalYear) errors.Add("Das letzte Rechnungsjahr liegt vor dem ersten.");
        if (term.FirstFiscalYear < term.StartsOn.Year - 1) errors.Add($"Das erste zu prüfende Rechnungsjahr kann frühestens {term.StartsOn.Year - 1} sein.");
        if (term.LastFiscalYear > term.PlannedEnd.Year) errors.Add($"Das letzte zu prüfende Rechnungsjahr kann spätestens {term.PlannedEnd.Year} sein.");
        var years = Math.Max(1, club.Value.Auditors.TermYears);
        if (term.PlannedEnd > term.StartsOn.AddYears(years)) warnings.Add($"Die Funktionsperiode ist länger als in den Einstellungen vorgesehen ({years} Jahre).");

        var own = (await db.AuditorTerms.AsNoTracking().ToListAsync(ct)).Where(t => t.PersonKey == term.PersonKey).ToList();
        var assemblies = await directory.AssembliesAsync(ct);
        // Two terms may meet on the day of the election, in whatever order they are entered.
        if (own.Any(t => t.StartsOn < AuditorRules.LastDay(term, assemblies) && AuditorRules.LastDay(t, assemblies) > term.StartsOn))
            errors.Add("Für diese Person gibt es in diesem Zeitraum bereits eine Funktionsperiode.");
        if (ChangeHint(AuditorRules.ConsecutiveTerms(term, [.. own, term], assemblies), club.Value.Auditors.ChangeHintAfterTerms) is { } hint) warnings.Add(hint);

        var rolesChecked = false;
        if (errors.Count == 0)
        {
            (var refusal, rolesChecked) = await independence.CheckNowAsync(member, term.Email, ct);
            if (refusal is not null) errors.Add(refusal);
            if (member is not null) warnings.AddRange(await independence.TracesAsync(member, term.FirstFiscalYear, term.LastFiscalYear, ct));
            else
            {
                var name = term.Name!.ToLower();
                if (await db.Members.AnyAsync(m => m.Status == MemberStatus.Active && ((m.FirstName + " " + m.LastName).ToLower() == name || m.Email.ToLower() == term.Email), ct))
                    warnings.Add("Name oder E-Mail-Adresse gehört auch zu einem Mitglied. Ist es dieselbe Person, bitte das Mitglied wählen: nur dann prüft die App Funktionen im Präsidium.");
                // A former member can only be recorded as external, but may have had a function in a year to be audited.
                foreach (var former in await db.Members.Where(m => m.Status == MemberStatus.Left && m.AnonymisedAt == null
                    && ((m.FirstName + " " + m.LastName).ToLower() == name || m.Email.ToLower() == term.Email)).ToListAsync(ct))
                    warnings.AddRange(await independence.TracesAsync(former, term.FirstFiscalYear, term.LastFiscalYear, ct));
            }
        }
        return (term, new(errors, warnings, rolesChecked));
    }

    /// <summary>
    /// The resolution gives the date. Without one only an appointment from before the register started can be recorded,
    /// with its real date and marked as recorded later.
    /// </summary>
    private async Task AppointmentAsync(AuditorTerm term, AuditorTermInput input, List<string> errors, DateOnly today, CancellationToken ct)
    {
        if (!input.RecordedLater)
        {
            if (input.ResolutionId is not { } id || await db.Resolutions.FindAsync([id], ct) is not { } r)
            {
                errors.Add("Bitte den Beschluss der Bestellung wählen.");
                return;
            }
            var body = input.Appointment == AuditorAppointment.Elected ? ResolutionBody.GeneralAssembly : ResolutionBody.Praesidium;
            if (r.Body != body || r.Outcome != ResolutionOutcome.Adopted)
                errors.Add(body == ResolutionBody.GeneralAssembly
                    ? "Die Wahl braucht einen angenommenen Beschluss der Generalversammlung."
                    : "Die vorläufige Auswahl braucht einen angenommenen Präsidiumsbeschluss.");
            term.ResolutionId = r.Id;
            term.AppointedOn = r.Date;
            return;
        }
        if (input.ResolutionId is not null) errors.Add("Eine nachträglich erfasste Bestellung hat keinen Beschluss im Register.");
        if (input.AppointedOn is not { } on)
        {
            errors.Add("Bitte das tatsächliche Datum der Bestellung angeben.");
            return;
        }
        term.AppointedOn = on;
        if (on > today) errors.Add("Das Datum der Bestellung liegt in der Zukunft.");
        if (await db.Resolutions.MinAsync(r => (DateOnly?)r.Date, ct) is { } first && on >= first)
            errors.Add($"Ab {first:dd.MM.yyyy} gibt es ein Beschlussregister. Bitte den Beschluss der Bestellung wählen.");
    }

    /// <summary>Ends a term early on the real day. Fiscal years after the one before that day are no longer covered.</summary>
    public async Task EndAsync(Guid id, AuditorEndInput input, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(ct);
        var t = await FindAsync(id, ct);
        var lastDay = AuditorRules.LastDay(t, await directory.AssembliesAsync(ct));
        if (t.EndedOn is not null || lastDay < Today) throw new DomainException("Diese Funktionsperiode ist bereits beendet.");
        if (input.EndedOn > Today) throw new DomainException("Das Ende liegt in der Zukunft. Bitte erst eintragen, wenn die Person ausgeschieden ist.");
        if (input.EndedOn < t.StartsOn) throw new DomainException("Das Ende liegt vor dem Beginn der Funktionsperiode.");
        var note = input.Note?.Trim();
        if (note?.Length > 500) throw new DomainException("Die Anmerkung ist zu lang.");
        t.EndedOn = input.EndedOn;
        t.EndNote = string.IsNullOrEmpty(note) ? null : note;
        t.LastFiscalYear = Math.Min(t.LastFiscalYear, input.EndedOn.Year - 1);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Notes that a person changed the role in the identity provider. The app itself changes no role.</summary>
    public async Task NoteRoleAsync(Guid id, bool granted, CancellationToken ct = default)
    {
        var t = await FindAsync(id, ct);
        if (granted)
        {
            if (!AuditorRules.InForce(t, Today, await directory.AssembliesAsync(ct))) throw new DomainException("Die Rolle wird nur für eine laufende Funktionsperiode vergeben.");
            if (await ConflictAsync(t, ct) is { } conflict) throw new DomainException(conflict);
            (t.RoleGrantedAt, t.RoleGrantedBy) = (clock.GetUtcNow(), actor.Name);
        }
        else (t.RoleWithdrawnAt, t.RoleWithdrawnBy) = (clock.GetUtcNow(), actor.Name);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Name and login address of an external person, for all their terms. A changed address moves the access.</summary>
    public async Task ChangeContactAsync(Guid id, AuditorContactInput input, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(ct);
        var t = await FindAsync(id, ct);
        if (t.MemberId is not null) throw new DomainException("Name und E-Mail-Adresse eines Mitglieds werden beim Mitglied geändert.");
        var name = (input.Name ?? "").Trim();
        if (name.Length is 0 or > 200) throw new DomainException("Bitte den Namen angeben (höchstens 200 Zeichen).");
        var email = NormalizeEmail(input.Email) ?? throw new DomainException("Bitte eine gültige E-Mail-Adresse angeben.");
        var old = t.Email;
        if (email != old)
        {
            if (await db.AuditorTerms.AnyAsync(x => x.MemberId == null && x.Email == email, ct)) throw new DomainException("Diese E-Mail-Adresse ist bereits bei einer anderen Person erfasst.");
            if ((await independence.CheckNowAsync(null, email, ct)).Refusal is { } refusal) throw new DomainException(refusal);
        }
        foreach (var x in await db.AuditorTerms.Where(x => x.MemberId == null && x.AnonymisedAt == null && x.Email == old).ToListAsync(ct))
            (x.Name, x.Email) = (name, email);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Only for an entry made by mistake: nothing may have been audited on its basis. The audit log keeps the deletion.</summary>
    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var t = await FindAsync(id, ct);
        if (await HasReportAsync(t, ct)) throw new DomainException("Für ein Rechnungsjahr dieser Funktionsperiode gibt es schon einen Prüfbericht. Bitte die Periode beenden statt löschen.");
        db.AuditorTerms.Remove(t);
        await db.OutboxMails.Where(o => o.RelatedId == id).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
    }

    private Task<bool> HasReportAsync(AuditorTerm t, CancellationToken ct) =>
        db.AuditReports.AnyAsync(r => r.Year >= t.FirstFiscalYear && r.Year <= t.LastFiscalYear, ct);

    public async Task<AuditorOverviewDto> OverviewAsync(CancellationToken ct = default)
    {
        var today = Today;
        var assemblies = await directory.AssembliesAsync(ct);
        var all = await db.AuditorTerms.AsNoTracking().OrderByDescending(t => t.StartsOn).ThenBy(t => t.RecordedAt).ToListAsync(ct);
        var memberIds = all.Select(t => t.MemberId).OfType<Guid>().Distinct().ToList();
        var names = await db.Members.AsNoTracking().Where(m => memberIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.FullName, ct);
        var linked = await db.AccountLinks.Where(l => l.Status == LinkStatus.Confirmed && l.MemberId != null && memberIds.Contains(l.MemberId.Value)).Select(l => l.MemberId!.Value).ToListAsync(ct);
        var resolutionIds = all.Select(t => t.ResolutionId).OfType<Guid>().ToList();
        var resolutions = await db.Resolutions.AsNoTracking().Where(r => resolutionIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Label, ct);
        var reportYears = await db.AuditReports.Select(r => r.Year).ToListAsync(ct);

        var valid = new HashSet<string>();
        var endingSoon = new HashSet<string>();
        var terms = new List<AuditorTermDto>();
        foreach (var t in all)
        {
            var lastDay = AuditorRules.LastDay(t, assemblies);
            var inForce = AuditorRules.InForce(t, today, assemblies);
            var conflict = inForce ? await ConflictAsync(t, ct) : null;
            var person = all.Where(x => x.PersonKey == t.PersonKey).ToList();
            var hints = new List<string>();
            if (conflict is not null) hints.Add(conflict + " Die Person zählt nicht als gültige Rechnungsprüferin oder gültiger Rechnungsprüfer und hat keinen Zugriff.");
            if (inForce)
            {
                if (conflict is null) valid.Add(t.PersonKey);
                if (t.MemberId is { } id && !linked.Contains(id)) hints.Add("Noch kein Zugriff: Das Login-Konto ist nicht mit dem Mitglied verknüpft.");
                if (lastDay.AddDays(-club.Value.Auditors.ReminderDays) <= today && !person.Any(x => x.StartsOn > t.StartsOn)) endingSoon.Add(t.PersonKey);
                if (ChangeHint(AuditorRules.ConsecutiveTerms(t, person, assemblies), club.Value.Auditors.ChangeHintAfterTerms, endingSoon.Contains(t.PersonKey)) is { } change) hints.Add(change);
            }
            terms.Add(new(t.Id, t.MemberId, AuditorDirectory.Name(t, names), t.Email, t.Appointment.ToString(), t.AppointedOn,
                t.ResolutionId, t.ResolutionId is { } rid ? resolutions.GetValueOrDefault(rid) : null, t.RecordedLater, t.StartsOn, t.PlannedEnd, lastDay,
                t.FirstFiscalYear, AuditorRules.LastYear(t, assemblies), t.EndedOn, t.EndNote, t.StartsOn > today ? "Future" : inForce ? "Current" : "Ended",
                t.ReminderSentAt, t.RoleGrantedAt, t.RoleGrantedBy, t.RoleWithdrawnAt, t.RoleWithdrawnBy,
                RoleSuggestion(t, person, inForce, conflict is not null, today, assemblies), hints,
                !reportYears.Any(y => y >= t.FirstFiscalYear && y <= t.LastFiscalYear)));
        }

        var warnings = new List<string>();
        if (valid.Count < AuditorRules.Minimum)
            warnings.Add($"Es gibt {(valid.Count == 0 ? "keine gültigen" : "nur eine/n gültige/n")} Rechnungsprüfer/innen; das Vereinsgesetz verlangt mindestens zwei (§ 5 Abs. 5 VerG). "
                + "Die Generalversammlung wählt sie; bis dahin kann das Präsidium jemanden per Beschluss auswählen.");
        else if (valid.Count - endingSoon.Intersect(valid).Count() < AuditorRules.Minimum)
            warnings.Add("Funktionsperioden von Rechnungsprüfer/innen enden bald. Bitte die Wahl auf die Tagesordnung der nächsten Generalversammlung setzen.");
        var lastYear = await audits.OverviewAsync(today.Year - 1, ct);
        foreach (var d in await audits.OverdueAsync(ct))
        {
            if (d.StatementOverdue(today)) warnings.Add($"Die Einnahmen-Ausgaben-Rechnung {d.Year} war bis {d.StatementDue:dd.MM.yyyy} fällig (§ 21 VerG).");
            if (d.AuditOverdue(today)) warnings.Add($"Die Rechnungsprüfung {d.Year} war bis {d.AuditDue:dd.MM.yyyy} fällig (§ 21 VerG).");
        }
        if (terms.Any(t => t.RoleSuggestion is not null)) warnings.Add("Rollen von Rechnungsprüfer/innen sind im Login-System zu vergeben oder zu entziehen.");
        return new(AuditorRules.Minimum, valid.Count, club.Value.Auditors.TermYears, warnings, lastYear, terms);
    }

    /// <summary>One suggestion per person, at their running or latest term, until somebody noted the change.</summary>
    private static string? RoleSuggestion(AuditorTerm t, List<AuditorTerm> person, bool inForce, bool conflict, DateOnly today, IReadOnlyCollection<DateOnly> assemblies)
    {
        var granted = person.Max(x => x.RoleGrantedAt);
        var withdrawn = person.Max(x => x.RoleWithdrawnAt);
        var hasRole = granted is not null && (withdrawn is null || withdrawn < granted);
        if (inForce) return conflict ? hasRole ? "withdraw" : null : hasRole ? null : "grant";
        var latest = person.Where(x => x.StartsOn <= today).MaxBy(x => x.StartsOn);
        if (t.Id != latest?.Id || person.Any(x => AuditorRules.InForce(x, today, assemblies))) return null;
        // The role may exist without a note, so an ended term is listed until somebody notes the withdrawal.
        return hasRole || withdrawn is null ? "withdraw" : null;
    }

    private async Task<string?> ConflictAsync(AuditorTerm t, CancellationToken ct)
    {
        if (t.MemberId is { } id)
            return await db.Members.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct) is { } m ? AuditorIndependence.FunctionConflict(m) : null;
        return t.Email is { } email && await AuditorIndependence.PraesidiumAddressAsync(db, email, ct)
            ? "Die E-Mail-Adresse gehört zu einem Präsidiumsmitglied." : null;
    }

    /// <param name="endsSoon">The next election is near, so the hint already comes in the last of the configured terms.</param>
    public static string? ChangeHint(int consecutive, int after, bool endsSoon = false) => after > 0 && (endsSoon ? consecutive >= after : consecutive > after)
        ? $"Das ist die {consecutive}. gewählte Funktionsperiode in Folge. Ein Wechsel ist nicht vorgeschrieben, kann aber sinnvoll sein." : null;

    /// <summary>GDPR Art. 15/20 for an external person: all their terms with mails and history. Members use their own export.</summary>
    public async Task<object> ExportAsync(Guid id, CancellationToken ct = default)
    {
        var t = await FindAsync(id, ct);
        if (t.MemberId is not null) throw new DomainException("Mitglieder finden ihre Daten unter „Mein Bereich“.");
        var terms = await db.AuditorTerms.AsNoTracking().Where(x => x.MemberId == null && x.Email == t.Email).OrderBy(x => x.StartsOn).ToListAsync(ct);
        var ids = terms.Select(x => x.Id).ToList();
        // Mails and accounts are only known by the address; if somebody else uses it too, they might be about that person.
        var name = t.Name ?? "";
        var shared = await db.Members.AnyAsync(m => m.Email.ToLower() == t.Email, ct)
            || (await Privacy.PersonalData.FindAsync(db, [t.Email], terms.Select(x => x.Name ?? "").ToList(), ct)).Others.Count > 0;
        var mails = shared ? [] : await db.SentMails.AsNoTracking().Where(m => m.To.ToLower() == t.Email).OrderBy(m => m.At).ToListAsync(ct);
        var links = shared ? [] : await db.AccountLinks.AsNoTracking().Where(l => l.Email.ToLower() == t.Email).ToListAsync(ct);
        var history = await db.AuditEntries.AsNoTracking().Where(a => ids.Contains(a.EntityId)).OrderBy(a => a.Id).ToListAsync(ct);
        return new
        {
            exportedAt = clock.GetUtcNow(),
            controller = club.Value.Name,
            person = new { t.Name, t.Email },
            auditorTerms = terms.Select(Describe),
            auditReports = await Privacy.PersonalData.AuditReportsAsync(db, [name], ct),
            accountLinks = links.Select(l => new { l.Username, l.Email, Status = l.Status.ToString(), l.RequestedAt, l.DecidedAt }),
            sentMails = mails.Select(m => new { m.At, m.To, m.Subject, m.Kind }),
            history = history.Select(a => new { a.At, a.Actor, a.Entity, a.Action, changes = JsonSerializer.Deserialize<JsonElement>(a.Changes) }),
        };
    }

    /// <summary>A term as it appears in a GDPR export.</summary>
    internal static object Describe(AuditorTerm t) => new
    {
        t.Id, t.Name, t.Email, Appointment = t.Appointment.ToString(), t.AppointedOn, t.ResolutionId, t.RecordedLater, t.StartsOn, t.PlannedEnd,
        t.FirstFiscalYear, t.LastFiscalYear, t.EndedOn, t.EndNote, t.RecordedAt, t.RecordedBy, t.ReminderSentAt,
        t.RoleGrantedAt, t.RoleGrantedBy, t.RoleWithdrawnAt, t.RoleWithdrawnBy,
    };

    private async Task<AuditorTerm> FindAsync(Guid id, CancellationToken ct) =>
        await db.AuditorTerms.FirstOrDefaultAsync(t => t.Id == id && t.AnonymisedAt == null, ct) ?? throw new DomainException("Funktionsperiode nicht gefunden.");

    /// <summary>Terms are recorded one at a time, so two people cannot enter overlapping ones.</summary>
    private Task LockAsync(CancellationToken ct) => LockAsync(db, ct);

    internal static Task LockAsync(VereinsDb db, CancellationToken ct) => db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockKey})", ct);

    private static string? NormalizeEmail(string? email) =>
        MailboxAddress.TryParse(email?.Trim(), out var parsed) && parsed.Address.IndexOf('@') > 0 && !parsed.Address.EndsWith('@') && parsed.Address.Length <= 200
            ? parsed.Address.ToLowerInvariant() : null;
}
