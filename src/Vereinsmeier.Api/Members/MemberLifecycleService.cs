using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

public sealed record TypeChangeDto(Guid Id, string From, string To, DateOnly Date, Guid ResolutionId, string? ResolutionLabel, string? ResolutionTitle);

public sealed record MemberLifecycleDto(
    Guid MemberId, string Type, string Status, string? ExitReason, DateOnly? ExemptionProofUntil,
    bool TerminationLetterAvailable, List<TypeChangeDto> TypeChanges);

public sealed class MemberLifecycleService(VereinsDb db, TimeProvider clock, IOptions<ClubOptions> club)
{
    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    /// <summary>Supporting ↔ ordinary only by an adopted Präsidium resolution (UC-M-04). The history entry carries today's date.</summary>
    public async Task<MemberTypeChange> ChangeTypeAsync(Guid memberId, MemberType to, Guid resolutionId, CancellationToken ct = default)
    {
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (member.Status != MemberStatus.Active) throw new DomainException("Nur bei aktiven Mitgliedern kann die Art geändert werden.");
        if (member.Type == to) throw new DomainException("Das Mitglied hat diese Art bereits.");
        var resolution = await db.Resolutions.FindAsync([resolutionId], ct);
        MemberLifecycleRules.RequireAdoptedPraesidiumResolution(resolution, "Die Änderung der Mitgliedsart");
        if (resolutionId == member.AdmissionResolutionId || await db.MemberTypeChanges.AnyAsync(c => c.MemberId == memberId && c.ResolutionId == resolutionId, ct))
            throw new DomainException("Dieser Beschluss wurde für dieses Mitglied bereits verwendet.");
        if (member.EntryDate is { } entry && resolution!.Date < entry)
            throw new DomainException("Der Beschluss ist älter als der Eintritt des Mitglieds.");

        var change = new MemberTypeChange { MemberId = memberId, From = member.Type, To = to, Date = Today, ResolutionId = resolutionId };
        member.Type = to;
        db.MemberTypeChanges.Add(change);
        await db.SaveChangesAsync(ct);
        return change;
    }

    public async Task<MemberLifecycleDto?> GetAsync(Guid memberId, CancellationToken ct = default)
    {
        var m = await db.Members.FindAsync([memberId], ct);
        if (m is null) return null;
        var changes = await (
            from c in db.MemberTypeChanges.Where(c => c.MemberId == memberId)
            join r in db.Resolutions on c.ResolutionId equals r.Id into rs
            from r in rs.DefaultIfEmpty()
            orderby c.Date descending
            select new { c, r }).ToListAsync(ct);
        return new MemberLifecycleDto(m.Id, m.Type.ToString(), m.Status.ToString(), m.ExitReason?.ToString(), m.ExemptionProofUntil,
            MemberLifecycleRules.HasTerminationLetter(m),
            changes.Select(x => new TypeChangeDto(x.c.Id, x.c.From.ToString(), x.c.To.ToString(), x.c.Date, x.c.ResolutionId, x.r?.Label, x.r?.Title)).ToList());
    }

    /// <summary>Termination letter for an exit by termination that a resolution decided (UC-M-05). Null if there is none.</summary>
    public async Task<(byte[] Pdf, string FileName)?> TerminationLetterAsync(Guid memberId, CancellationToken ct = default)
    {
        var m = await db.Members.FindAsync([memberId], ct);
        if (m is null || !MemberLifecycleRules.HasTerminationLetter(m)) return null;
        var resolution = await db.Resolutions.FindAsync([m.ExitResolutionId!.Value], ct);
        if (resolution is null) return null;
        var open = m.ExitReason == ExitReason.Arrears
            ? await db.FeeClaims.Where(c => c.MemberId == m.Id && c.Status == ClaimStatus.Open).OrderBy(c => c.Year).ToListAsync(ct)
            : [];
        var pdf = TerminationLetterPdf.Render(club.Value, m, resolution, open.Where(c => c.Outstanding > 0).ToList(), Today);
        return (pdf, $"Beendigung-{m.Number?.ToString() ?? m.Id.ToString("N")[..8]}.pdf");
    }
}
