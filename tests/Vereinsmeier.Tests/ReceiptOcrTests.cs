using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

/// <summary>Parsing rules on invented OCR output of Austrian receipts.</summary>
public class ReceiptOcrRuleTests
{
    private static readonly DateOnly Received = new(2026, 12, 7);

    [Fact]
    public void Hardware_store_receipt()
    {
        const string text = """
            Baumarkt Muster GmbH
            Industriestraße 5
            9500 Villach
            UID: ATU00000000
            Rechnung Nr. 4711
            Datum: 03.12.2026 14:32
            Schrauben 4x40          3,49
            Kabelbinder             9,41
            SUMME EUR              12,90
            BAR EUR                20,00
            RÜCKGELD EUR            7,10
            MwSt 20% 2,15
            """;
        var s = ReceiptRules.FromOcrText(text, Received);
        Assert.Equal(new DateOnly(2026, 12, 3), s.Date);
        Assert.Equal(12.90m, s.Amount);
        Assert.Equal("Baumarkt Muster GmbH", s.Supplier);
    }

    [Fact]
    public void Supermarket_with_total_on_next_line_and_short_year()
    {
        const string text = """
            *** Lebensmittel Beispiel ***
            Filiale 123
            Hauptplatz 1, 9800 Spittal
            Milch                   1,29
            Brot                    2,49
            Zwischensumme           3,78
            Summe
            3,78
            Bankomat                3,78
            28.11.26 09:15
            """;
        var s = ReceiptRules.FromOcrText(text, Received);
        Assert.Equal(new DateOnly(2026, 11, 28), s.Date);
        Assert.Equal(3.78m, s.Amount);
        Assert.Equal("Lebensmittel Beispiel", s.Supplier);
    }

    [Fact]
    public void Invoice_with_thousands_and_tax_lines()
    {
        const string text = """
            Elektro Beispiel KG
            Rechnung
            Lieferung 10.10.2026
            Rechnungsdatum 15.10.2026
            Netto 1.028,75
            USt 20 % 205,75
            Gesamtbetrag EUR 1.234,50
            """;
        var s = ReceiptRules.FromOcrText(text, Received);
        Assert.Equal(new DateOnly(2026, 10, 15), s.Date);
        Assert.Equal(1234.50m, s.Amount);
        Assert.Equal("Elektro Beispiel KG", s.Supplier);
    }

    [Fact]
    public void Without_total_keyword_the_currency_line_counts()
    {
        const string text = "Tankstelle Beispiel\nDiesel 35,20 l\nEUR 58.40\n02.12.2026";
        var s = ReceiptRules.FromOcrText(text, Received);
        Assert.Equal(58.40m, s.Amount);
        Assert.Equal(new DateOnly(2026, 12, 2), s.Date);
        Assert.Equal("Tankstelle Beispiel", s.Supplier);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("~~ ## 12 ##\n|||\n24.12.2027\n1999-01-01")]
    public void Noise_future_dates_and_empty_text_give_nothing(string? text)
    {
        var s = ReceiptRules.FromOcrText(text, Received);
        Assert.Null(s.Date);
        Assert.Null(s.Amount);
        Assert.Null(s.Supplier);
    }

    [Fact]
    public void Dates_are_not_amounts() =>
        Assert.Null(ReceiptRules.FromOcrText("Summe 12.03.2026", Received).Amount);
}

public class TesseractReceiptOcrTests
{
    private static TesseractReceiptOcr Ocr(ReceiptOcrOptions o) => new(Options.Create(o), NullLogger<TesseractReceiptOcr>.Instance);

    private static readonly byte[] Png = PngHeader(100, 100);

