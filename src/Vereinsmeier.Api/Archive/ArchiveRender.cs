using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Archive;

/// <summary>A page to copy; <paramref name="ExpectContent"/> is true when the page had something on it when the scan was read.</summary>
public sealed record RenderPage(int Number, bool ExpectContent);

/// <summary>One page as drawn by the renderer: the picture, its size on paper, a small fingerprint and whether it is empty.</summary>
public sealed record RenderedPage(int Number, byte[] Jpeg, int Width, int Height, int Components, double PointsWide, double PointsHigh, string Fingerprint, bool Blank);

/// <summary>
/// The picture copy of some pages of a PDF. Cutting pages out of the object graph is not safe: pages share fonts, resource
/// dictionaries and whole content streams, and forms, stamps and comments of the kept pages would be lost. So the kept pages are
/// drawn by a local renderer (poppler's pdftoppm, a separate program with its own address-space and time limit, annotations and
/// form fields included) and a new PDF is built from the pictures alone. Nothing of the old file is copied, so nothing of the
/// removed pages can stay hidden in it. The recognised text lives in the database, not in the copy.
/// The renderer is also the only source for what a page looks like: a small fingerprint of every page is stored when the scan is read,
/// and a page is kept only if it is drawn the same way later.
/// </summary>
public static partial class ArchiveRender
{
    private const int MaxPictureBytes = 40 * 1024 * 1024;
    /// <summary>Steps of the picture copy, from the first try down to the smallest one: share of the long side and JPEG quality lowered by. 0.8 of the default is 200 dpi on A4, below that text is hard to read.</summary>
    private static readonly (double Side, int Quality)[] Ladder = [(1.0, 0), (1.0, 15), (0.89, 20), (0.8, 25)];
    public static int Steps => Ladder.Length;

    /// <summary>The size limit of the pictures of the pages that stay together.</summary>
    public static long Limit(ArchiveOptions o) => Math.Min(o.PictureLimitBytes > 0 ? o.PictureLimitBytes : MaxPictureBytes, ArchiveOptions.HardMaxFileBytes - 1024 * 1024);
    private const int Probe = 1200;
    /// <summary>How different two fingerprints may be and still be the same page (renderer updates, noise); 0 is the same, 1 nothing in common.</summary>
    public const double SameLimit = 0.15;
    private const int Grid = 16;

    /// <summary>Why nothing can be drawn at all (null: everything needed is there). Without the limits of prlimit no page is drawn.</summary>
    public static string? Problem(ArchiveOptions o)
    {
        if (!File.Exists(Prlimit)) return "Das Programm prlimit fehlt: Seiten werden aus Sicherheitsgründen nicht ohne Speichergrenze gezeichnet.";
        foreach (var command in new[] { o.RenderCommand, o.InfoCommand })
            if (!Found(command)) return $"Das Programm {Path.GetFileName(command)} (poppler-utils) fehlt: Seiten lassen sich nicht aus einem Scan entfernen.";
        return null;
    }

    private const string Prlimit = "/usr/bin/prlimit";

