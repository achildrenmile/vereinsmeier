using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

/// <summary>Search in the resolution register (UC-B-03). All criteria are optional and combined with AND.</summary>
public sealed record ResolutionQuery(string? Q = null, int? Year = null, ResolutionBody? Body = null, Guid? MemberId = null, Guid? CashEntryId = null)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(Q) && Year is null && Body is null && MemberId is null && CashEntryId is null;
}

public static partial class ResolutionRegister
{
    [GeneratedRegex(@"^\s*(P|GV)-(\d{4}|Ü)-(\d+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LabelPattern();

    /// <summary>
    /// Text matches title or text (case-insensitive) or a register label like "P-2026-003". A member matches if linked,
    /// conflicted, or admitted/excluded by the resolution.
    /// </summary>
    public static async Task<List<Resolution>> SearchAsync(VereinsDb db, ResolutionQuery q, CancellationToken ct = default)
    {
        var query = db.Resolutions.AsQueryable();
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            var label = LabelPattern().Match(q.Q);
            if (label.Success)
            {
                var body = label.Groups[1].Value.Equals("P", StringComparison.OrdinalIgnoreCase) ? ResolutionBody.Praesidium : ResolutionBody.GeneralAssembly;
                var number = int.Parse(label.Groups[3].Value, CultureInfo.InvariantCulture);
                if (label.Groups[2].Value.Equals("Ü", StringComparison.OrdinalIgnoreCase))
                    query = query.Where(r => r.Body == body && r.Historic && r.Number == number);
                else
                {
                    var (from, to) = YearRange(int.Parse(label.Groups[2].Value, CultureInfo.InvariantCulture));
                    query = query.Where(r => r.Body == body && !r.Historic && r.Date >= from && r.Date <= to && r.Number == number);
                }
            }
            else
            {
                var pattern = "%" + q.Q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
                query = query.Where(r => EF.Functions.ILike(r.Title, pattern, "\\") || EF.Functions.ILike(r.Text, pattern, "\\"));
            }
        }
        if (q.Year is { } year)
        {
            var (from, to) = YearRange(year);
            query = query.Where(r => r.Date >= from && r.Date <= to);
        }
        if (q.Body is { } b) query = query.Where(r => r.Body == b);
        if (q.MemberId is { } mid)
            query = query.Where(r => r.MemberIds.Contains(mid) || r.ConflictedMemberIds.Contains(mid)
                || db.Members.Any(m => m.Id == mid && (m.AdmissionResolutionId == r.Id || m.ExitResolutionId == r.Id)));
        if (q.CashEntryId is { } cid) query = query.Where(r => r.CashEntryIds.Contains(cid));
        return await query.OrderByDescending(r => r.Date).ThenByDescending(r => r.Number).ToListAsync(ct);
    }

    /// <summary>Human-readable description of the filter for the PDF header; null if nothing is filtered.</summary>
    public static async Task<string?> DescribeAsync(VereinsDb db, ResolutionQuery q, CancellationToken ct = default)
    {
        if (q.IsEmpty) return null;
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(q.Q)) parts.Add($"Suche „{q.Q.Trim()}“");
        if (q.Year is { } y) parts.Add($"Jahr {y}");
        if (q.Body is { } b) parts.Add(b == ResolutionBody.Praesidium ? "Präsidium" : "Generalversammlung");
        if (q.MemberId is { } m)
            parts.Add("Mitglied " + (await db.Members.Where(x => x.Id == m).Select(x => x.FirstName + " " + x.LastName).FirstOrDefaultAsync(ct) ?? "?"));
        if (q.CashEntryId is { } c)
            parts.Add("Buchung " + (await db.CashEntries.Where(x => x.Id == c).Select(x => x.Text).FirstOrDefaultAsync(ct) ?? "?"));
        return string.Join(", ", parts);
    }

    private static (DateOnly From, DateOnly To) YearRange(int year) => year is >= 1 and <= 9999
        ? (new DateOnly(year, 1, 1), new DateOnly(year, 12, 31))
        : throw new DomainException("Ungültiges Jahr.");
}
