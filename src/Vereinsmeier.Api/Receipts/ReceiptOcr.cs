using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Platform;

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
    /// <summary>For one receipt, including the wait for a free slot and the reading of a PDF.</summary>
    public int TimeoutSeconds { get; set; } = 30;
    /// <summary>Larger pictures are stored, but not read. A small file can hold a picture that needs gigabytes of memory.</summary>
    public long MaxPixels { get; set; } = 50_000_000;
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
/// Every run is limited in time and picture size and works in processes of its own, which are gone before the
/// slot is free again. Failures are logged and yield null, so ingest never fails because of OCR.
/// </summary>
public sealed class TesseractReceiptOcr(IOptions<ReceiptOcrOptions> options, ILogger<TesseractReceiptOcr> log) : IReceiptOcr
{
    private const int MaxTextLength = 20_000;
    private const int MaxOutputBytes = 4 * 1024 * 1024;
    private readonly SemaphoreSlim gate = new(Math.Max(1, options.Value.MaxParallel));

    public async Task<string?> ReadTextAsync(IncomingFile file, CancellationToken ct = default)
    {
        var o = options.Value;
        var type = ReceiptFiles.Type(file.Content);
        if (!o.Enabled) return null;
        if (type is null or "image/heic")
        {
            log.LogInformation("OCR skipped: unsupported file type {ContentType}", type ?? "unknown");
            return null;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds)));
        try
        {
            await gate.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("OCR skipped: no free slot within {Seconds} s", o.TimeoutSeconds);
            return null;
        }
        try
        {
            return Truncate(await ReadAsync(file.Content, type, o, deadline.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("OCR timed out after {Seconds} s", o.TimeoutSeconds);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("OCR failed, the receipt is stored without recognised values: {Error}", LogText.Describe(ex));
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<string?> ReadAsync(byte[] content, string type, ReceiptOcrOptions o, CancellationToken ct)
    {
        if (type == "application/pdf")
        {
            var (text, image) = await PdfContent.ReadAsync(content, o.MaxPixels, ct);
            if (text is not null) return text;
            if (image is null || ReceiptFiles.Type(image) is not ("image/jpeg" or "image/png")) return null;
            content = image;
        }
        if (ImageSize.Pixels(content) is not { } pixels || pixels == 0 || pixels > o.MaxPixels)
        {
            log.LogInformation("OCR skipped: size of the picture unknown or above {Max} pixels", o.MaxPixels);
            return null;
        }
        return await RunTesseractAsync(content, o, ct);
    }

    private async Task<string?> RunTesseractAsync(byte[] image, ReceiptOcrOptions o, CancellationToken ct)
    {
        var temp = Path.Combine(o.TempPath ?? Path.GetTempPath(), $"vm-ocr-{Guid.NewGuid():N}{ReceiptFiles.Extension(ReceiptFiles.Type(image))}");
        try
        {
            await using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                await f.WriteAsync(image, ct);
            var r = await ExternalProcess.RunAsync(o.Command,
                [temp, "stdout", "-l", o.Languages, "--psm", o.PageSegmentationMode.ToString(CultureInfo.InvariantCulture)],
                new Dictionary<string, string> { ["OMP_THREAD_LIMIT"] = "1" }, null, MaxOutputBytes, ct);
            if (r.ExitCode == 0) return Encoding.UTF8.GetString(r.Output);
            log.LogWarning("OCR exited with code {Code}: {Error}", r.ExitCode, Truncate(r.Error, 500));
            return null;
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { /* best effort */ }
        }
    }

    private static string? Truncate(string? s, int max = MaxTextLength) => s is null || s.Length <= max ? s : s[..max];
}