    private static bool Found(string command) =>
        Path.IsPathRooted(command) ? File.Exists(command)
            : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).Any(d => File.Exists(Path.Combine(d, command)));

    /// <summary>A private folder for one job below <see cref="ArchiveOptions.RenderPath"/> (mode 700); it may hold a whole scan.</summary>
    private static DirectoryInfo Work(ArchiveOptions o)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("The renderer runs on Linux only.");
        var root = o.RenderPath ?? Path.Combine(Path.GetTempPath(), "vm-archive-work");
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return Directory.CreateDirectory(Path.Combine(root, "job-" + Guid.NewGuid().ToString("N")), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Removes folders of jobs that were interrupted (restart, kill): they may hold a full scan.</summary>
    public static void CleanUp(ArchiveOptions o, TimeProvider clock)
    {
        var limit = clock.GetUtcNow().UtcDateTime.AddHours(-1);
        var roots = new List<(string Path, string Pattern)> { (o.RenderPath ?? Path.Combine(Path.GetTempPath(), "vm-archive-work"), "job-*"), (Path.GetTempPath(), "vm-render-*") };
        foreach (var (root, pattern) in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var d in Directory.GetDirectories(root, pattern))
                try { if (Directory.GetLastWriteTimeUtc(d) < limit) Directory.Delete(d, true); } catch (IOException) { /* next time */ } catch (UnauthorizedAccessException) { /* not ours */ }
        }
    }

    /// <summary>The pictures of the pages, one after the other, at the given step of the ladder (0 is the best picture).</summary>
    /// <exception cref="InvalidDataException">The file cannot be drawn, or the pictures are too large.</exception>
    public static async Task<List<RenderedPage>> RenderAsync(byte[] pdf, IEnumerable<int> pages, ArchiveOptions o, CancellationToken ct, int step = 0)
    {
        if (Problem(o) is { } problem) throw new InvalidDataException(problem);
        var numbers = pages.ToList();
        if (numbers.Count == 0 || numbers.Any(p => p < 1)) throw new ArgumentException("pages");
        var folder = Work(o);
        try
        {
            var input = Path.Combine(folder.FullName, "in.pdf");
            await File.WriteAllBytesAsync(input, pdf, ct);
            var result = new List<RenderedPage>();
            long total = 0;
            // One page after the other: the memory of the renderer is one page, whatever the size of the file.
            foreach (var n in numbers)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, o.RenderPageTimeoutSeconds)));
                var page = await RenderPageAsync(folder.FullName, input, n, o, limit.Token, ct, step);
                total += page.Jpeg.Length;
                // Which pages stay is decided later; here only memory is protected. The limit counts the pages of the copy (Build).
                if (total > 4 * Limit(o)) throw new InvalidDataException("The pictures are too large.");
                result.Add(page);
            }
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidDataException("Rendering took too long.");
        }
        finally
        {
            try { folder.Delete(true); } catch (IOException) { /* cleaned up later */ }
        }
    }

    /// <summary>A picture copy of the pages; a page that is expected to have content but comes out empty refuses the copy.</summary>
    public static async Task<byte[]> PictureCopyAsync(byte[] pdf, IReadOnlyList<RenderPage> pages, ArchiveOptions o, CancellationToken ct)
    {
        var rendered = await RenderAsync(pdf, pages.Select(p => p.Number), o, ct);
        for (var i = 0; i < rendered.Count; i++)
            if (pages[i].ExpectContent && rendered[i].Blank) throw new InvalidDataException("The page came out empty.");
        if (rendered.Sum(r => (long)r.Jpeg.Length) > Limit(o)) throw new InvalidDataException("The copy is too large.");
        return Build(rendered);
    }

    private static async Task<RenderedPage> RenderPageAsync(string folder, string input, int number, ArchiveOptions o, CancellationToken limit, CancellationToken outer, int step = 0)
    {
        var n = number.ToString(CultureInfo.InvariantCulture);
        var jpeg = Path.Combine(folder, $"p{n}");
        var (shrink, lower) = Ladder[Math.Clamp(step, 0, Ladder.Length - 1)];
        var quality = Math.Clamp(Math.Clamp(o.RenderJpegQuality, 30, 95) - lower, 30, 95).ToString(CultureInfo.InvariantCulture);
        var side = (int)Math.Round(Math.Clamp(o.RenderLongSide, 600, 6000) * shrink);
        await RunAsync(o, o.RenderCommand, ["-f", n, "-l", n, "-singlefile", "-cropbox", "-jpeg", "-jpegopt", $"quality={quality}", "-scale-to", side.ToString(CultureInfo.InvariantCulture), input, jpeg], limit, outer);
        var small = Path.Combine(folder, $"b{n}");
        await RunAsync(o, o.RenderCommand, ["-f", n, "-l", n, "-singlefile", "-cropbox", "-gray", "-scale-to", Probe.ToString(CultureInfo.InvariantCulture), input, small], limit, outer);
        var info = await RunAsync(o, o.InfoCommand, ["-f", n, "-l", n, input], limit, outer);

        if (!File.Exists(jpeg + ".jpg") || !File.Exists(small + ".pgm")) throw new InvalidDataException("No picture.");
        var bytes = await File.ReadAllBytesAsync(jpeg + ".jpg", outer);
        var (w, h, c) = JpegSize(bytes) ?? throw new InvalidDataException("No picture.");
        // A usable picture: a closed JPEG whose long side is what was asked for.
        if (c is not (1 or 3) || bytes.Length < 200 || bytes[^2] != 0xFF || bytes[^1] != 0xD9 || Math.Abs(Math.Max(w, h) - side) > 2 || Math.Min(w, h) < 8)
            throw new InvalidDataException("The picture is not usable.");
        var (fingerprint, blank) = Analyse(await File.ReadAllBytesAsync(small + ".pgm", outer));

        var (pw, ph) = Points(info);
        // The size on paper stays: the long side as the file says it, the proportion of the picture.
        var longSide = Math.Clamp(Math.Max(pw, ph), 36, 14400);
        var ratio = (double)w / h;
        return ratio >= 1 ? new(number, bytes, w, h, c, longSide, longSide / ratio, fingerprint, blank) : new(number, bytes, w, h, c, longSide * ratio, longSide, fingerprint, blank);
    }

    /// <summary>
    /// Page count and the size of every page as the renderer sees them, for comparison with the other reader of the app. Pages are numbered
    /// by one source only; if the two disagree the file is not cut.
    /// </summary>
    public static async Task<List<(double Wide, double High)>> SizesAsync(byte[] pdf, int count, ArchiveOptions o, CancellationToken ct)
    {
        if (Problem(o) is { } problem) throw new InvalidDataException(problem);
        var folder = Work(o);
        try
        {
            var input = Path.Combine(folder.FullName, "in.pdf");
            await File.WriteAllBytesAsync(input, pdf, ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, o.RenderPageTimeoutSeconds)));
            var text = await RunAsync(o, o.InfoCommand, ["-f", "1", "-l", Math.Max(1, count).ToString(CultureInfo.InvariantCulture), input], limit.Token, ct);
            var pages = int.Parse(PagesLine().Match(text).Groups[1].Value, CultureInfo.InvariantCulture);
            var sizes = SizeLine().Matches(text).Select(m => (double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))).ToList();
            if (pages != count || sizes.Count != count) throw new InvalidDataException("The readers disagree about the pages.");
            return sizes;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidOperationException or KeyNotFoundException)
        {
            throw new InvalidDataException("No page list.");
        }
        finally
        {
            try { folder.Delete(true); } catch (IOException) { /* cleaned up later */ }
        }
    }

    /// <summary>Fingerprint and emptiness of every page, from the small picture only (the pictures of the copy are drawn later).</summary>
    public static async Task<List<(string Fingerprint, bool Blank)>> ProbeAsync(byte[] pdf, int count, ArchiveOptions o, CancellationToken ct)
    {
        if (Problem(o) is { } problem) throw new InvalidDataException(problem);
        var folder = Work(o);
        try
        {
            var input = Path.Combine(folder.FullName, "in.pdf");
            await File.WriteAllBytesAsync(input, pdf, ct);
            var result = new List<(string, bool)>();
            for (var n = 1; n <= count; n++)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, o.RenderPageTimeoutSeconds)));
                var number = n.ToString(CultureInfo.InvariantCulture);
                var small = Path.Combine(folder.FullName, $"b{number}");
                await RunAsync(o, o.RenderCommand, ["-f", number, "-l", number, "-singlefile", "-cropbox", "-gray", "-scale-to", Probe.ToString(CultureInfo.InvariantCulture), input, small], limit.Token, ct);
                if (!File.Exists(small + ".pgm")) throw new InvalidDataException("No picture.");
                result.Add(Analyse(await File.ReadAllBytesAsync(small + ".pgm", ct)));
            }
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidDataException("Rendering took too long.");
        }
        finally
        {
            try { folder.Delete(true); } catch (IOException) { /* cleaned up later */ }
        }
    }

    [GeneratedRegex(@"^Pages:\s+(\d+)", RegexOptions.Multiline)]
    private static partial Regex PagesLine();

    private static async Task<string> RunAsync(ArchiveOptions o, string command, string[] arguments, CancellationToken limit, CancellationToken outer)
    {
        // The memory limit is not optional: a page can ask for any amount, and a container has a limit of its own.
        var mib = Math.Max(64, o.RenderMemoryMiB);
        var r = await ExternalProcess.RunAsync(Prlimit, [$"--as={mib * 1024L * 1024}", "--cpu=120", "--fsize=134217728", "--", command, .. arguments],
            new Dictionary<string, string>(), null, 1024 * 1024, limit);
        outer.ThrowIfCancellationRequested();
        // Errors of the renderer count even when it still draws something: a damaged file may be drawn wrongly.
        if (r.ExitCode != 0 || r.Error.Contains("Error", StringComparison.Ordinal)) throw new InvalidDataException($"{Path.GetFileName(command)} failed (code {r.ExitCode}).");
        return Encoding.UTF8.GetString(r.Output);
    }

    [GeneratedRegex(@"Page\s+\d+\s+size:\s+([0-9.]+)\s+x\s+([0-9.]+)\s+pts")]
    private static partial Regex SizeLine();

    private static (double Wide, double High) Points(string info)
    {
        var m = SizeLine().Match(info);
        return m.Success && double.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var w) && double.TryParse(m.Groups[2].Value, CultureInfo.InvariantCulture, out var h) && w > 0 && h > 0
            ? (w, h) : (595, 842);
    }

    /// <summary>
    /// The small grey picture of the page (binary PGM): a fingerprint (the average ink of 16 x 16 blocks, one byte each, as hex) and whether the
    /// page is empty. Empty means that almost nothing differs from the background, which is the most common grey, however light or dark it is.
    /// </summary>
    internal static (string Fingerprint, bool Blank) Analyse(byte[] pgm)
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
        if (Token() != "P5" || !int.TryParse(Token(), out var w) || !int.TryParse(Token(), out var h) || Token() != "255") throw new InvalidDataException("No picture.");
        pos++;
        if (w < Grid || h < Grid || pgm.Length - pos < (long)w * h) throw new InvalidDataException("No picture.");
        var histogram = new int[256];
        var sums = new double[Grid * Grid];
        var counts = new int[Grid * Grid];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var v = pgm[pos + y * w + x];
                histogram[v]++;
                var b = (y * Grid / h) * Grid + x * Grid / w;
                sums[b] += v;
                counts[b]++;
            }
        var background = Array.IndexOf(histogram, histogram.Max());
        var different = 0;
        for (var v = 0; v < 256; v++) if (Math.Abs(v - background) >= 5) different += histogram[v];
        // Ink relative to the background, so that a grey sheet and a white one look the same.
        var bytes = new byte[Grid * Grid];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)Math.Clamp(Math.Round(Math.Abs(background - sums[i] / Math.Max(1, counts[i]))), 0, 255);
        return (Convert.ToHexString(bytes), different < 3);
    }

    /// <summary>0 for the same picture, 1 for nothing in common; anything that is not a fingerprint counts as different.</summary>
    public static double Difference(string a, string b)
    {
        if (a.Length != Grid * Grid * 2 || b.Length != a.Length) return 1;
        try
        {
            byte[] x = Convert.FromHexString(a), y = Convert.FromHexString(b);
            double distance = 0, ink = 0;
            for (var i = 0; i < x.Length; i++) { distance += Math.Abs(x[i] - y[i]); ink += x[i] + y[i]; }
            return distance / (ink + 1);
        }
        catch (FormatException)
        {
            return 1;
        }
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
    public static byte[] Build(IReadOnlyList<RenderedPage> pictures)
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
