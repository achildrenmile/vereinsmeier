using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

/// <summary>A household whose payer gets no claim although other members of it would have to pay.</summary>
public sealed record UnpaidHousehold(Guid PayerId, string Text);

public static class HouseholdFees
{
    /// <summary>
    /// Only the payer of a household is charged (UC-M-08). If the payer's member type is free of fees, nobody would be
    /// charged for the others; that must not go unnoticed.
    /// </summary>
    public static List<UnpaidHousehold> Unpaid(IReadOnlyCollection<Member> members, ClubOptions club)
    {
        var result = new List<UnpaidHousehold>();
        foreach (var head in members.Where(m => m.Status == MemberStatus.Active && m.HouseholdHeadId is null && !club.PaysFee(m.Type)))
        {
            var others = members.Where(m => m.HouseholdHeadId == head.Id && m.Status == MemberStatus.Active && club.PaysFee(m.Type)).ToList();
            if (others.Count == 0) continue;
            result.Add(new(head.Id, $"{head.FullName} ist {MemberTypes.Label(head.Type)} und zahlt keinen Beitrag. Für {string.Join(", ", others.Select(o => o.FullName))} "
                + "aus demselben Haushalt wird daher kein Beitrag vorgeschrieben, bis eine andere Person als Zahler/in festgelegt ist."));
        }
        return result;
    }
}
