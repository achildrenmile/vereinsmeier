using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Governance;

/// <summary>What a resolution is needed for.</summary>
public enum ResolutionUse
{
    /// <summary>A decision of today: admission, rejection, termination, change of type, takeover, expenses, fees. Taken-over resolutions are refused.</summary>
    Decision,
    /// <summary>An old decision is the real source: terms of office, election of auditors, reports about them, framework resolution, record of processing.</summary>
    HistoricalSource,
}

/// <summary>
/// The one place where other modules fetch a resolution by its id. A taken-over resolution from the paper archive keeps its old
/// date and was entered by one person without votes, quorum or conflict check, so it can never decide something today. A new
/// caller has to say what it needs the resolution for, and a test fails for direct lookups elsewhere.
/// </summary>
public static class ResolutionLookup
{
    public static async Task<Resolution?> FindAsync(VereinsDb db, Guid id, ResolutionUse use, CancellationToken ct)
    {
        var r = await db.Resolutions.FindAsync([id], ct);
        Require(r, use);
        return r;
    }

    public static void Require(Resolution? r, ResolutionUse use)
    {
        if (r is { Historic: true } && use == ResolutionUse.Decision)
            throw new DomainException("Ein übernommener Beschluss aus dem Papierarchiv gilt nicht für Entscheidungen von heute. Fasse einen neuen Beschluss.");
    }
}
