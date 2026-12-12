using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Cash;

public sealed record FindingInput(string Text, Guid? CashEntryId);

public sealed record FindingResponseInput(string Response);

/// <param name="RefreshAuditors">Existing report: take the names from the auditor terms again instead of keeping the stored ones.</param>
public sealed record AuditReportInput(DateOnly Date, string Result, DischargeRecommendation Recommendation, string? Remarks, bool RefreshAuditors = false);

/// <param name="Auditors">Auditors whose term covers the year.</param>
/// <param name="ReportNote">Why the saved report may not match the final bookings; null: nothing to note.</param>
/// <param name="WriteRefusal">Why the calling auditor cannot write findings and the report of this year.</param>
public sealed record AuditOverviewDto(int Year, List<string> Auditors, DateOnly StatementDue, DateOnly? StatementOn, bool StatementOverdue,
    DateOnly AuditDue, DateOnly? AuditedOn, bool AuditOverdue, string? ReportNote = null, string? WriteRefusal = null);

public sealed record FindingEntry(DateOnly Date, decimal Amount, string Category, string? Counterparty, string Text);

public sealed record FindingDto(Guid Id, int Year, string Text, Guid? CashEntryId, FindingEntry? Entry, FindingStatus Status,
    string CreatedBy, DateTimeOffset CreatedAt, string? Response, string? RespondedBy, DateTimeOffset? RespondedAt,
    string? ResolvedBy, DateTimeOffset? ResolvedAt);

/// <summary>
/// Audit by the Rechnungsprüfer (UC-K-04). Works on closed years as well: the lock applies to bookings, not to the audit.
/// Who may call what is decided by the endpoint policies (auditors write findings and report, Kassier/Präsidium answer).
/// </summary>
public sealed class AuditService(VereinsDb db, ICurrentActor actor, TimeProvider clock)
{
    private const int MaxText = 4000;

    public async Task<List<FindingDto>> FindingsAsync(int year, CancellationToken ct = default)
    {
        var findings = await db.AuditFindings.AsNoTracking().Where(f => f.Year == year).OrderBy(f => f.CreatedAt).ToListAsync(ct);
        var ids = findings.Where(f => f.CashEntryId != null).Select(f => f.CashEntryId!.Value).Distinct().ToList();
        var entries = await db.CashEntries.AsNoTracking().Where(e => ids.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, e => new FindingEntry(e.Date, e.Amount, e.Category, e.Counterparty, e.Text), ct);
        return findings.Select(f => ToDto(f, f.CashEntryId is { } id ? entries.GetValueOrDefault(id) : null)).ToList();
    }

    public async Task<FindingDto> AddFindingAsync(int year, FindingInput input, CancellationToken ct = default)
    {
        var text = Required(input.Text, "Bitte den Befund beschreiben.");
        var entry = await EntryAsync(year, input.CashEntryId, ct);
        var f = new AuditFinding
        {
            Year = year, Text = text, CashEntryId = input.CashEntryId, Status = FindingStatus.Open,
            CreatedBy = actor.Name, CreatedAt = clock.GetUtcNow(),
        };
        db.AuditFindings.Add(f);
        await db.SaveChangesAsync(ct);
        return ToDto(f, entry);
    }

    /// <summary>Auditors may reword an open finding; a resolved one is final unless reopened.</summary>
    public async Task<FindingDto> EditFindingAsync(Guid id, FindingInput input, CancellationToken ct = default)
    {
        var f = await FindAsync(id, ct);
        if (f.Status == FindingStatus.Resolved) throw new DomainException("Erledigte Befunde können nicht mehr geändert werden.");
        var entry = await EntryAsync(f.Year, input.CashEntryId, ct);
        f.Text = Required(input.Text, "Bitte den Befund beschreiben.");
        f.CashEntryId = input.CashEntryId;
        await db.SaveChangesAsync(ct);
        return ToDto(f, entry);
    }