    private static byte[] PngHeader(uint width, uint height)
    {
        byte[] b = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, 0, 0, 0, 0, 0, 0, 0, 0, 8, 2, 0, 0, 0];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(20), height);
        return b;
    }

    /// <summary>A stand-in for the tesseract binary: a shell script.</summary>
    private static string Script(string body)
    {
        ExternalProgram.Require("sh");
        var path = Path.Combine(Directory.CreateTempSubdirectory("vm-ocr").FullName, "fake-tesseract");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public async Task Disabled_by_default()
    {
        Assert.Null(await Ocr(new ReceiptOcrOptions()).ReadTextAsync(new IncomingFile("a.png", "image/png", Png)));
    }

    [RequiresProgramFact("sh")]
    public async Task Runs_the_command_with_languages_and_cleans_up_the_temp_file()
    {
        if (OperatingSystem.IsWindows()) return;
        var tmp = Directory.CreateTempSubdirectory("vm-ocr-tmp").FullName;
        var cmd = Script("""test -f "$1" && echo "file ok"; echo "$2 $3 $4 $5 $6"; echo "SUMME EUR 12,90" """);
        var text = await Ocr(new() { Enabled = true, Command = cmd, TempPath = tmp }).ReadTextAsync(new IncomingFile("a.png", "image/png", Png));
        Assert.NotNull(text);
        Assert.Contains("file ok", text);
        Assert.Contains("stdout -l deu+eng --psm 4", text);
        Assert.Equal(12.90m, ReceiptRules.FromOcrText(text, new DateOnly(2026, 12, 7)).Amount);
        Assert.Empty(Directory.GetFiles(tmp));
    }

    [RequiresProgramFact("sh")]
    public async Task Times_out_and_returns_null()
    {
        if (OperatingSystem.IsWindows()) return;
        var cmd = Script("sleep 20; echo late");
        var started = DateTime.UtcNow;
        var text = await Ocr(new() { Enabled = true, Command = cmd, TimeoutSeconds = 1 }).ReadTextAsync(new IncomingFile("a.png", "image/png", Png));
        Assert.Null(text);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [RequiresProgramFact("sh")]
    public async Task Cancelled_caller_leaves_no_process_and_no_early_free_slot()
    {
        if (OperatingSystem.IsWindows()) return;
        var pid = Path.Combine(Directory.CreateTempSubdirectory("vm-ocr-pid").FullName, "pid");
        var ocr = Ocr(new() { Enabled = true, Command = Script($"echo $$ > {pid}.tmp; mv {pid}.tmp {pid}; exec sleep 30"), MaxParallel = 1 });
        using var cts = new CancellationTokenSource();
        var run = ocr.ReadTextAsync(new IncomingFile("a.png", "image/png", Png), cts.Token);
        for (var i = 0; i < 300 && !File.Exists(pid); i++) await Task.Delay(50);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(Directory.Exists("/proc/" + (await File.ReadAllTextAsync(pid)).Trim()));
    }

    [RequiresProgramFact("sh")]
    public async Task Huge_pictures_are_not_decoded()
    {
        if (OperatingSystem.IsWindows()) return;
        var ocr = Ocr(new() { Enabled = true, Command = Script("echo read") });
        Assert.NotNull(await ocr.ReadTextAsync(new IncomingFile("a.png", "image/png", PngHeader(5000, 10_000))));
        Assert.Null(await ocr.ReadTextAsync(new IncomingFile("a.png", "image/png", PngHeader(5001, 10_000))));
        Assert.Null(await ocr.ReadTextAsync(new IncomingFile("a.png", "image/png", PngHeader(uint.MaxValue, uint.MaxValue))));
        Assert.Null(await ocr.ReadTextAsync(new IncomingFile("a.jpg", "image/jpeg", [0xFF, 0xD8, 0xFF, 0xC0, 0, 17, 8, 0xFF, 0xFF, 0xFF, 0xFF, 3, 0, 0])));
    }

    /// <summary>A complete PDF whose only page has the given stream as content, or shows it as a grey picture.</summary>
    private static byte[] PackedPdf(int megabytes, byte fill, bool picture)
    {
        using var packed = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Fastest, true))
        {
            var block = new byte[1 << 20];
            Array.Fill(block, fill);
            for (var i = 0; i < megabytes; i++) z.Write(block);
        }
        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Text(string s) => pdf.Write(System.Text.Encoding.ASCII.GetBytes(s));
        void Object(string head, byte[]? stream = null)
        {
            offsets.Add(pdf.Length);
            Text($"{offsets.Count} 0 obj\n{head}\n");
            if (stream is not null) { Text("stream\n"); pdf.Write(stream); Text("\nendstream\n"); }
            Text("endobj\n");
        }
        Text("%PDF-1.4\n");
        Object("<</Type/Catalog/Pages 2 0 R>>");
        Object("<</Type/Pages/Kids[3 0 R]/Count 1>>");
        Object($"<</Type/Page/Parent 2 0 R/MediaBox[0 0 100 100]/Contents 4 0 R/Resources<<{(picture ? "/XObject<</I 5 0 R>>" : "")}>>>>");
        if (picture)
        {
            var draw = "q 100 0 0 100 0 0 cm /I Do Q"u8.ToArray();
            Object($"<</Length {draw.Length}>>", draw);
            Object($"<</Type/XObject/Subtype/Image/Width 1024/Height {megabytes * 1024}/ColorSpace/DeviceGray/BitsPerComponent 8/Filter/FlateDecode/Length {packed.Length}>>", packed.ToArray());
        }
        else Object($"<</Filter/FlateDecode/Length {packed.Length}>>", packed.ToArray());
        var xref = pdf.Length;
        Text($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n" + string.Concat(offsets.Select(o => $"{o:D10} 00000 n \n"))
            + $"trailer\n<</Root 1 0 R/Size {offsets.Count + 1}>>\nstartxref\n{xref}\n%%EOF");
        return pdf.ToArray();
    }

    [RequiresProgramFact("sh")]
    public async Task Picture_in_a_pdf_is_read()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal("read", (await Ocr(new() { Enabled = true, Command = Script("echo read") })
            .ReadTextAsync(new IncomingFile("r.pdf", "application/pdf", PackedPdf(1, 200, picture: true))))?.Trim());
    }

    [RequiresProgramTheory("sh")]
    [InlineData(400, true)]
    [InlineData(700, false)]
    public async Task Small_pdf_with_huge_content_ends_at_the_limits(int megabytes, bool picture)
    {
        if (OperatingSystem.IsWindows()) return;
        var pdf = PackedPdf(megabytes, (byte)' ', picture);
        Assert.True(pdf.Length < 20 * 1024 * 1024);
        var before = GC.GetTotalAllocatedBytes();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(await Ocr(new() { Enabled = true, Command = Script("echo read"), TimeoutSeconds = 10 }).ReadTextAsync(new IncomingFile("r.pdf", "application/pdf", pdf)));
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 20);
        // Counted for the whole test run, so with room for tests that run at the same time.
        Assert.InRange(GC.GetTotalAllocatedBytes() - before, 0, 800_000_000);
    }

    [RequiresProgramFact("sh")]
    public async Task Helper_programs_do_not_see_the_configuration()
    {
        if (OperatingSystem.IsWindows()) return;
        Environment.SetEnvironmentVariable("ConnectionStrings__Test", "secret");
        var r = await ExternalProcess.RunAsync("env", [], new Dictionary<string, string> { ["EXTRA"] = "1" }, null, 100_000, default);
        var env = System.Text.Encoding.UTF8.GetString(r.Output);
        Assert.Contains("EXTRA=1", env);
        Assert.DoesNotContain("ConnectionStrings", env);
        await Assert.ThrowsAsync<InvalidDataException>(() => ExternalProcess.RunAsync("yes", [], new Dictionary<string, string>(), null, 100_000, default));
    }

    [RequiresProgramFact("sh")]
    public async Task Failing_or_missing_command_returns_null()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Null(await Ocr(new() { Enabled = true, Command = Script("echo broken >&2; exit 1") }).ReadTextAsync(new IncomingFile("a.png", "image/png", Png)));
        Assert.Null(await Ocr(new() { Enabled = true, Command = "/nonexistent/tesseract" }).ReadTextAsync(new IncomingFile("a.png", "image/png", Png)));
    }

    [RequiresProgramFact("sh")]
    public async Task Heic_is_skipped()
    {
        byte[] heic = [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c', 0, 0, 0, 0];
        var cmd = OperatingSystem.IsWindows() ? "x" : Script("echo should-not-run");
        Assert.Null(await Ocr(new() { Enabled = true, Command = cmd }).ReadTextAsync(new IncomingFile("a.heic", "image/heic", heic)));
    }

    [Fact]
    public async Task Pdf_with_text_layer_needs_no_tesseract()
    {
        var club = new ClubOptions { Name = "Musterverein", Iban = "AT611904300234573201" };
        var pdf = FeeNoticePdf.Render(club, new Member { FirstName = "Anna", LastName = "Musterfrau" },
            new FeeClaim { Year = 2027, Amount = 30m, DueDate = new DateOnly(2026, 12, 11), Reference = "MV-2027-0001" }, new DateOnly(2026, 12, 7), null);
        var text = await Ocr(new() { Enabled = true, Command = "/nonexistent/tesseract" }).ReadTextAsync(new IncomingFile("r.pdf", "application/pdf", pdf));
        Assert.NotNull(text);
        Assert.Contains("Mitgliedsbeitrag 2027", text);
        Assert.Contains("Musterverein", text);
    }
}

