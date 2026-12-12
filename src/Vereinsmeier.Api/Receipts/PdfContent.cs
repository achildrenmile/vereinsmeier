using System.Globalization;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Receipts;

/// <summary>
/// Text layer or scan of a PDF receipt. The PDF library can neither be cancelled nor limited, and a small file can
/// unpack to gigabytes. So this program starts itself a second time (<see cref="Argument"/>), with a fixed heap limit
/// and without any configuration; the caller stops that process when the time is over.
/// </summary>
public static class PdfContent
{
    public const string Argument = "pdf-content";
    private const string HeapLimit = "18000000"; // hexadecimal: 384 MB
    private const int MaxText = 100_000;
    private const int MaxImage = 64 * 1024 * 1024;

    public static async Task<(string? Text, byte[]? Image)> ReadAsync(byte[] pdf, long maxPixels, CancellationToken ct)
    {
        var dll = typeof(PdfContent).Assembly.Location;
        var host = Environment.ProcessPath ?? "dotnet";
        var own = Path.GetFileNameWithoutExtension(host) == Path.GetFileNameWithoutExtension(dll);
        if (!own && Path.GetFileNameWithoutExtension(host) != "dotnet") host = "dotnet";
        string[] arguments = [Argument, maxPixels.ToString(CultureInfo.InvariantCulture)];
        var r = await ExternalProcess.RunAsync(host, own ? arguments : [dll, .. arguments], new Dictionary<string, string>
        {
            ["DOTNET_GCHeapHardLimit"] = HeapLimit, ["DOTNET_gcServer"] = "0", ["DOTNET_gcConcurrent"] = "0",
            ["DOTNET_EnableDiagnostics"] = "0", ["DOTNET_DbgEnableMiniDump"] = "0",
        }, pdf, MaxImage + 1, ct);
        if (r.ExitCode != 0 || r.Output.Length == 0) throw new InvalidDataException($"PDF not readable (exit code {r.ExitCode}).");
        return (char)r.Output[0] switch
        {
            'T' => (Encoding.UTF8.GetString(r.Output, 1, r.Output.Length - 1), null),
            'I' => (null, r.Output[1..]),
            _ => (null, null),
        };
    }

    /// <summary>The second process: PDF on standard input, one letter (text, image, nothing) and the content on standard output.</summary>
    public static async Task<int> RunAsync(string maxPixels)
    {
        try
        {
            using var input = new MemoryStream();
            await Console.OpenStandardInput().CopyToAsync(input);
            var (text, image) = Extract(input.ToArray(), long.Parse(maxPixels, CultureInfo.InvariantCulture));
            await using var output = Console.OpenStandardOutput();
            output.WriteByte((byte)(text is not null ? 'T' : image is not null ? 'I' : 'N'));
            await output.WriteAsync(text is not null ? Encoding.UTF8.GetBytes(text.Length <= MaxText ? text : text[..MaxText]) : image ?? []);
            return 0;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(ex.GetType().Name);
            return 3;
        }
    }

    /// <summary>Text layer of the first pages, or, for scans, the largest image on page 1.</summary>
    internal static (string? Text, byte[]? Image) Extract(byte[] content, long maxPixels)
    {
        using var pdf = PdfDocument.Open(content);
        var text = string.Join('\n', pdf.GetPages().Take(3).Select(p => ContentOrderTextExtractor.GetText(p)));
        if (text.Count(char.IsLetter) >= 20) return (text, null);
        if (pdf.NumberOfPages == 0) return (null, null);
        foreach (var img in pdf.GetPage(1).GetImages().Select(i => (Image: i, Pixels: (long)i.WidthInSamples * i.HeightInSamples))
            .Where(i => i.Pixels > 0 && i.Pixels <= maxPixels).OrderByDescending(i => i.Pixels).Select(i => i.Image))
        {
            if (img.TryGetPng(out var png)) return (null, png);
            var raw = img.RawBytes.ToArray();
            if (ReceiptFiles.Type(raw) is "image/jpeg" or "image/png") return (null, raw);
        }
        return (null, null);
    }
}