    public async Task<FindingDto> RespondAsync(Guid id, string response, CancellationToken ct = default)
    {
        var f = await FindAsync(id, ct);
        if (f.Status == FindingStatus.Resolved) throw new DomainException("Der Befund ist bereits erledigt.");
        f.Response = Required(response, "Bitte eine Stellungnahme eingeben.");
        f.RespondedBy = actor.Name;
        f.RespondedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return ToDto(f, await EntryAsync(f.Year, f.CashEntryId, ct));
    }

    public async Task<FindingDto> SetStatusAsync(Guid id, FindingStatus status, CancellationToken ct = default)
    {
        var f = await FindAsync(id, ct);
        if (f.Status == status) throw new DomainException(status == FindingStatus.Resolved ? "Der Befund ist bereits erledigt." : "Der Befund ist bereits offen.");
        f.Status = status;
        f.ResolvedBy = status == FindingStatus.Resolved ? actor.Name : null;
        f.ResolvedAt = status == FindingStatus.Resolved ? clock.GetUtcNow() : null;
        await db.SaveChangesAsync(ct);
        return ToDto(f, await EntryAsync(f.Year, f.CashEntryId, ct));
    }

    public Task<AuditReport?> ReportAsync(int year, CancellationToken ct = default) =>
        db.AuditReports.AsNoTracking().FirstOrDefaultAsync(r => r.Year == year, ct);

    /// <summary>Auditors and deadlines of § 21 VerG. Closing the year counts as drawing up the statement.</summary>
    public async Task<AuditOverviewDto> OverviewAsync(int year, CancellationToken ct = default)
    {
        var directory = new AuditorDirectory(db, clock);
        var d = await DeadlinesAsync(db, year, ct);
        // A year without bookings was kept outside the app: its deadlines are shown, but nothing is called overdue.
        var kept = await db.CashEntries.AnyAsync(e => e.Date.Year == year, ct);
        return new(year, await directory.NamesAsync(year, ct), d.StatementDue, d.StatementOn, kept && d.StatementOverdue(directory.Today),
            d.AuditDue, d.AuditedOn, kept && d.AuditOverdue(directory.Today), await ReportNoteAsync(year, ct));
    }

    /// <summary>
    /// An audit is possible before the year is closed. The note stays with the report until it is saved again after the closing,
    /// because bookings may have changed in between.
    /// </summary>
    public async Task<string?> ReportNoteAsync(int year, CancellationToken ct = default)
    {
        if (await db.AuditReports.AsNoTracking().FirstOrDefaultAsync(r => r.Year == year, ct) is not { } report) return null;
        var saved = report.UpdatedAt ?? report.CreatedAt;
        var closedAt = await db.FiscalYears.Where(f => f.Year == year).Select(f => (DateTimeOffset?)f.ClosedAt).FirstOrDefaultAsync(ct);
        if (closedAt is null)
            return $"Das Rechnungsjahr {year} ist noch nicht abgeschlossen, obwohl es schon geprüft wurde. Buchungen und Summen können sich noch ändern. "
                + "Nach dem Abschluss müssen die Rechnungsprüfer/innen den Prüfbericht durchsehen und neu speichern.";
        return saved >= closedAt ? null
            : $"Der Prüfbericht wurde am {ClubTime.Text(saved)} gespeichert, das Rechnungsjahr {year} aber erst am {ClubTime.Text(closedAt.Value)} abgeschlossen. "
                + "Buchungen und Summen können sich dazwischen geändert haben. Die Rechnungsprüfer/innen müssen den Prüfbericht durchsehen und neu speichern.";
    }