/// <summary>Fake OCR for ingest tests.</summary>
public sealed class FakeOcr(string? text) : IReceiptOcr
{
    public int Calls { get; private set; }

    public Task<string?> ReadTextAsync(IncomingFile file, CancellationToken ct = default)
    {
        Calls++;
        return Task.FromResult(text);
    }
}

[Trait("Category", "Integration")]
public class ReceiptOcrIngestTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string OcrText = "Baumarkt Muster GmbH\nDatum 03.12.2026\nSUMME EUR 12,90";

    private Task<VereinsDb> NewDbAsync(TimeProvider clock)
    {
        var connection = pg.NewDatabase("o");
        var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(connection).UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(new SystemActor(), clock)).Options);
        return Task.FromResult(db);
    }

    private static IncomingFile Photo(int seed)
    {
        var bytes = new byte[2000];
        new Random(seed).NextBytes(bytes);
        bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF;
        return new IncomingFile("IMG.jpg", "image/jpeg", bytes);
    }

    [Fact]
    public async Task Ocr_fills_gaps_but_never_overrides_the_sender()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        await using var db = await NewDbAsync(clock);
        var store = new LocalFileStore(Directory.CreateTempSubdirectory("vm-ocr-store").FullName);
        db.BankTransactions.Add(new BankTransaction { ExternalId = "x1", Amount = -12.90m, BookingDate = new DateOnly(2026, 12, 4), CounterpartyName = "BAUMARKT" });
        await db.SaveChangesAsync();
        var ocr = new FakeOcr(OcrText);
        var service = new ReceiptService(db, store, clock, new SystemActor(), ocr);

        // Only a supplier in the subject: amount and date come from OCR, supplier stays the sender's.
        var a = (await service.IngestAsync(Photo(1), ReceiptSource.Mail, "kassier@example.org", "Vereinsheim Material")).Receipt!;
        Assert.Equal("Vereinsheim Material", a.SuggestedSupplier);
        Assert.False(a.SuggestedSupplierByOcr);
        Assert.Equal(12.90m, a.SuggestedAmount);
        Assert.True(a.SuggestedAmountByOcr);
        Assert.Equal(new DateOnly(2026, 12, 3), a.SuggestedDate);
        Assert.True(a.SuggestedDateByOcr);
        Assert.NotNull(a.SuggestedBankTransactionId); // OCR amount finds the bank line
        Assert.Equal(ReceiptStatus.Pending, a.Status);  // still waits for the Kassier

        // Amount in the subject wins over the recognised one.
        var b = (await service.IngestAsync(Photo(2), ReceiptSource.Upload, "kassier", "9,99")).Receipt!;
        Assert.Equal(9.99m, b.SuggestedAmount);
        Assert.False(b.SuggestedAmountByOcr);
        Assert.Equal("Baumarkt Muster GmbH", b.SuggestedSupplier);
        Assert.True(b.SuggestedSupplierByOcr);

        // Everything given: no OCR run at all.
        var calls = ocr.Calls;
        var c = (await service.IngestAsync(Photo(3), ReceiptSource.Upload, "kassier", "Baumarkt 12,90 3.12.2026")).Receipt!;
        Assert.Equal(calls, ocr.Calls);
        Assert.False(c.SuggestedDateByOcr || c.SuggestedAmountByOcr || c.SuggestedSupplierByOcr);

        // OCR without result changes nothing.
        var none = new ReceiptService(db, store, clock, new SystemActor(), new FakeOcr(null));
        var d = (await none.IngestAsync(Photo(4), ReceiptSource.Upload, "kassier", null)).Receipt!;
        Assert.Null(d.SuggestedAmount);
        Assert.False(d.SuggestedAmountByOcr);
    }
}
