using Microsoft.Extensions.Options;

namespace Vereinsmeier.Api.Platform;

/// <summary>What the statutes say about quorum, arrears and expulsion, as edited on the settings page. The values live in <see cref="ClubOptions"/>.</summary>
public sealed class StatuteSettings
{
    public int QuorumParts { get; set; } = 2;
    public int QuorumOfParts { get; set; } = 3;
    public int ArrearsMonths { get; set; } = 2;
    public int ArrearsReportDays { get; set; } = 14;
    /// <summary>See <see cref="ClubOptions.DunningHintDone"/>.</summary>
    public bool DunningHintDone { get; set; }
    public string? ArrearsClause { get; set; }
    public string? ExpulsionClause { get; set; }
    public string? ExpulsionGround { get; set; }
    public string? ArbitrationText { get; set; }

    public static StatuteSettings From(ClubOptions o) => new()
    {
        QuorumParts = o.Quorum.Parts, QuorumOfParts = o.Quorum.OfParts, ArrearsMonths = o.TerminationSuggestionMonths, ArrearsReportDays = o.ArrearsReportDays,
        DunningHintDone = o.DunningHintDone, ArrearsClause = o.ArrearsTerminationClause, ExpulsionClause = o.ExpulsionClause, ExpulsionGround = o.ExpulsionGround, ArbitrationText = o.ArbitrationText,
    };

    public void ApplyTo(ClubOptions o)
    {
        o.Quorum = new() { Parts = QuorumParts, OfParts = QuorumOfParts };
        (o.TerminationSuggestionMonths, o.ArrearsReportDays) = (ArrearsMonths, ArrearsReportDays);
        o.DunningHintDone = DunningHintDone;
        (o.ArrearsTerminationClause, o.ExpulsionClause) = (ArrearsClause ?? "", ExpulsionClause ?? "");
        (o.ExpulsionGround, o.ArbitrationText) = (ExpulsionGround ?? "", ArbitrationText ?? "");
    }

    public StatuteSettings Clean()
    {
        static string Text(string? s) => (s ?? "").ReplaceLineEndings("\n").Trim();
        var copy = (StatuteSettings)MemberwiseClone();
        (copy.ArrearsClause, copy.ExpulsionClause, copy.ExpulsionGround, copy.ArbitrationText) = (Text(ArrearsClause), Text(ExpulsionClause), Text(ExpulsionGround), Text(ArbitrationText));
        return copy;
    }

    public IEnumerable<string> Validate()
    {
        if (QuorumOfParts is < 1 or > 100 || QuorumParts < 1 || QuorumParts > QuorumOfParts) yield return "Der Anteil für die Beschlussfähigkeit ist ungültig (z. B. 2 von 3).";
        if (ArrearsMonths is < 1 or > 24) yield return "Der Beitragsrückstand bis zur Beendigung muss zwischen 1 und 24 Monaten liegen.";
        if (ArrearsReportDays is < 1 or > 365) yield return "Die Meldung an das Präsidium muss 1 bis 365 Tage nach der letzten Mahnung kommen.";
        if (Math.Max(ArrearsClause?.Trim().Length ?? 0, ExpulsionClause?.Trim().Length ?? 0) > 50) yield return "Die Angabe der Statutenstelle ist zu lang (höchstens 50 Zeichen).";
        if (Math.Max(ExpulsionGround?.Trim().Length ?? 0, ArbitrationText?.Trim().Length ?? 0) > 1000) yield return "Die Texte zum Ausschluss dürfen höchstens 1000 Zeichen haben.";
    }
}

/// <summary>Says at the start that a fixed quorum from before ADR 0006 was extended is still configured but not used.</summary>
public sealed class FixedQuorumCheck(IOptions<ClubOptions> club, ILogger<FixedQuorumCheck> log) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (club.Value.PraesidiumQuorum is { } number)
            log.LogWarning("Club:PraesidiumQuorum = {Number} is no longer used; the quorum is {Parts} of {OfParts} of the Präsidium (Club:Quorum)", number, club.Value.Quorum.Parts, club.Value.Quorum.OfParts);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
