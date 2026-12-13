namespace Vereinsmeier.Tests;

/// <summary>A taken-over resolution must never decide something of today: every module asks for a resolution through ResolutionLookup.</summary>
public class ResolutionLookupRuleTests
{
    private static readonly string[] Allowed =
    [
        // The lookup itself, the register and its own links, and the archive that creates the entries.
        "Governance/ResolutionLookup.cs", "Governance/ResolutionService.cs", "Governance/GovernanceEndpoints.cs",
    ];

    [Fact]
    public void No_module_fetches_a_resolution_by_id_without_saying_what_it_is_for()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Vereinsmeier.Api"));
        var offenders = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains("/Migrations/") && !f.Contains("/obj/") && !f.Contains("/bin/"))
            .Where(f => !Allowed.Any(a => f.Replace('\\', '/').EndsWith(a)))
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"\bResolutions\s*(\.\s*AsNoTracking\(\)\s*)?\.\s*(Find|First|Single)(OrDefault)?(Async)?\s*\("))
            .Select(f => Path.GetRelativePath(root, f)).ToList();
        Assert.True(offenders.Count == 0, "Use ResolutionLookup.FindAsync(db, id, ResolutionUse...): " + string.Join(", ", offenders));
    }
}
