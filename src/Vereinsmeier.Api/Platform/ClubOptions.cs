namespace Vereinsmeier.Api.Platform;

/// <summary>Club-specific configuration (section "Club"). No club data is hard-coded.</summary>
public sealed class ClubOptions
{
    public string Name { get; set; } = "Musterverein";
    public string Iban { get; set; } = "";
    public string? Bic { get; set; }
    public string ReferencePrefix { get; set; } = "MV";
    public int PraesidiumQuorum { get; set; } = 3;
    public int GeneralAssemblyNoticeDays { get; set; } = 14;
    public int MotionDeadlineDays { get; set; } = 3;
    /// <summary>Expenses above this amount need approval by a second person (four-eyes principle).</summary>
    public decimal ApprovalThreshold { get; set; } = 100m;
    public List<FeeCategoryOption> FeeCategories { get; set; } =
    [
        new() { Key = "single", Label = "Einzel", Amount = 30m },
        new() { Key = "family", Label = "Familie", Amount = 40m },
        new() { Key = "youth", Label = "Unter 18", Amount = 0m, MaxAge = 17 },
        new() { Key = "student", Label = "Schüler/Studierende", Amount = 0m, RequiresProof = true },
    ];
    public List<DunningLevelOption> DunningLevels { get; set; } =
    [
        new() { Level = 1, DaysAfterDue = 14, Label = "Zahlungserinnerung" },
        new() { Level = 2, DaysAfterDue = 30, Label = "Mahnung" },
    ];
    /// <summary>Arrears after which termination is suggested (statutes: 2 months).</summary>
    public int TerminationSuggestionMonths { get; set; } = 2;
}

public sealed class FeeCategoryOption
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public decimal Amount { get; set; }
    /// <summary>Category applies only up to this age (inclusive) on the due date.</summary>
    public int? MaxAge { get; set; }
    /// <summary>Category needs a valid proof (ExemptionProofUntil) on the due date.</summary>
    public bool RequiresProof { get; set; }
    /// <summary>Category used when age or proof no longer qualify.</summary>
    public string FallbackKey { get; set; } = "single";
}

public sealed class DunningLevelOption
{
    public int Level { get; set; }
    public int DaysAfterDue { get; set; }
    public string Label { get; set; } = "";
}
