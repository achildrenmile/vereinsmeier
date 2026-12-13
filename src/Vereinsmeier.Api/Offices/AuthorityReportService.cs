using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Offices;

/// <param name="OfficeTermId">For a representative who was not reported on its own, or one who left.</param>
/// <param name="ResolutionId">For changed statutes.</param>
public sealed record AuthorityReportInput(AuthorityReportKind Kind, Guid? OfficeTermId, Guid? ResolutionId);

/// <param name="BirthDate">Null: the one from the member record.</param>
/// <param name="Address">Empty: the one from the member record.</param>
public sealed record ReportDetailsInput(string? BirthPlace, DateOnly? BirthDate, string? Address);

/// <param name="MissingSupplied">Details the app does not have were given to the authority directly.</param>
public sealed record ReportDoneInput(DateOnly ReportedOn, ReportChannel Channel, string? Confirmation, bool MissingSupplied = false);

public sealed record ReportNotNeededInput(string? Reason);

public sealed record StatutesUsableInput(DateOnly From);

/// <param name="NotReportedYet">Only for the first entry: the address is new and the authority does not know it. Later changes are always reported.</param>
public sealed record ServiceAddressInput(string? Address, DateOnly? ValidFrom, bool NotReportedYet = false);

public sealed record ServiceAddressDto(string Address, DateOnly? ValidFrom, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <param name="Missing">Required details the app does not have, in German.</param>
/// <param name="MemberAddress">From the member record; <paramref name="Address"/> replaces it.</param>
public sealed record AuthorityReportDto(
    Guid Id, string Kind, string Status, string Title, string? Function, string? PersonName, DateOnly EventOn, DateOnly? EffectiveOn, DateOnly? DueOn, bool Overdue, bool Voluntary,
    string? BirthPlace, DateOnly? BirthDate, string? Address, DateOnly? MemberBirthDate, string? MemberAddress, List<string> Missing, List<string> Hints, bool CanReopen,
    DateOnly? ReportedOn, string? Channel, string? Confirmation, string? NoReportReason, DateOnly? StatutesUsableFrom,
    DateTimeOffset CreatedAt, string CreatedBy, DateTimeOffset? ClosedAt, string? ClosedBy, DateOnly? DetailsDeletedOn);

public sealed record StatutesCandidate(Guid ResolutionId, string Label);

/// <param name="StatutesCandidates">Adopted resolutions of the general assembly whose title sounds like changed statutes and that have no report.</param>
public sealed record AuthorityReportOverviewDto(List<AuthorityReportDto> Reports, ServiceAddressDto? ServiceAddress, bool RegisterNumberMissing, List<StatutesCandidate> StatutesCandidates, int DetailMonths);

/// <summary>UC-G-02: prepares reports to the association authority and reminds. A person sends them and records that.</summary>
public sealed class AuthorityReportService(VereinsDb db, OfficeDirectory directory, IOptions<ClubOptions> club, ICurrentActor actor, TimeProvider clock)
{
    private sealed record Source(AuthorityReport Report, Member? Member, string? ResolutionLabel, string? ClubAddress);

    private DateOnly Today => directory.Today;

    public static AuthorityReport ForTerm(OfficeTerm t, AuthorityReportKind kind, DateTimeOffset now, string by)
    {
        var departure = kind == AuthorityReportKind.Departure;
        var on = departure ? t.EndedOn!.Value : t.AppointedOn;
        return new()
        {
            Kind = kind, OfficeTermId = t.Id, Function = t.Function, EventOn = on, EffectiveOn = departure ? on : t.StartsOn,
            DueOn = AuthorityDeadlines.DueFor(kind, on), CreatedAt = now, CreatedBy = by,
        };
    }

    public static AuthorityReport ForStatutes(Resolution r, DateTimeOffset now, string by) =>
        new() { Kind = AuthorityReportKind.Statutes, ResolutionId = r.Id, EventOn = r.Date, CreatedAt = now, CreatedBy = by };

    private async Task<T> LockedAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OfficeService.LockAsync(db, ct);
        var result = await work();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private Task ChangeAsync(Guid id, Func<AuthorityReport, Task> change, CancellationToken ct) => LockedAsync(async () =>
    {
        await change(await db.AuthorityReports.FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw new DomainException("Meldung nicht gefunden."));
        return true;
    }, ct);

    public async Task<AuthorityReportOverviewDto> OverviewAsync(CancellationToken ct = default)
    {
        var reports = await db.AuthorityReports.AsNoTracking().ToListAsync(ct);
        var address = await db.ClubServiceAddresses.AsNoTracking().SingleOrDefaultAsync(ct);
        var termIds = reports.Select(r => r.OfficeTermId).OfType<Guid>().ToList();
        var memberOf = await db.OfficeTerms.AsNoTracking().Where(t => termIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.MemberId, ct);
        var memberIds = memberOf.Values.Distinct().ToList();
        var members = await db.Members.AsNoTracking().Where(m => memberIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var resolutionIds = reports.Select(r => r.ResolutionId).OfType<Guid>().ToList();
        var labels = await db.Resolutions.AsNoTracking().Where(r => resolutionIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => $"{r.Label} – {r.Title}", ct);
        var candidates = await db.Resolutions.AsNoTracking().Where(r => r.Body == ResolutionBody.GeneralAssembly && r.Outcome == ResolutionOutcome.Adopted
                && EF.Functions.ILike(r.Title, "%statut%") && !resolutionIds.Contains(r.Id)).OrderByDescending(r => r.Date).ToListAsync(ct);
        return new(
            reports.OrderBy(r => r.Status != AuthorityReportStatus.Open).ThenBy(r => r.Status == AuthorityReportStatus.Open ? r.DueOn ?? DateOnly.MaxValue : DateOnly.MinValue)
                .ThenByDescending(r => r.EventOn).ThenBy(r => r.CreatedAt)
                .Select(r => Dto(new(r, r.OfficeTermId is { } t && memberOf.TryGetValue(t, out var m) ? members.GetValueOrDefault(m) : null,
                    r.ResolutionId is { } rid ? labels.GetValueOrDefault(rid) : null, address?.Address))).ToList(),
            address is null ? null : new(address.Address, address.ValidFrom, address.UpdatedAt, address.UpdatedBy),
            string.IsNullOrWhiteSpace(club.Value.Offices.RegisterNumber),
            candidates.Select(r => new StatutesCandidate(r.Id, $"{r.Label} – {r.Title}")).ToList(), club.Value.Offices.ReportDetailMonths);
    }

    /// <summary>Adds a report that was not created on its own: a term recorded later, a departure, changed statutes.</summary>
    public Task<Guid> CreateAsync(AuthorityReportInput input, CancellationToken ct = default) => LockedAsync(async () =>
    {
        AuthorityReport report;
        if (input.Kind == AuthorityReportKind.Statutes)
        {
            var r = input.ResolutionId is { } rid ? await ResolutionLookup.FindAsync(db, rid, ResolutionUse.HistoricalSource, ct) : null;
            MemberLifecycleRules.RequireAdoptedResolution(r, ResolutionBody.GeneralAssembly, "Die Änderung der Statuten");
            if (await db.AuthorityReports.AnyAsync(x => x.ResolutionId == r!.Id, ct)) throw new DomainException("Für diesen Beschluss gibt es schon eine Meldung.");
            report = ForStatutes(r!, clock.GetUtcNow(), actor.Name);
        }
        else if (input.Kind is AuthorityReportKind.Representative or AuthorityReportKind.Departure)
        {
            var t = (input.OfficeTermId is { } tid ? await db.OfficeTerms.FindAsync([tid], ct) : null) ?? throw new DomainException("Funktionsperiode nicht gefunden.");
            if (await db.AuthorityReports.AnyAsync(x => x.OfficeTermId == t.Id && x.Kind == input.Kind, ct)) throw new DomainException("Für diese Funktionsperiode gibt es schon eine Meldung.");
            if (!await db.Members.AnyAsync(m => m.Id == t.MemberId && m.AnonymisedAt == null, ct)) throw new DomainException("Die Person ist schon anonymisiert.");
            if (input.Kind == AuthorityReportKind.Representative && t.EndedOn <= Today) throw new DomainException("Diese Funktionsperiode ist schon beendet.");
            if (input.Kind == AuthorityReportKind.Departure && !(t.EndedOn <= Today)) throw new DomainException("Diese Funktionsperiode ist noch nicht beendet.");
            report = ForTerm(t, input.Kind, clock.GetUtcNow(), actor.Name);
        }
        else throw new DomainException("Eine neue Zustellanschrift wird bei der Anschrift des Vereins eingetragen.");
        db.AuthorityReports.Add(report);
        return report.Id;
    }, ct);

    public Task DetailsAsync(Guid id, ReportDetailsInput input, CancellationToken ct = default) => ChangeAsync(id, r =>
    {
        RequireOpen(r);
        if (r.Kind != AuthorityReportKind.Representative) throw new DomainException("Diese Meldung braucht keine Angaben zur Person.");
        if (input.BirthDate is { } birth && (birth >= Today || birth < Today.AddYears(-130))) throw new DomainException("Das Geburtsdatum ist ungültig.");
        r.BirthPlace = Input.Optional(input.BirthPlace, "Geburtsort", 200);
        r.BirthDate = input.BirthDate;
        r.Address = Input.Optional(input.Address, "Zustellanschrift", 500);
        // Later corrections do not prolong the period.
        r.DetailsSavedAt = r.BirthPlace is null && r.BirthDate is null && r.Address is null ? null : r.DetailsSavedAt ?? clock.GetUtcNow();
        return Task.CompletedTask;
    }, ct);

    /// <summary>A person reported it outside the app. Place of birth, birth date and address are deleted at once.</summary>
    public Task DoneAsync(Guid id, ReportDoneInput input, CancellationToken ct = default) => ChangeAsync(id, async r =>
    {
        RequireOpen(r);
        if (!Enum.IsDefined(input.Channel)) throw new DomainException("Bitte den Weg der Meldung wählen.");
        if (input.ReportedOn > Today) throw new DomainException("Das Datum der Meldung liegt in der Zukunft.");
        if (input.ReportedOn < r.EventOn) throw new DomainException($"Die Meldung kann nicht vor dem {ClubTime.Text(r.EventOn)} erfolgt sein.");
        var source = await SourceAsync(r, ct);
        if (!input.MissingSupplied && Missing(source) is { Count: > 0 } missing)
            throw new DomainException($"Es fehlen noch Angaben: {string.Join(", ", missing)}. Bitte ergänzen oder bestätigen, dass sie der Behörde direkt mitgeteilt wurden.");
        (r.ReportedOn, r.Channel, r.Confirmation) = (input.ReportedOn, input.Channel, Input.Optional(input.Confirmation, "Bestätigung", 500));
        Close(source, AuthorityReportStatus.Done);
    }, ct);

    public Task NotNeededAsync(Guid id, string? reason, CancellationToken ct = default) => ChangeAsync(id, async r =>
    {
        RequireOpen(r);
        r.NoReportReason = Input.Optional(reason, "Begründung", 1000) ?? throw new DomainException("Ohne Meldung ist eine Begründung nötig.");
        Close(await SourceAsync(r, ct), AuthorityReportStatus.NotNeeded);
    }, ct);

    private void Close(Source s, AuthorityReportStatus status)
    {
        var r = s.Report;
        r.Status = status;
        r.PersonName = s.Member is { AnonymisedAt: null } m ? m.FullName : null;
        (r.ClosedAt, r.ClosedBy) = (clock.GetUtcNow(), actor.Name);
        r.ForgetDetails();
    }

    /// <summary>Takes back a wrong entry. The deadline stays; deleted details have to be entered again.</summary>
    public Task ReopenAsync(Guid id, CancellationToken ct = default) => ChangeAsync(id, async r =>
    {
        if (r.Status == AuthorityReportStatus.Open) throw new DomainException("Diese Meldung ist noch offen.");
        if ((await SourceAsync(r, ct)).Member is { AnonymisedAt: not null }) throw new DomainException("Die Person ist schon anonymisiert.");
        if (r.Kind == AuthorityReportKind.ServiceAddress && await db.AuthorityReports.AnyAsync(x => x.Kind == r.Kind && x.Status == AuthorityReportStatus.Open, ct))
            throw new DomainException("Für die Zustellanschrift gibt es schon eine offene Meldung.");
        r.Status = AuthorityReportStatus.Open;
        (r.PersonName, r.ReportedOn, r.Channel, r.Confirmation, r.NoReportReason, r.StatutesUsableFrom, r.ClosedAt, r.ClosedBy) = (null, null, null, null, null, null, null, null);
        (r.FirstReminderSentAt, r.SecondReminderSentAt) = (null, null);
    }, ct);

    /// <summary>The authority allowed the activity, or the waiting period passed; a person found that out.</summary>
    public Task StatutesUsableAsync(Guid id, DateOnly from, CancellationToken ct = default) => ChangeAsync(id, r =>
    {
        if (r.Kind != AuthorityReportKind.Statutes) throw new DomainException("Das gilt nur für geänderte Statuten.");
        if (r is not { Status: AuthorityReportStatus.Done, ReportedOn: { } reported }) throw new DomainException("Bitte zuerst die Meldung an die Behörde eintragen.");
        if (from < reported || from > Today) throw new DomainException("Das Datum muss zwischen der Meldung und heute liegen.");
        r.StatutesUsableFrom = from;
        return Task.CompletedTask;
    }, ct);

    /// <summary>Stores the address for service of the club. A change has to be reported within four weeks.</summary>
    public Task SetServiceAddressAsync(ServiceAddressInput input, CancellationToken ct = default) => LockedAsync(async () =>
    {
        var text = Input.Required(input.Address, "Die Zustellanschrift", 500);
        var current = await db.ClubServiceAddresses.SingleOrDefaultAsync(ct);
        if (current?.Address == text) throw new DomainException("Das ist schon die eingetragene Zustellanschrift.");
        var report = current is not null || input.NotReportedYet;
        if (input.ValidFrom > Today) throw new DomainException("Das Datum liegt in der Zukunft. Bitte die Anschrift erst eintragen, wenn sie gilt.");
        if (input.ValidFrom < Today.AddYears(-100)) throw new DomainException("Das Datum liegt zu weit zurück.");
        if (input.ValidFrom is null && report) throw new DomainException("Bitte angeben, seit wann die neue Anschrift gilt.");
        if (current?.ValidFrom > input.ValidFrom) throw new DomainException($"Die bisherige Anschrift gilt seit {ClubTime.Text(current.ValidFrom.Value)}; die neue kann nicht früher gelten.");
        if (current is null) db.ClubServiceAddresses.Add(current = new ClubServiceAddress());
        (current.Address, current.ValidFrom, current.UpdatedAt, current.UpdatedBy) = (text, input.ValidFrom, clock.GetUtcNow(), actor.Name);
        if (!report) return true;
        var on = input.ValidFrom!.Value;
        // A second change before the first one was reported: one report with the new address, the earlier deadline stays.
        if (await db.AuthorityReports.FirstOrDefaultAsync(r => r.Kind == AuthorityReportKind.ServiceAddress && r.Status == AuthorityReportStatus.Open, ct) is { } open) open.EffectiveOn = on;
        else db.AuthorityReports.Add(new AuthorityReport
        {
            Kind = AuthorityReportKind.ServiceAddress, EventOn = on, EffectiveOn = on, DueOn = AuthorityDeadlines.DueFor(AuthorityReportKind.ServiceAddress, on),
            CreatedAt = clock.GetUtcNow(), CreatedBy = actor.Name,
        });
        return true;
    }, ct);

    /// <summary>Text to copy. Only for an open report: afterwards the details are gone.</summary>
    public async Task<string> TextAsync(Guid id, CancellationToken ct = default)
    {
        var s = await OpenAsync(id, ct);
        var t = new StringBuilder();
        if (DraftNote(s) is { } draft) t.Append(draft).Append("\n\n");
        t.Append("An die zuständige Vereinsbehörde\n\n").Append(Title(s.Report)).Append("\n\n").Append(Intro(s)).Append("\n\n");
        foreach (var (label, value) in Rows(s)) t.Append(label).Append(": ").Append(value.Replace("\n", ", ")).Append('\n');
        return t.Append('\n').Append(Closing(s.Report)).ToString();
    }

    public async Task<byte[]> PdfAsync(Guid id, CancellationToken ct = default)
    {
        var s = await OpenAsync(id, ct);
        var (doc, section) = ReportLayout.Create(Title(s.Report), club.Value, $"An die zuständige Vereinsbehörde · Stand {ClubTime.Text(Today)}");
        if (DraftNote(s) is { } draft) ReportLayout.Text(section, draft, bold: true);
        ReportLayout.Text(section, Intro(s));
        var table = ReportLayout.Table(section, ("Angabe", 6, false), ("Wert", 10.5, false));
        foreach (var (label, value) in Rows(s)) ReportLayout.Row(table, false, label, value);
        ReportLayout.Text(section, "\n" + Closing(s.Report));
        ReportLayout.Text(section, "\n\n____________________________________\nDatum, Unterschrift");
        return ReportLayout.Render(doc);
    }

    /// <summary>What the dashboard shows: overdue reports every day, the others from the first reminder on.</summary>
    public async Task<List<string>> WarningsAsync(CancellationToken ct = default)
    {
        var today = Today;
        var result = new List<string>();
        var open = await db.AuthorityReports.AsNoTracking().Where(r => r.Status == AuthorityReportStatus.Open || r.Kind == AuthorityReportKind.Statutes).OrderBy(r => r.DueOn).ToListAsync(ct);
        foreach (var r in open)
        {
            var what = Title(r) + (r.Function is null ? "" : $" ({r.Function})");
            if (AuthorityDeadlines.Overdue(r, today)) result.Add($"{what}: Die Frist ist am {ClubTime.Text(r.DueOn!.Value)} abgelaufen. Bitte sofort melden.");
            else if (r is { Status: AuthorityReportStatus.Open, DueOn: { } due }) result.Add($"{what}: Meldung an die Vereinsbehörde offen, Frist {ClubTime.Text(due)}.");
            else if (r is { Kind: AuthorityReportKind.Departure, Status: AuthorityReportStatus.Open }) result.Add($"{what}: Freiwillige Meldung offen. {DepartureHint}");
            else if (r.Kind == AuthorityReportKind.Statutes && r.Status == AuthorityReportStatus.Open) result.Add($"{what}: Meldung an die Vereinsbehörde offen. {StatutesWarning}");
            else if (r is { Kind: AuthorityReportKind.Statutes, Status: AuthorityReportStatus.Done, StatutesUsableFrom: null }) result.Add($"{what}: Gemeldet. {StatutesWarning}");
        }
        return result;
    }

    public const string StatutesWarning =
        "Der Verein darf auf Grundlage der geänderten Statuten erst tätig werden, wenn die Behörde das erlaubt hat oder die gesetzliche Wartefrist abgelaufen ist (§ 14 Abs. 1 VerG).";

    public const string DepartureHint = "Bitte melden oder ohne Meldung abschließen; bis dahin werden die Daten der Person nicht gelöscht.";

    public static string Title(AuthorityReport r) => Title(r.Kind);

    public static string Title(AuthorityReportKind kind) => kind switch
    {
        AuthorityReportKind.Representative => "Bekanntgabe eines organschaftlichen Vertreters",
        AuthorityReportKind.ServiceAddress => "Bekanntgabe der Zustellanschrift des Vereins",
        AuthorityReportKind.Statutes => "Anzeige einer Statutenänderung",
        _ => "Mitteilung über das Ausscheiden eines organschaftlichen Vertreters",
    };

    private static string Intro(Source s) => s.Report.Kind switch
    {
        AuthorityReportKind.Representative => "Der Verein gibt gemäß § 14 Abs. 2 Vereinsgesetz 2002 die folgende organschaftliche Vertretung bekannt:",
        AuthorityReportKind.ServiceAddress => "Der Verein gibt gemäß § 14 Abs. 3 Vereinsgesetz 2002 seine neue Zustellanschrift bekannt:",
        AuthorityReportKind.Statutes => "Der Verein zeigt gemäß § 14 Abs. 1 Vereinsgesetz 2002 die Änderung seiner Statuten an:",
        _ => "Der Verein teilt mit, dass die folgende Person ihre Funktion nicht mehr ausübt:",
    };

    private static string Closing(AuthorityReport r) => r.Kind == AuthorityReportKind.Statutes
        ? "Beilage: geänderte Statuten (ein Exemplar)\n\nMit freundlichen Grüßen"
        : "Mit freundlichen Grüßen";

    private static string? DraftNote(Source s) => Missing(s) is { Count: > 0 } missing ? $"ENTWURF – unvollständig, es fehlt: {string.Join(", ", missing)}" : null;

    private const string Open = "[fehlt]";

    private List<(string Label, string Value)> Rows(Source s)
    {
        var r = s.Report;
        static string Day(DateOnly? d) => d is { } x ? ClubTime.Text(x) : Open;
        var rows = new List<(string, string)> { ("Verein", club.Value.Name), ("ZVR-Zahl", club.Value.Offices.RegisterNumber ?? Open) };
        switch (r.Kind)
        {
            case AuthorityReportKind.Representative:
                rows.AddRange([("Statutengemäße Funktion", r.Function ?? Open), ("Name", s.Member?.FullName ?? Open), ("Geburtsdatum", Day(BirthDate(s))), ("Geburtsort", r.BirthPlace ?? Open),
                    ("Für Zustellungen maßgebliche Anschrift", Address(s) ?? Open), ("Bestellt am", Day(r.EventOn)), ("Beginn der Vertretungsbefugnis", Day(r.EffectiveOn))]);
                break;
            case AuthorityReportKind.ServiceAddress:
                rows.AddRange([("Neue Zustellanschrift", s.ClubAddress ?? Open), ("Gültig seit", Day(r.EffectiveOn))]);
                break;
            case AuthorityReportKind.Statutes:
                rows.AddRange([("Beschluss der Generalversammlung", s.ResolutionLabel ?? Open), ("Beschlossen am", Day(r.EventOn))]);
                break;
            default:
                rows.AddRange([("Statutengemäße Funktion", r.Function ?? Open), ("Name", s.Member?.FullName ?? Open), ("Ende der Funktion", Day(r.EventOn))]);
                break;
        }
        return rows;
    }

    private static DateOnly? BirthDate(Source s) => s.Report.BirthDate ?? s.Member?.BirthDate;

    private static string? Address(Source s) => s.Report.Address ?? MemberAddress(s.Member);

    /// <summary>Only a complete address is usable for service.</summary>
    internal static string? MemberAddress(Member? m) =>
        m is null || new[] { m.Street, m.PostalCode, m.City }.Any(string.IsNullOrWhiteSpace) ? null : $"{m.Street!.Trim()}\n{m.PostalCode!.Trim()} {m.City!.Trim()}";

    /// <summary>§ 14 (2) VerG: function, name, birth date, place of birth, address for service and start of the power of representation.</summary>
    private static List<string> Missing(Source s)
    {
        var r = s.Report;
        var missing = new List<string>();
        if (r.Kind == AuthorityReportKind.Representative)
        {
            if (BirthDate(s) is null) missing.Add("Geburtsdatum");
            if (r.BirthPlace is null) missing.Add("Geburtsort");
            if (Address(s) is null) missing.Add("Zustellanschrift");
        }
        if (r.Kind == AuthorityReportKind.ServiceAddress && s.ClubAddress is null) missing.Add("Zustellanschrift des Vereins");
        return missing;
    }

    private async Task<Source> SourceAsync(AuthorityReport r, CancellationToken ct)
    {
        var member = r.OfficeTermId is { } tid
            ? await db.OfficeTerms.Where(t => t.Id == tid).Join(db.Members.AsNoTracking(), t => t.MemberId, m => m.Id, (_, m) => m).FirstOrDefaultAsync(ct) : null;
        var resolution = r.ResolutionId is { } rid ? await db.Resolutions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == rid, ct) : null;
        var address = await db.ClubServiceAddresses.AsNoTracking().Select(a => a.Address).SingleOrDefaultAsync(ct);
        return new(r, member, resolution is null ? null : $"{resolution.Label} – {resolution.Title}", address);
    }

    private async Task<Source> OpenAsync(Guid id, CancellationToken ct)
    {
        var r = await db.AuthorityReports.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new DomainException("Meldung nicht gefunden.");
        RequireOpen(r);
        return await SourceAsync(r, ct);
    }

    private static void RequireOpen(AuthorityReport r)
    {
        if (r.Status != AuthorityReportStatus.Open) throw new DomainException("Diese Meldung ist schon erledigt. Die Angaben zur Person sind gelöscht.");
    }

    private AuthorityReportDto Dto(Source s)
    {
        var r = s.Report;
        var open = r.Status == AuthorityReportStatus.Open;
        var anonymised = s.Member is { AnonymisedAt: not null };
        var hints = new List<string>();
        if (r.Kind == AuthorityReportKind.Statutes && r.StatutesUsableFrom is null && r.Status != AuthorityReportStatus.NotNeeded) hints.Add(StatutesWarning);
        if (open && r.Kind == AuthorityReportKind.Departure) hints.Add("Freiwillig: Das Vereinsgesetz nennt für das Ausscheiden ohne Nachfolge keine eigene Frist.");
        return new(r.Id, r.Kind.ToString(), r.Status.ToString(), r.Kind == AuthorityReportKind.Statutes && s.ResolutionLabel is { } label ? $"{Title(r)}: {label}" : Title(r), r.Function,
            open ? s.Member?.FullName : r.PersonName ?? (anonymised ? RetentionService.AnonymisedName : null), r.EventOn, r.EffectiveOn, r.DueOn,
            AuthorityDeadlines.Overdue(r, Today), r.Kind == AuthorityReportKind.Departure, r.BirthPlace, r.BirthDate, r.Address,
            open ? s.Member?.BirthDate : null, open ? MemberAddress(s.Member) : null, open ? Missing(s) : [], hints, !open && !anonymised,
            r.ReportedOn, r.Channel?.ToString(), r.Confirmation, r.NoReportReason, r.StatutesUsableFrom, r.CreatedAt, r.CreatedBy, r.ClosedAt, r.ClosedBy,
            AuthorityDeadlines.DetailsDeletedOn(r, club.Value.Offices.ReportDetailMonths));
    }
}
