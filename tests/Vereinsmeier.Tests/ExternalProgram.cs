using Xunit;

namespace Vereinsmeier.Tests;

/// <summary>Finds programs on the PATH for tests that start them.</summary>
public static class ExternalProgram
{
    /// <summary>In GitHub Actions (or any CI that sets CI) a missing program is a failure, never a silent skip.</summary>
    public static bool InCi =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));

    public static bool Exists(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, name)));

    /// <summary>Throws a clear error if the program is missing; for tests that run in CI, where it must exist.</summary>
    public static void Require(string name)
    {
        if (!Exists(name)) throw new InvalidOperationException($"{name} is required by this test but was not found on the PATH.");
    }
}

/// <summary>
/// A test that starts <paramref name="program"/>. Without the program it is skipped with a reason, but not in CI:
/// there it runs and fails, so a CI image without the program cannot hide the test.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequiresProgramFactAttribute : FactAttribute
{
    public RequiresProgramFactAttribute(string program)
    {
        if (!ExternalProgram.InCi && !ExternalProgram.Exists(program))
            Skip = $"{program} was not found on the PATH (this test is skipped outside CI; in CI it fails)";
    }
}

/// <summary>Same as <see cref="RequiresProgramFactAttribute"/> for a theory.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequiresProgramTheoryAttribute : TheoryAttribute
{
    public RequiresProgramTheoryAttribute(string program)
    {
        if (!ExternalProgram.InCi && !ExternalProgram.Exists(program))
            Skip = $"{program} was not found on the PATH (this test is skipped outside CI; in CI it fails)";
    }
}
