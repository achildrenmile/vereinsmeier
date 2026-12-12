using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Offices;

/// <summary>Export, erasure and retention of the office terms and reports of a member.</summary>
public static class OfficePersonalData
{
    /// <summary>Ids whose mails name the member.</summary>
    public static async Task<List<Guid>> IdsAsync(VereinsDb db, Guid memberId, CancellationToken ct = default)
    {
        var terms = await db.OfficeTerms.Where(t => t.MemberId == memberId).Select(t => t.Id).ToListAsync(ct);
        return [.. terms, .. await db.AuthorityReports.Where(r => r.OfficeTermId != null && terms.Contains(r.OfficeTermId.Value)).Select(r => r.Id).ToListAsync(ct)];
    }

    /// <summary>Why the member cannot be anonymised yet; empty: nothing stands in the way.</summary>
    public static async Task<List<string>> BlockersAsync(VereinsDb db, Guid memberId, DateOnly today, CancellationToken ct = default)
    {
        var reasons = new List<string>();
        if (await db.OfficeTerms.AnyAsync(t => t.MemberId == memberId && (t.EndedOn == null || t.EndedOn > today), ct)) reasons.Add("Laufende Funktionsperiode im Präsidium");
        if (await db.AuthorityReports.AnyAsync(r => r.Status == AuthorityReportStatus.Open && db.OfficeTerms.Any(t => t.Id == r.OfficeTermId && t.MemberId == memberId), ct))
            reasons.Add("Offene Meldung an die Vereinsbehörde");
        return reasons;
    }

    /// <summary>Function, dates and resolution stay as club history without the name. The caller saves.</summary>
    public static async Task AnonymiseAsync(VereinsDb db, Guid memberId, CancellationToken ct = default)
    {
        var terms = await db.OfficeTerms.Where(t => t.MemberId == memberId).ToListAsync(ct);
        foreach (var t in terms.Where(t => t.EndNote is not null))
        {
            AuditRedaction.Mark(t);
            t.EndNote = null;
        }
        var ids = terms.Select(t => t.Id).ToList();
        foreach (var r in await db.AuthorityReports.Where(r => r.OfficeTermId != null && ids.Contains(r.OfficeTermId.Value)).ToListAsync(ct))
        {
            AuditRedaction.Mark(r);
            r.ForgetDetails();
            (r.PersonName, r.Confirmation, r.NoReportReason) = (null, null, null);
        }
    }

    /// <summary>Without the logins of others and without the free notes, which may be about third parties; only whether there is one.</summary>
    public static async Task<(object Terms, object Reports)> ExportAsync(VereinsDb db, Guid memberId, CancellationToken ct = default)
    {
        var terms = await db.OfficeTerms.AsNoTracking().Where(t => t.MemberId == memberId).OrderBy(t => t.StartsOn).ToListAsync(ct);
        var ids = terms.Select(t => t.Id).ToList();
        var reports = await db.AuthorityReports.AsNoTracking().Where(r => r.OfficeTermId != null && ids.Contains(r.OfficeTermId.Value)).OrderBy(r => r.EventOn).ToListAsync(ct);
        return (terms.Select(t => new
        {
            t.Id, t.Function, Appointment = t.Appointment.ToString(), t.AppointedOn, t.ResolutionId, t.RecordedLater, t.StartsOn, t.PlannedEnd,
            t.ConfirmedOn, t.ConfirmationResolutionId, t.ResignationReceivedOn, t.EndedOn, EndReason = t.EndReason?.ToString(), t.EndResolutionId, noteOnRequest = t.EndNote != null,
            t.RecordedAt, t.LastChange, t.ChangedAt, t.ReminderSentAt, t.ConfirmationReminderSentAt, t.RoleGrantedAt, t.RoleWithdrawnAt,
        }).ToList(), reports.Select(r => new
        {
            r.Id, Kind = r.Kind.ToString(), Status = r.Status.ToString(), r.Function, r.PersonName, r.EventOn, r.EffectiveOn, r.DueOn, r.BirthPlace, r.BirthDate, r.Address,
            r.ReportedOn, Channel = r.Channel?.ToString(), noteOnRequest = r.Confirmation != null || r.NoReportReason != null, r.CreatedAt, r.ClosedAt,
        }).ToList());
    }

    /// <summary>The address for service of the club is often the private address of a representative; only a person can tell whether it has to change.</summary>
    public static async Task<bool> LivesAtServiceAddressAsync(VereinsDb db, Member m, CancellationToken ct = default) =>
        !string.IsNullOrWhiteSpace(m.Street) && await db.ClubServiceAddresses.Select(a => a.Address).SingleOrDefaultAsync(ct) is { } address
        && address.Contains(m.Street.Trim(), StringComparison.OrdinalIgnoreCase);
}
