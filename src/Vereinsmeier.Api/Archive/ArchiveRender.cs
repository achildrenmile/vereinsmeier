using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Archive;

/// <summary>A page to copy; <paramref name="ExpectContent"/> is true when the recognised text says that the page is not empty.</summary>
public sealed record RenderPage(int Number, bool ExpectContent);

/// <summary>
/// The picture copy of some pages of a PDF. Cutting pages out of the object graph is not safe: pages share fonts, resource
/// dictionaries and whole content streams, and forms, stamps and comments of the kept pages would be lost. So the kept pages are
/// drawn by a local renderer (poppler's pdftoppm, a separate program with its own address-space and time limit, annotations and
/// form fields included) and a new PDF is built from the pictures alone. Nothing of the old file is copied, so nothing of the
/// removed pages can stay hidden in it. The recognised text lives in the database, not in the copy.
/// </summary>
public static partial class ArchiveRender
{
    private const long AddressSpace = 3L * 1024 * 1024 * 1024;
    private const int MaxPictureBytes = 40 * 1024 * 1024;
    private const int Probe = 400;

    /// <exception cref="InvalidDataException">The file cannot be drawn, a page comes out empty although it is not, or the copy is too large.</exception>
    public static async Task<byte[]> PictureCopyAsync(byte[] pdf, IReadOnlyList<RenderPage> pages, ArchiveOptions o, CancellationToken ct)
    {
        if (pages.Count == 0 || pages.Any(p => p.Number < 1)) throw new ArgumentException("pages");
        var folder = Directory.CreateTempSubdirectory("vm-render-");
        try
        {
            var input = Path.Combine(folder.FullName, "in.pdf");
            await File.WriteAllBytesAsync(input, pdf, ct);
            var pictures = new List<Picture>();
            long total = 0;
            // One page after the other: the memory of the renderer is one page, whatever the size of the file.
            foreach (var page in pages)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, o.RenderPageTimeoutSeconds)));
                var picture = await RenderAsync(folder.FullName, input, page, o, limit.Token, ct);
                total += picture.Jpeg.Length;
                if (total > Math.Min(MaxPictureBytes, ArchiveOptions.HardMaxFileBytes - 1024 * 1024)) throw new InvalidDataException("The copy is too large.");
                pictures.Add(picture);
            }
            return Build(pictures);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidDataException("Rendering took too long.");
        }
        finally
        {
            try { folder.Delete(true); } catch (IOException) { /* best effort; the folder holds nothing but this copy */ }
        }
    }

    private sealed record Picture(byte[] Jpeg, int Width, int Height, int Components, double PointsWide, double PointsHigh);

    private static async Task<Picture> RenderAsync(string folder, string input, RenderPage page, ArchiveOptions o, CancellationToken limit, CancellationToken outer)
    {
        var n = page.Number.ToString(CultureInfo.InvariantCulture);
        var jpeg = Path.Combine(folder, $"p{n}");
        var quality = Math.Clamp(o.RenderJpegQuality, 30, 95).ToString(CultureInfo.InvariantCulture);
        var side = Math.Clamp(o.RenderLongSide, 600, 6000).ToString(CultureInfo.InvariantCulture);
        await RunAsync(o.RenderCommand, ["-f", n, "-l", n, "-singlefile", "-cropbox", "-jpeg", "-jpegopt", $"quality={quality}", "-scale-to", side, input, jpeg], limit, outer);
        var small = Path.Combine(folder, $"b{n}");
        await RunAsync(o.RenderCommand, ["-f", n, "-l", n, "-singlefile", "-cropbox", "-gray", "-scale-to", Probe.ToString(CultureInfo.InvariantCulture), input, small], limit, outer);
        var info = await RunAsync(o.InfoCommand, ["-f", n, "-l", n, input], limit, outer);

        if (!File.Exists(jpeg + ".jpg") || !File.Exists(small + ".pgm")) throw new InvalidDataException("No picture.");
        var bytes = await File.ReadAllBytesAsync(jpeg + ".jpg", outer);
        var (w, h, c) = JpegSize(bytes) ?? throw new InvalidDataException("No picture.");
        if (c is not (1 or 3)) throw new InvalidDataException("Unexpected colours.");
        // A page that is empty in the copy although the text says it is not: something did not draw. Never silently.
        if (page.ExpectContent && IsBlank(await File.ReadAllBytesAsync(small + ".pgm", outer))) throw new InvalidDataException("The page came out empty.");

        var (pw, ph) = Points(info, n);
        // The size on paper stays: the long side as the file says it, the proportion of the picture.
        var longSide = Math.Clamp(Math.Max(pw, ph), 36, 14400);
        var ratio = (double)w / h;
        return ratio >= 1 ? new(bytes, w, h, c, longSide, longSide / ratio) : new(bytes, w, h, c, longSide * ratio, longSide);
    }

    private static async Task<string> RunAsync(string command, string[] arguments, CancellationToken limit, CancellationToken outer)
    {
        var limited = File.Exists("/usr/bin/prlimit");
        var r = await ExternalProcess.RunAsync(limited ? "/usr/bin/prlimit" : command,
            limited ? [$"--as={AddressSpace}", "--cpu=120", "--", command, .. arguments] : arguments, new Dictionary<string, string>(), null, 1024 * 1024, limit);
        outer.ThrowIfCancellationRequested();
        if (r.ExitCode != 0) throw new InvalidDataException($"{Path.GetFileName(command)} exited with code {r.ExitCode}.");
        return Encoding.UTF8.GetString(r.Output);
    }

    [GeneratedRegex(@"Page\s+\d+\s+size:\s+([0-9.]+)\s+x\s+([0-9.]+)\s+pts")]
    private static partial Regex SizeLine();

    private static (double Wide, double High) Points(string info, string number)
    {
        var m = SizeLine().Match(info);
        return m.Success && double.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var w) && double.TryParse(m.Groups[2].Value, CultureInfo.InvariantCulture, out var h) && w > 0 && h > 0
            ? (w, h) : (595, 842);
    }

    /// <summary>The small grey picture of the page (binary PGM): blank when nearly every pixel is white.</summary>
    internal static bool IsBlank(byte[] pgm)
    {
        // "P5\n<w> <h>\n255\n" then one byte per pixel.
        var pos = 0;
        string Token()
        {
            while (pos < pgm.Length && char.IsWhiteSpace((char)pgm[pos])) pos++;
            var start = pos;
            while (pos < pgm.Length && !char.IsWhiteSpace((char)pgm[pos])) pos++;
            return Encoding.ASCII.GetString(pgm, start, pos - start);
        }
        if (Token() != "P5") throw new InvalidDataException("No picture.");
        _ = Token();
        _ = Token();
        _ = Token();
        pos++;
        var dark = 0;
        for (var i = pos; i < pgm.Length; i++) if (pgm[i] < 245) dark++;
        return dark < 5;
    }

    /// <summary>Size and number of colour channels from the frame header of a JPEG; null if it is none.</summary>
    internal static (int Width, int Height, int Components)? JpegSize(byte[] jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return null;
        var i = 2;
        while (i + 9 < jpeg.Length)
        {
            if (jpeg[i] != 0xFF) { i++; continue; }
            var marker = jpeg[i + 1];
            if (marker is 0xFF) { i++; continue; }
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) { i += 2; continue; }
            var length = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                return ((jpeg[i + 7] << 8) | jpeg[i + 8], (jpeg[i + 5] << 8) | jpeg[i + 6], jpeg[i + 9]);
            i += 2 + length;
        }
        return null;
    }

    /// <summary>A PDF with one picture per page, nothing else.</summary>
    private static byte[] Build(List<Picture> pictures)
    {
        using var output = new MemoryStream();
        var offsets = new List<long>();
        void Write(string text) => output.Write(Encoding.ASCII.GetBytes(text));
        void Start(int number) { offsets.Add(output.Position); Write($"{number} 0 obj\n"); }
        Write("%PDF-1.4\n");
        Start(1);
        Write("<</Type/Catalog/Pages 2 0 R>>\nendobj\n");
        Start(2);
        Write($"<</Type/Pages/Count {pictures.Count}/Kids[{string.Join(' ', pictures.Select((_, i) => $"{3 + i * 3} 0 R"))}]>>\nendobj\n");
        for (var i = 0; i < pictures.Count; i++)
        {
            var (p, page) = (pictures[i], 3 + i * 3);
            string F(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);
            var draw = $"q {F(p.PointsWide)} 0 0 {F(p.PointsHigh)} 0 0 cm /Im Do Q";
            Start(page);
            Write($"<</Type/Page/Parent 2 0 R/MediaBox[0 0 {F(p.PointsWide)} {F(p.PointsHigh)}]/Resources<</XObject<</Im {page + 2} 0 R>>>>/Contents {page + 1} 0 R>>\nendobj\n");
            Start(page + 1);
            Write($"<</Length {draw.Length}>>\nstream\n{draw}\nendstream\nendobj\n");
            Start(page + 2);
            Write($"<</Type/XObject/Subtype/Image/Width {p.Width}/Height {p.Height}/ColorSpace/{(p.Components == 1 ? "DeviceGray" : "DeviceRGB")}/BitsPerComponent 8/Filter/DCTDecode/Length {p.Jpeg.Length}>>\nstream\n");
            output.Write(p.Jpeg);
            Write("\nendstream\nendobj\n");
        }
        var xref = output.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) Write($"{o:D10} 00000 n \n");
        Write($"trailer\n<</Root 1 0 R/Size {offsets.Count + 1}>>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }
}
