using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SharpDocument = PdfSharp.Pdf.PdfDocument;
using PdfSharp.Pdf.IO;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Api.Archive;

/// <summary>What one page of a PDF holds: its text layer, or the picture that fills it, or nothing.</summary>
public sealed record PdfPageContent(int PageCount, string? Text, byte[]? Image);

/// <summary>
/// Page count and page content of a scanned PDF. The PDF library can neither be cancelled nor limited, so this program
/// starts itself a second time (<see cref="Argument"/>), like <see cref="PdfContent"/>: fixed heap limit, no configuration,
/// stopped by the caller when the time is over.
/// </summary>
public static class ArchivePdf
{
    public const string Argument = "archive-pdf";
    public const string KeepArgument = "archive-pdf-keep";
    private const string HeapLimit = "18000000"; // hexadecimal: 384 MB
    private const int MaxText = 20_000;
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
        if (r.ExitCode != 0 || r.Output.Length < 5) throw new InvalidDataException($"PDF not readable (exit code {r.ExitCode}).");
        var count = BinaryPrimitives.ReadInt32BigEndian(r.Output);
        return (char)r.Output[4] switch
        {
            'T' => new(count, Encoding.UTF8.GetString(r.Output, 5, r.Output.Length - 5), null),
            'I' => new(count, null, r.Output[5..]),
            _ => new(count, null, null),
        };
    }

    /// <summary>
    /// A new PDF with only the given pages (1-based, in the order given), made in the same kind of sandbox as the reading.
    /// Links are dropped, so no other page can come along. Throws when the file cannot be cut (damaged, encrypted).
    /// </summary>
    public static async Task<byte[]> KeepPagesAsync(byte[] pdf, IReadOnlyCollection<int> pages, CancellationToken ct)
    {
        if (pages.Count == 0 || pages.Any(p => p < 1)) throw new ArgumentException("pages");
        var dll = typeof(ArchivePdf).Assembly.Location;
        var host = Environment.ProcessPath ?? "dotnet";
        var own = Path.GetFileNameWithoutExtension(host) == Path.GetFileNameWithoutExtension(dll);
        if (!own && Path.GetFileNameWithoutExtension(host) != "dotnet") host = "dotnet";
        string[] arguments = [KeepArgument, string.Join(',', pages.Select(p => p.ToString(CultureInfo.InvariantCulture)))];
        var r = await ExternalProcess.RunAsync(host, own ? arguments : [dll, .. arguments], new Dictionary<string, string>
        {
            ["DOTNET_GCHeapHardLimit"] = HeapLimit, ["DOTNET_gcServer"] = "0", ["DOTNET_gcConcurrent"] = "0",
            ["DOTNET_EnableDiagnostics"] = "0", ["DOTNET_DbgEnableMiniDump"] = "0",
        }, pdf, (int)ArchiveOptions.HardMaxFileBytes + 16, ct);
        if (r.ExitCode != 0 || r.Output.Length < 8) throw new InvalidDataException($"PDF cannot be cut (exit code {r.ExitCode}).");
        return r.Output;
    }

    /// <summary>The second process for <see cref="KeepPagesAsync"/>: PDF on standard input, the new PDF on standard output.</summary>
    public static async Task<int> RunKeepAsync(string pages)
    {
        try
        {
            using var input = new MemoryStream();
            await Console.OpenStandardInput().CopyToAsync(input);
            var keep = pages.Split(',').Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            var result = Keep(input.ToArray(), keep);
            await using var output = Console.OpenStandardOutput();
            await output.WriteAsync(result);
            return 0;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(ex.GetType().Name);
            return 3;
        }
    }

    internal static byte[] Keep(byte[] content, int[] pages)
    {
        using var source = new MemoryStream(content);
        using var from = PdfReader.Open(source, PdfDocumentOpenMode.Import);
        if (pages.Any(p => p > from.PageCount)) throw new InvalidDataException("page");
        using var to = new SharpDocument();
        foreach (var number in pages)
        {
            var page = to.AddPage(from.Pages[number - 1]);
            page.Elements.Remove("/Annots");
        }
        using var result = new MemoryStream();
        to.Save(result, false);
        var bytes = result.ToArray();
        // The result has to be a readable document with exactly these pages.
        using (var check = UglyToad.PdfPig.PdfDocument.Open(bytes)) if (check.NumberOfPages != pages.Length) throw new InvalidDataException("pages");
        return bytes;
    }

    /// <summary>The second process: PDF on standard input; four bytes page count, one letter (text, image, nothing), the content.</summary>
    public static async Task<int> RunAsync(string page, string maxPixels)
    {
        try
        {
            using var input = new MemoryStream();
            await Console.OpenStandardInput().CopyToAsync(input);
            var (count, text, image) = Extract(input.ToArray(), int.Parse(page, CultureInfo.InvariantCulture), long.Parse(maxPixels, CultureInfo.InvariantCulture));
            await using var output = Console.OpenStandardOutput();
            var head = new byte[5];
            BinaryPrimitives.WriteInt32BigEndian(head, count);
            head[4] = (byte)(text is not null ? 'T' : image is not null ? 'I' : 'N');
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

    internal static (int Count, string? Text, byte[]? Image) Extract(byte[] content, int page, long maxPixels)
    {
        using var pdf = PdfDocument.Open(content);
        var count = pdf.NumberOfPages;
        if (page <= 0 || page > count) return (count, null, null);
        var p = pdf.GetPage(page);
        var text = ContentOrderTextExtractor.GetText(p);
        if (text.Count(char.IsLetter) >= 20) return (count, text, null);
        foreach (var img in p.GetImages().Select(i => (Image: i, Pixels: (long)i.WidthInSamples * i.HeightInSamples))
            .Where(i => i.Pixels > 0 && i.Pixels <= maxPixels).OrderByDescending(i => i.Pixels).Select(i => i.Image))
        {
            if (img.TryGetPng(out var png)) return (count, null, png);
            var raw = img.RawBytes.ToArray();
            if (ReceiptFiles.Type(raw) is "image/jpeg" or "image/png") return (count, null, raw);
        }
        // A short text layer without a picture (a stamp, a page number) is still the text of the page.
        return (count, text.Count(char.IsLetter) > 0 ? text : null, null);
    }
}