    /// <summary>All past years with bookings whose statement or audit is still missing after its deadline, oldest first.</summary>
    public async Task<List<AuditDeadlines>> OverdueAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        var years = await db.CashEntries.Where(e => e.Date.Year < today.Year).Select(e => e.Date.Year).Distinct().OrderBy(y => y).ToListAsync(ct);
        var result = new List<AuditDeadlines>();
        foreach (var year in years)
            if (await DeadlinesAsync(db, year, ct) is var d && (d.StatementOverdue(today) || d.AuditOverdue(today))) result.Add(d);
        return result;
    }

    public static async Task<AuditDeadlines> DeadlinesAsync(VereinsDb db, int year, CancellationToken ct = default)
    {
        var closedAt = await db.FiscalYears.Where(f => f.Year == year).Select(f => (DateTimeOffset?)f.ClosedAt).FirstOrDefaultAsync(ct);
        var auditedOn = await db.AuditReports.Where(r => r.Year == year).Select(r => (DateOnly?)r.Date).FirstOrDefaultAsync(ct);
        return AuditDeadlines.For(year, closedAt is { } at ? ClubTime.Date(at) : null, auditedOn);
    }

    /// <summary>
    /// The auditors come from the terms that cover the year (UC-K-05) and are stored as text with the report, so later
    /// changes of terms or names do not alter it.
    /// </summary>
    private async Task<string> AuditorsAsync(int year, CancellationToken ct)
    {
        var names = await new AuditorDirectory(db, clock).NamesAsync(year, ct);
        return names.Count > 0 ? string.Join(", ", names)
            : throw new DomainException($"Für {year} ist keine Funktionsperiode von Rechnungsprüfer/innen erfasst. Bitte zuerst das Präsidium ersuchen, sie einzutragen.");
    }

    /// <summary>Creates or updates the audit report. The audit date cannot lie in the future or before the end of the audited year.</summary>
    public async Task<AuditReport> SaveReportAsync(int year, AuditReportInput input, CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        if (input.Date > today) throw new DomainException("Das Prüfdatum darf nicht in der Zukunft liegen.");
        if (input.Date <= new DateOnly(year, 12, 31)) throw new DomainException($"Das Prüfdatum muss nach dem Ende des Jahres {year} liegen.");
        var result = Required(input.Result, "Bitte das Prüfergebnis eingeben.");

        var report = await db.AuditReports.FirstOrDefaultAsync(r => r.Year == year, ct);
        if (report is null)
        {
            report = new AuditReport { Year = year, CreatedBy = actor.Name, CreatedAt = clock.GetUtcNow(), Auditors = await AuditorsAsync(year, ct) };
            db.AuditReports.Add(report);
        }
        else
        {
            if (input.RefreshAuditors) report.Auditors = await AuditorsAsync(year, ct);
            report.UpdatedBy = actor.Name;
            report.UpdatedAt = clock.GetUtcNow();
        }
        report.Date = input.Date;
        report.Result = result;
        report.Recommendation = input.Recommendation;
        report.Remarks = string.IsNullOrWhiteSpace(input.Remarks) ? null : input.Remarks.Trim();
        await db.SaveChangesAsync(ct);
        return report;
    }

    private async Task<AuditFinding> FindAsync(Guid id, CancellationToken ct) =>
        await db.AuditFindings.FindAsync([id], ct) ?? throw new DomainException("Befund nicht gefunden.");

    private async Task<FindingEntry?> EntryAsync(int year, Guid? id, CancellationToken ct)
    {
        if (id is null) return null;
        var e = await db.CashEntries.FindAsync([id.Value], ct) ?? throw new DomainException("Buchung nicht gefunden.");
        if (e.Date.Year != year) throw new DomainException($"Die Buchung gehört nicht zum Jahr {year}.");
        return new FindingEntry(e.Date, e.Amount, e.Category, e.Counterparty, e.Text);
    }

    private static string Required(string? s, string message)
    {
        if (string.IsNullOrWhiteSpace(s)) throw new DomainException(message);
        s = s.Trim();
        return s.Length > MaxText ? throw new DomainException($"Höchstens {MaxText} Zeichen.") : s;
    }

    private static FindingDto ToDto(AuditFinding f, FindingEntry? e) =>
        new(f.Id, f.Year, f.Text, f.CashEntryId, e, f.Status, f.CreatedBy, f.CreatedAt, f.Response, f.RespondedBy, f.RespondedAt, f.ResolvedBy, f.ResolvedAt);
}
