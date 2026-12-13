using System.Diagnostics;
using System.Text;

namespace Vereinsmeier.Api.Platform;

public sealed record ProcessResult(int ExitCode, byte[] Output, string Error);

/// <summary>
/// Runs a helper program on content from outside. Whatever happens (cancelled, too much output), the program is gone
/// when the call returns, and it does not see the configuration of the app, which holds the passwords.
/// </summary>
public static class ExternalProcess
{
    private const int MaxError = 4096;
    private static readonly string[] Inherited = ["PATH", "HOME", "TMPDIR", "LANG", "LC_ALL", "LD_LIBRARY_PATH", "TESSDATA_PREFIX"];

    public static async Task<ProcessResult> RunAsync(string command, IEnumerable<string> arguments, IReadOnlyDictionary<string, string> environment,
        byte[]? input, int maxOutput, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(command)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        foreach (var key in psi.Environment.Keys.Where(k => !Inherited.Contains(k) && !k.StartsWith("DOTNET_", StringComparison.Ordinal)).ToList())
            psi.Environment.Remove(key);
        foreach (var (key, value) in environment) psi.Environment[key] = value;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"{Path.GetFileName(command)} did not start");
        try
        {
            var work = new[]
            {
                WriteAsync(proc, input, stop.Token),
                ReadAsync(proc.StandardOutput.BaseStream, maxOutput, true, stop.Token),
                ReadAsync(proc.StandardError.BaseStream, MaxError, false, stop.Token),
            };
            // The first failure ends the others; otherwise they would wait for a program that nobody stops.
            foreach (var t in work) _ = t.ContinueWith(_ => stop.Cancel(), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            try
            {
                await Task.WhenAll(work);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await Task.WhenAll(work.Where(t => t.IsFaulted));
                throw;
            }
            await proc.WaitForExitAsync(ct);
            return new(proc.ExitCode, work[1].Result, Encoding.UTF8.GetString(work[2].Result));
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* exited meanwhile */ }
                await proc.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<byte[]> WriteAsync(Process proc, byte[]? input, CancellationToken ct)
    {
        try
        {
            if (input is not null) await proc.StandardInput.BaseStream.WriteAsync(input, ct);
            proc.StandardInput.Close();
        }
        catch (IOException) { /* the program does not want to read on; its exit code tells why */ }
        return [];
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int max, bool strict, CancellationToken ct)
    {
        using var result = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (strict && result.Length + n > max) throw new InvalidDataException($"The output is larger than {max} bytes.");
            result.Write(buffer, 0, (int)Math.Min(n, max - result.Length));
        }
        return result.ToArray();
    }
}
