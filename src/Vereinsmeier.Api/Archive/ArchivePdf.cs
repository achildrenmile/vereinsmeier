using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Api.Archive;

/// <summary>What one page of a PDF holds: its text layer, or the picture that fills it, or nothing.</summary>
public sealed record PdfPageContent(int PageCount, string? Text, byte[]? Image, float Wide = 0, float High = 0);

/// <summary>
/// Page count and page content of a scanned PDF. The PDF library can neither be cancelled nor limited, so this program
/// starts itself a second time (<see cref="Argument"/>), like <see cref="PdfContent"/>: fixed heap limit, no configuration,
/// stopped by the caller when the time is over.
/// </summary>
public static class ArchivePdf
{
    public const string Argument = "archive-pdf";
    private const string HeapLimit = "18000000"; // hexadecimal: 384 MB
    private const int MaxText = 20_000;
    private const int Head = 13;
    private const int MaxImage = 64 * 1024 * 1024;

    /// <param name="page">1-based; 0 asks only for the page count.</param>
    public static async Task<PdfPageContent> ReadAsync(byte[] pdf, int page, long maxPixels, CancellationToken ct)
    {
        var dll = typeof(ArchivePdf).Assembly.Location;
        var host = Environment.ProcessPath ?? "dotnet";
        var own = Path.GetFileNameWithoutExtension(host) == Path.GetFileNameWithoutExtension(dll);
        if (!own && Path.GetFileNameWithoutExtension(host) != "dotnet") host = "dotnet";
        string[] arguments = [Argument, page.ToString(CultureInfo.InvariantCulture), maxPixels.ToString(CultureInfo.InvariantCulture)];
        var r = await ExternalProcess.RunAsync(host, own ? arguments : [dll, .. arguments], new Dictionary<string, string>
        {
            ["DOTNET_GCHeapHardLimit"] = HeapLimit, ["DOTNET_gcServer"] = "0", ["DOTNET_gcConcurrent"] = "0",
            ["DOTNET_EnableDiagnostics"] = "0", ["DOTNET_DbgEnableMiniDump"] = "0",
        }, pdf, MaxImage + 16, ct);
        if (r.ExitCode != 0 || r.Output.Length < Head) throw new InvalidDataException($"PDF not readable (exit code {r.ExitCode}).");
        var count = BinaryPrimitives.ReadInt32BigEndian(r.Output);
        var (wide, high) = (BinaryPrimitives.ReadSingleBigEndian(r.Output.AsSpan(5)), BinaryPrimitives.ReadSingleBigEndian(r.Output.AsSpan(9)));
        return (char)r.Output[4] switch
        {
            'T' => new(count, Encoding.UTF8.GetString(r.Output, Head, r.Output.Length - Head), null, wide, high),
            'I' => new(count, null, r.Output[Head..], wide, high),
            _ => new(count, null, null, wide, high),
        };
    }

    /// <summary>The second process: PDF on standard input; four bytes page count, one letter (text, image, nothing), the content.</summary>
    public static async Task<int> RunAsync(string page, string maxPixels)
    {
        try
        {
            using var input = new MemoryStream();
            await Console.OpenStandardInput().CopyToAsync(input);
            var (count, text, image, wide, high) = Extract(input.ToArray(), int.Parse(page, CultureInfo.InvariantCulture), long.Parse(maxPixels, CultureInfo.InvariantCulture));
            await using var output = Console.OpenStandardOutput();
            var head = new byte[Head];
            BinaryPrimitives.WriteInt32BigEndian(head, count);
            head[4] = (byte)(text is not null ? 'T' : image is not null ? 'I' : 'N');
            BinaryPrimitives.WriteSingleBigEndian(head.AsSpan(5), wide);
            BinaryPrimitives.WriteSingleBigEndian(head.AsSpan(9), high);
            await output.WriteAsync(head);
            await output.WriteAsync(text is not null ? Encoding.UTF8.GetBytes(text.Length <= MaxText ? text : text[..MaxText]) : image ?? []);
            return 0;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(ex.GetType().Name);
            return 3;
        }
    }

    internal static (int Count, string? Text, byte[]? Image, float Wide, float High) Extract(byte[] content, int page, long maxPixels)
    {
        using var pdf = PdfDocument.Open(content);
        var count = pdf.NumberOfPages;
        if (page <= 0 || page > count) return (count, null, null, 0, 0);
        var p = pdf.GetPage(page);
        var (wide, high) = ((float)p.Width, (float)p.Height);
        var text = ContentOrderTextExtractor.GetText(p);
        if (text.Count(char.IsLetter) >= 20) return (count, text, null, wide, high);
        foreach (var img in p.GetImages().Select(i => (Image: i, Pixels: (long)i.WidthInSamples * i.HeightInSamples))
            .Where(i => i.Pixels > 0 && i.Pixels <= maxPixels).OrderByDescending(i => i.Pixels).Select(i => i.Image))
        {
            if (img.TryGetPng(out var png)) return (count, null, png, wide, high);
            var raw = img.RawBytes.ToArray();
            if (ReceiptFiles.Type(raw) is "image/jpeg" or "image/png") return (count, null, raw, wide, high);
        }
        // A short text layer without a picture (a stamp, a page number) is still the text of the page.
        return (count, text.Count(char.IsLetter) > 0 ? text : null, null, wide, high);
    }
}
