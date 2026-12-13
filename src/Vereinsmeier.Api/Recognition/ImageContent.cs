using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Recognition;

/// <summary>
/// Decodes a foreign picture. The decoder is native code that can neither be cancelled nor limited, and a small file can
/// unpack to gigabytes. So this program starts itself a second time (<see cref="Argument"/>), like <see cref="Receipts.PdfContent"/>,
/// with a fixed heap limit and without any configuration (no key, no connection string); the caller stops that process when the time is over.
/// The picture goes in on standard input, the prepared JPEG comes out on standard output.
/// </summary>
public static class ImageContent
{
    public const string Argument = "image-prepare";
    private const string HeapLimit = "28000000"; // hexadecimal: 640 MB
    private const int MaxOutput = 16 * 1024 * 1024;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    public static async Task<PreparedImage> RenderAsync(byte[] file, RecognitionOptions o, CancellationToken ct)
    {
        var dll = typeof(ImageContent).Assembly.Location;
        var host = Environment.ProcessPath ?? "dotnet";
        var own = Path.GetFileNameWithoutExtension(host) == Path.GetFileNameWithoutExtension(dll);
        if (!own && Path.GetFileNameWithoutExtension(host) != "dotnet") host = "dotnet";
        string[] arguments = [Argument, o.MaxImageEdge.ToString(CultureInfo.InvariantCulture), o.JpegQuality.ToString(CultureInfo.InvariantCulture), o.MaxSourcePixels.ToString(CultureInfo.InvariantCulture)];
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(Limit);
        ProcessResult r;
        try
        {
            r = await ExternalProcess.RunAsync(host, own ? arguments : [dll, .. arguments], new Dictionary<string, string>
            {
                ["DOTNET_GCHeapHardLimit"] = HeapLimit, ["DOTNET_gcServer"] = "0", ["DOTNET_gcConcurrent"] = "0",
                ["DOTNET_EnableDiagnostics"] = "0", ["DOTNET_DbgEnableMiniDump"] = "0",
            }, file, MaxOutput, time.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DomainException("Das Bild konnte nicht rechtzeitig gelesen werden. Bitte verkleinere es.");
        }
        catch (InvalidDataException)
        {
            throw new DomainException("Das Bild konnte nicht gelesen werden.");
        }
        // Exit code 4: refused by the rules of the picture (too large, incomplete); the text is made here, nothing is taken from the process.
        if (r.ExitCode == 4) throw new DomainException(ImagePreparation.TooLarge(o));
        if (r.ExitCode == 5) throw new DomainException("Das Bild ist beschädigt oder unvollständig.");
        if (r.ExitCode != 0 || r.Output.Length < 12) throw new DomainException("Das Bild konnte nicht gelesen werden.");
        var (w, h) = (BinaryPrimitives.ReadInt32LittleEndian(r.Output), BinaryPrimitives.ReadInt32LittleEndian(r.Output.AsSpan(4)));
        var jpeg = r.Output[8..];
        if (w < 1 || h < 1 || Math.Max(w, h) > o.MaxImageEdge || jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8 || jpeg[2] != 0xFF)
            throw new DomainException("Das Bild konnte nicht gelesen werden.");
        return new(jpeg, w, h, Convert.ToHexStringLower(SHA256.HashData(jpeg)));
    }

    /// <summary>The second process: picture on standard input; 8 bytes (width, height) and the JPEG on standard output.</summary>
    public static async Task<int> RunAsync(string edge, string quality, string maxPixels)
    {
        try
        {
            using var input = new MemoryStream();
            await Console.OpenStandardInput().CopyToAsync(input);
            var o = new RecognitionOptions
            {
                MaxImageEdge = int.Parse(edge, CultureInfo.InvariantCulture), JpegQuality = int.Parse(quality, CultureInfo.InvariantCulture),
                MaxSourcePixels = long.Parse(maxPixels, CultureInfo.InvariantCulture),
            };
            var image = ImagePreparation.Render(input.ToArray(), o);
            var header = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(header, image.Width);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), image.Height);
            await using var output = Console.OpenStandardOutput();
            await output.WriteAsync(header);
            await output.WriteAsync(image.Bytes);
            return 0;
        }
        catch (DomainException ex)
        {
            await Console.Error.WriteLineAsync(ex.GetType().Name);
            return ex.Message.StartsWith("Das Bild ist zu groß", StringComparison.Ordinal) ? 4 : ex.Message.Contains("unvollständig", StringComparison.Ordinal) ? 5 : 3;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync(ex.GetType().Name);
            return 3;
        }
    }
}
