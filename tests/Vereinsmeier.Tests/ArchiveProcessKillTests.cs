using System.Diagnostics;
using Vereinsmeier.Api.Archive;

namespace Vereinsmeier.Tests;

/// <summary>Run only in a container with a memory limit, VM_BOMB names the PDF.</summary>
public class ArchiveProcessKillTests
{
    [Fact]
    public async Task A_cancelled_read_leaves_no_process()
    {
        if (Environment.GetEnvironmentVariable("VM_BOMB") is not { } bomb) return;
        var pdf = await File.ReadAllBytesAsync(bomb);
        static int Children() => Directory.GetDirectories("/proc").Select(Path.GetFileName).Where(n => int.TryParse(n, out _))
            .Count(n => { try { return File.ReadAllText($"/proc/{n}/cmdline").Split('\0').Contains("archive-pdf"); } catch (IOException) { return false; } catch (UnauthorizedAccessException) { return false; } });
        using var cts = new CancellationTokenSource(2500);
        var run = ArchivePdf.ReadAsync(pdf, 1, 50_000_000, cts.Token);
        await Task.Delay(1500);
        Assert.Equal(1, Children());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(0, Children());
    }
}
