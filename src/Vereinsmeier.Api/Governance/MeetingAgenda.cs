using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

/// <summary>The agenda with what has happened to the claims on it since it was written (UC-F-03).</summary>
public static class MeetingAgenda
{
    public const string AnonymisedItem = "Beitragsrückstand (anonymisiert)";

    /// <summary>The stored items; one about a claim says so if the claim was settled before the meeting. What came later does not change the agenda.</summary>
    public static async Task<List<string>> LinesAsync(VereinsDb db, Meeting m, CancellationToken ct = default)
    {
        var lines = m.Agenda.ToList();
        var items = await (from a in db.MeetingAgendaClaims.AsNoTracking() join c in db.FeeClaims.AsNoTracking() on a.ClaimId equals c.Id where a.MeetingId == m.Id select new { a.Item, c }).ToListAsync(ct);
        if (items.Count == 0) return lines;
        var ids = items.Select(i => i.c.Id).ToList();
        var paid = (await db.BankTransactions.AsNoTracking().Where(t => t.MatchedClaimId != null && ids.Contains(t.MatchedClaimId.Value)).Select(t => new { Claim = t.MatchedClaimId!.Value, On = t.BookingDate }).ToListAsync(ct))
            .Concat(await db.FeePayments.AsNoTracking().Where(p => ids.Contains(p.ClaimId) && p.VoidedAt == null).Select(p => new { Claim = p.ClaimId, On = p.PaymentDate }).ToListAsync(ct)).ToLookup(p => p.Claim, p => p.On);
        var writtenOff = await db.ClaimWriteOffs.AsNoTracking().Where(w => ids.Contains(w.ClaimId)).ToDictionaryAsync(w => w.ClaimId, w => ClubTime.Date(w.At), ct);
        var day = ClubTime.Date(m.StartsAt);
        foreach (var i in items.Where(i => i.Item < lines.Count))
        {
            DateOnly? settled = i.c.Status switch
            {
                ClaimStatus.Paid => paid[i.c.Id].DefaultIfEmpty().Max(),
                ClaimStatus.Cancelled => writtenOff.GetValueOrDefault(i.c.Id),
                _ => null,
            };
            if (settled <= day) lines[i.Item] += i.c.Status == ClaimStatus.Paid ? " – bezahlt" : " – abgeschrieben";
        }
        return lines;
    }
}
