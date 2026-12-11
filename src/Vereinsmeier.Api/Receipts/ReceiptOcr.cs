using System.Diagnostics;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Vereinsmeier.Api.Receipts;

/// <summary>Settings for text recognition on receipts (section "Receipts:Ocr").</summary>
public sealed class ReceiptOcrOptions
{
    /// <summary>Off by default; the container image ships Tesseract and switches it on.</summary>
    public bool Enabled { get; set; }
    /// <summary>Tesseract executable (Apache-2.0), called as a separate process.</summary>
    public string Command { get; set; } = "tesseract";
    public string Languages { get; set; } = "deu+eng";
    /// <summary>Tesseract page segmentation mode; 4 (single column) keeps "SUMME … 12,90" on one line.</summary>
    public int PageSegmentationMode { get; set; } = 4;
    public int TimeoutSeconds { get; set; } = 30;
    public int MaxParallel { get; set; } = 2;
    /// <summary>Writable directory for the temporary image; default is the system temp directory (TMPDIR).</summary>
    public string? TempPath { get; set; }
}

/// <summary>Reads the text of a receipt file. Returns null if recognition is off, unsupported or fails.</summary>
public interface IReceiptOcr
{
    Task<string?> ReadTextAsync(IncomingFile file, CancellationToken ct = default);
}

public static class ReceiptOcrRegistration
{
    public static IServiceCollection AddReceiptOcr(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ReceiptOcrOptions>(configuration.GetSection("Receipts:Ocr"));
        services.AddSingleton<IReceiptOcr, TesseractReceiptOcr>();
        return services;
    }
}

/// <summary>
/// Text recognition with the <c>tesseract</c> CLI. PDFs use their text layer if they have one; scanned PDFs
/// give their largest page-1 image to Tesseract. HEIC is not supported by Tesseract and is skipped.
/// Every run is time-boxed; failures are logged and yield null, so ingest never fails because of OCR.
/// </summary>
public sealed class TesseractReceiptOcr(IOptions<ReceiptOcrOptions> options, ILogger<TesseractReceiptOcr> log) : IReceiptOcr
{
    private const int MaxTextLength = 20_000;
    private readonly SemaphoreSlim gate = new(Math.Max(1, options.Value.MaxParallel));

    public async Task<string?> ReadTextAsync(IncomingFile file, CancellationToken ct = default)
    {
        var o = options.Value;
        if (!o.Enabled) return null;
        try
        {
            var content = file.Content;
            var ext = ImageExtension(content);
            if (IsPdf(content))
            {
                var (text, image) = FromPdf(content);
                if (text is not null) return Truncate(text);
                if (image is null) return null;
                content = image;
                ext = ImageExtension(image);
            }
            if (ext is null)
            {
                log.LogInformation("OCR skipped: unsupported file type {ContentType}", file.ContentType);
                return null;
            }
            return Truncate(await RunTesseractAsync(content, ext, o, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "OCR failed; receipt is stored without recognised values");
            return null;
        }
    }

    private async Task<string?> RunTesseractAsync(byte[] image, string ext, ReceiptOcrOptions o, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds)));
        var temp = Path.Combine(o.TempPath ?? Path.GetTempPath(), $"vm-ocr-{Guid.NewGuid():N}{ext}");
        try
        {
            await gate.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("OCR skipped: no free slot within {Seconds} s", o.TimeoutSeconds);
            return null;
        }
        try
        {
            await using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                await f.WriteAsync(image, cts.Token);

            var psi = new ProcessStartInfo(o.Command)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            foreach (var a in new[] { temp, "stdout", "-l", o.Languages, "--psm", o.PageSegmentationMode.ToString(System.Globalization.CultureInfo.InvariantCulture) })
                psi.ArgumentList.Add(a);
            psi.Environment["OMP_THREAD_LIMIT"] = "1";

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("tesseract did not start");
            var stdout = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = proc.StandardError.ReadToEndAsync(cts.Token);
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already exited */ }
                log.LogWarning("OCR timed out after {Seconds} s", o.TimeoutSeconds);
                return null;
            }
            var text = await stdout;
            if (proc.ExitCode != 0)
            {
                log.LogWarning("OCR exited with code {Code}: {Error}", proc.ExitCode, Truncate(await stderr, 500));
                return null;
            }
            return text;
        }
        finally
        {
            gate.Release();
            try { File.Delete(temp); } catch (IOException) { /* best effort */ }
        }
    }

    /// <summary>Text layer of the first pages, or, for scans, the largest image on page 1.</summary>
    internal static (string? Text, byte[]? Image) FromPdf(byte[] content)
    {
        using var pdf = PdfDocument.Open(content);
        var text = string.Join('\n', pdf.GetPages().Take(3).Select(p => ContentOrderTextExtractor.GetText(p)));
        if (text.Count(char.IsLetter) >= 20) return (text, null);
        if (pdf.NumberOfPages == 0) return (null, null);
        foreach (var img in pdf.GetPage(1).GetImages().OrderByDescending(i => i.WidthInSamples * i.HeightInSamples))
        {
            if (img.TryGetPng(out var png)) return (null, png);
            var raw = img.RawBytes.ToArray();
            if (ImageExtension(raw) is not null) return (null, raw);
        }
        return (null, null);
    }

    internal static bool IsPdf(byte[] b) => b.Length > 4 && b[0] == '%' && b[1] == 'P' && b[2] == 'D' && b[3] == 'F';

    /// <summary>File extension for formats Tesseract (Leptonica) reads; null for anything else (HEIC, unknown).</summary>
    internal static string? ImageExtension(byte[] b) => Inventory.InventoryPhotoService.Sniff(b) switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/webp" => ".webp",
        _ when b.Length > 4 && ((b[0] == 'I' && b[1] == 'I' && b[2] == 42) || (b[0] == 'M' && b[1] == 'M' && b[3] == 42)) => ".tif",
        _ => null,
    };

    private static string? Truncate(string? s, int max = MaxTextLength) => s is null || s.Length <= max ? s : s[..max];
}
