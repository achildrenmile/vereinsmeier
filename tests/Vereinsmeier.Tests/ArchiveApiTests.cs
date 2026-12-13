using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vereinsmeier.Api.Archive;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Tests;

/// <summary>A PDF with a text layer, one page per string; an empty string is a blank page. Invented content only.</summary>
internal static class TestPdf
{
    public static byte[] Make(params string[] pages)
    {
        var enc = Encoding.Latin1;
        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Text(string s) => pdf.Write(enc.GetBytes(s));
        void Object(string body) { offsets.Add(pdf.Length); Text($"{offsets.Count} 0 obj\n{body}\nendobj\n"); }
        Text("%PDF-1.4\n");
        Object("<</Type/Catalog/Pages 2 0 R>>");
        Object($"<</Type/Pages/Kids[{string.Join(' ', pages.Select((_, i) => $"{5 + i * 2} 0 R"))}]/Count {pages.Length}>>");
        Object("<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding/WinAnsiEncoding>>");
        Object("<<>>");
        for (var i = 0; i < pages.Length; i++)
        {
            var lines = pages[i].Split('\n').Select(l => $"({l.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)")}) Tj T*");
            var content = pages[i].Length == 0 ? "" : $"BT /F1 11 Tf 50 780 Td 15 TL {string.Join(' ', lines)} ET";
            Object($"<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]/Contents {6 + i * 2} 0 R/Resources<</Font<</F1 3 0 R>>>>>>");
            Object($"<</Length {enc.GetByteCount(content)}>>\nstream\n{content}\nendstream");
        }
        var xref = pdf.Length;
        Text($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n" + string.Concat(offsets.Select(o => $"{o:D10} 00000 n \n"))
            + $"trailer\n<</Root 1 0 R/Size {offsets.Count + 1}>>\nstartxref\n{xref}\n%%EOF");
        return pdf.ToArray();
    }
}

public sealed class ListLog : ILoggerProvider
{
    public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
    public ILogger CreateLogger(string categoryName) => new Sink(Lines);
    public void Dispose() { }
    private sealed class Sink(System.Collections.Concurrent.ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue(formatter(state, exception) + exception);
    }
}

internal sealed class PictureOcr(string text) : IReceiptOcr
{
    public Task<string?> ReadTextAsync(IncomingFile file, CancellationToken ct = default) => Task.FromResult<string?>(text);
}

/// <summary>UC-T-06 through the HTTP API and the worker. All documents and persons are invented.</summary>
[Trait("Category", "Integration")]
public class ArchiveApiTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string Secret = "Streng vertraulicher Absatz";
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    private sealed class App : IAsyncDisposable
    {
        public FixedClock Clock { get; } = new(Start);
        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient Http { get; }
        public ListLog Log { get; } = new();
        public string Root { get; } = Directory.CreateTempSubdirectory("vm-archive").FullName;

        public App(PostgresFixture pg, params (string Key, string Value)[] settings)
        {
            var connection = pg.NewDatabase("a");
            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseSetting("ConnectionStrings:Db", connection);
                b.UseSetting("VM_ROLE", "api");
                b.UseSetting("Db:MigrateOnStart", "false");
                b.UseSetting("PublicUrl", "https://app.example.org");
                b.UseSetting("Club:Iban", "AT611904300234573201");
                b.UseSetting("Storage:Root", Root);
                foreach (var (key, value) in settings) b.UseSetting(key, value);
                b.ConfigureTestServices(s =>
                {
                    s.AddSingleton<TimeProvider>(Clock);
                    s.AddSingleton<ILoggerProvider>(Log);
                    s.AddSingleton<IReceiptOcr>(new PictureOcr($"Quittung\nKassabon Nr. 7\nBaumarkt Muster\nSumme EUR 12,90\nDatum: 03.12.2020\n{Secret}"));
                    s.AddAuthentication(o => { o.DefaultAuthenticateScheme = "test"; o.DefaultChallengeScheme = "test"; })
                        .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("test", _ => { });
                });
            });
            Http = Factory.CreateClient();
        }

        public async Task<T> ScopeAsync<T>(Func<IServiceProvider, Task<T>> use)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            return await use(scope.ServiceProvider);
        }

        public Task<T> DbAsync<T>(Func<VereinsDb, Task<T>> use) => ScopeAsync(s => use(s.GetRequiredService<VereinsDb>()));
        public Task<bool> ProcessAsync() => ScopeAsync(s => s.GetRequiredService<ArchiveProcessor>().ProcessNextAsync());

        public async Task ProcessAllAsync() { while (await ProcessAsync()) { } }

        public Task<HttpResponseMessage> RawAsync(HttpMethod method, string url, object? body = null, string? roles = "praesident")
        {
            var r = new HttpRequestMessage(method, "/api" + url);
            if (roles is not null) { r.Headers.Add("X-Test-Roles", roles); r.Headers.Add("X-Test-Amr", "pwd,otp"); }
            if (body is not null) r.Content = body as HttpContent ?? JsonContent.Create(body);
            return Http.SendAsync(r);
        }

        public async Task<JsonElement> CallAsync(HttpMethod method, string url, object? body = null, string? roles = "praesident")
        {
            var r = await RawAsync(method, url, body, roles);
            var text = await r.Content.ReadAsStringAsync();
            Assert.True(r.IsSuccessStatusCode, $"{method} {url}: {r.StatusCode} {text}");
            return text == "" ? default : JsonDocument.Parse(text).RootElement;
        }

        public async Task FailsAsync(HttpMethod method, string url, object? body, string part)
        {
            var r = await RawAsync(method, url, body);
            var text = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == HttpStatusCode.UnprocessableEntity, $"{url}: {r.StatusCode} {text}");
            Assert.Contains(part, JsonDocument.Parse(text).RootElement.GetProperty("error").GetString());
        }

        public async Task<Guid> BatchAsync(string name = "Ordner 1") => (await CallAsync(HttpMethod.Post, "/archive/batches", new { name })).GetProperty("id").GetGuid();

        public Task<HttpResponseMessage> UploadRawAsync(Guid batch, byte[] content, string name = "scan.pdf")
        {
            var form = new MultipartFormDataContent { { new ByteArrayContent(content), "file", name } };
            return RawAsync(HttpMethod.Post, $"/archive/batches/{batch}/scans", form);
        }

        public async Task<Guid> UploadAsync(Guid batch, byte[] content, string name = "scan.pdf")
        {
            var r = await UploadRawAsync(batch, content, name);
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("scanId").GetGuid();
        }

        public async Task<List<JsonElement>> DocsAsync(Guid batch) =>
            (await CallAsync(HttpMethod.Get, $"/archive/batches/{batch}")).GetProperty("documents").EnumerateArray().ToList();

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await Factory.DisposeAsync();
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    private const string Resolution = "Beschlussprotokoll des Präsidiums\nDatum: 14.03.2019\nDas Präsidium beschließt einstimmig die Anschaffung eines Zeltes.\nAbstimmung: 4 Ja\n" + Secret;
    private const string Unclear = "Ein Zettel ohne erkennbare Art, nur Text über das Zelt am 01.02.2020.";

    private static Member Person(int n, string first, string last, MemberStatus status = MemberStatus.Active) => OnboardingApp.Member(n, first, last, $"{first}@example.org".ToLowerInvariant(), status);

    [Fact]
    public async Task A_file_is_split_classified_and_nothing_is_filed_without_a_person()
    {
        await using var app = new App(pg);
        var anna = Person(1, "Anna", "Musterfrau");
        await app.DbAsync(async db => { db.Members.Add(anna); await db.SaveChangesAsync(); return 0; });
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make(Resolution, "Seite 2\nNoch ein Absatz.", "", Unclear, "Rechnung Nr. 4711\nBaumarkt Muster\nRechnungsdatum 03.12.2020\nSumme EUR 12,90\nMwSt 20%\nKunde Anna Musterfrau"));
        Assert.True(await app.ProcessAsync());
        Assert.False(await app.ProcessAsync());

        var docs = await app.DocsAsync(batch);
        Assert.Equal(3, docs.Count);
        Assert.Equal(["Suggested", "Question", "Suggested"], docs.Select(d => d.GetProperty("status").GetString()));
        Assert.Equal((1, 2), (docs[0].GetProperty("firstPage").GetInt32(), docs[0].GetProperty("lastPage").GetInt32()));
        Assert.Equal("Resolution", docs[0].GetProperty("suggestedType").GetString());
        Assert.Equal("2019-03-14", docs[0].GetProperty("suggestedDate").GetString());
        Assert.Equal("Receipt", docs[2].GetProperty("suggestedType").GetString());
        Assert.Equal("Anna Musterfrau", docs[2].GetProperty("suggestedPersons")[0].GetProperty("label").GetString());
        Assert.Equal("few-hints", docs[1].GetProperty("unclear").GetString());

        // Nothing is filed by itself: no register entry, no receipt, the unclear one is in the question queue.
        Assert.Empty(await app.CallAsync(HttpMethod.Get, "/archive/documents").ContinueWith(t => t.Result.EnumerateArray().ToList()));
        Assert.Equal(1, (await app.CallAsync(HttpMethod.Get, "/archive/questions")).GetArrayLength());
        Assert.Equal(0, await app.DbAsync(db => db.Resolutions.CountAsync()));
        Assert.Equal(0, await app.DbAsync(db => db.Receipts.CountAsync()));

        // The unclear document is not filed before a person answers: without type and title the request is refused.
        var id = docs[1].GetProperty("id").GetGuid();
        await app.FailsAsync(HttpMethod.Post, $"/archive/documents/{id}/file", new { }, "Art");
        await app.FailsAsync(HttpMethod.Post, $"/archive/documents/{id}/file", new { type = "Letter" }, "Titel");
        Assert.Equal("Question", (await app.CallAsync(HttpMethod.Get, $"/archive/documents/{id}")).GetProperty("status").GetString());

        var filed = await app.CallAsync(HttpMethod.Post, $"/archive/documents/{id}/file", new { type = "Letter", title = "Zettel zum Zelt", date = "2020-02-01" });
        Assert.Equal("Filed", filed.GetProperty("status").GetString());
        Assert.Equal("tester", filed.GetProperty("filedBy").GetString());
        // A filed document cannot be filed twice.
        await app.FailsAsync(HttpMethod.Post, $"/archive/documents/{id}/file", new { type = "Letter", title = "Nochmal" }, "schon bearbeitet");
    }

    [Fact]
    public async Task The_text_of_the_documents_is_neither_logged_nor_audited_and_goes_when_all_are_decided()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make(Resolution));
        await app.ProcessAllAsync();
        var doc = (await app.DocsAsync(batch)).Single();
        Assert.Equal(1, await app.DbAsync(db => db.ArchivePages.CountAsync()));
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{doc.GetProperty("id").GetGuid()}/file",
            new { type = "Minutes", title = "Geheimer Titel Nummer Eins", date = "2019-03-14" });
        Assert.Equal(0, await app.DbAsync(db => db.ArchivePages.CountAsync()));

        var audit = string.Concat(await app.DbAsync(db => db.AuditEntries.Select(a => a.Changes).ToListAsync()));
        Assert.Contains("ArchiveDocument", string.Concat(await app.DbAsync(db => db.AuditEntries.Select(a => a.Entity).ToListAsync())));
        foreach (var leak in new[] { Secret, "Zeltes", "Geheimer Titel", "Beschlussprotokoll des", "scan.pdf" })
        {
            Assert.DoesNotContain(leak, audit);
            Assert.DoesNotContain(app.Log.Lines, l => l.Contains(leak));
        }
    }

    [Fact]
    public async Task Titles_of_applications_letters_and_others_never_reach_the_audit_log()
    {
        await using var app = new App(pg);
        var titles = new Dictionary<string, string> { ["Application"] = "Antrag Zacharias Quellenfrei", ["Letter"] = "Brief an Ottilie Unbekannt", ["Other"] = "Notiz zu Egbert Geheimnis" };
        foreach (var (type, title) in titles)
        {
            var id = await OneDocAsync(app, await app.BatchAsync(type), TestPdf.Make("Text " + type + " Nummer " + title.Length));
            await app.CallAsync(HttpMethod.Post, $"/archive/documents/{id}/file", new { type, title, date = "2020-01-01" });
        }
        var rows = await app.DbAsync(db => db.AuditEntries.Where(a => a.Entity == nameof(ArchiveDocument)).Select(a => new { a.Action, a.Changes }).ToListAsync());
        Assert.NotEmpty(rows);
        var all = string.Concat(rows.Select(r => r.Action + r.Changes));
        foreach (var name in new[] { "Zacharias", "Quellenfrei", "Ottilie", "Unbekannt", "Egbert", "Geheimnis" }) Assert.DoesNotContain(name, all);
        Assert.Contains(rows, r => r.Changes.Contains("Title"));
    }

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, 0, 0, 0, 10, 0, 0, 0, 10, 8, 2, 0, 0, 0];

    private static async Task<Guid> OneDocAsync(App app, Guid batch, byte[] pdf)
    {
        await app.UploadAsync(batch, pdf, "ein-beleg.pdf");
        await app.ProcessAllAsync();
        return (await app.DocsAsync(batch)).Single().GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task A_historic_resolution_keeps_its_date_has_its_own_numbering_and_the_register_stays_gapless()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make(Resolution, "", "Beschlussprotokoll der Generalversammlung\nDatum: 02.05.2018\nDie Versammlung beschließt einstimmig."));
        await app.ProcessAllAsync();
        var ids = (await app.DocsAsync(batch)).Select(d => d.GetProperty("id").GetGuid()).ToList();
        Assert.Equal(2, ids.Count);

        await app.FailsAsync(HttpMethod.Post, $"/archive/documents/{ids[0]}/file", new { type = "Resolution", title = "Zeltkauf", date = "2019-03-14" }, "beschlossen");
        await app.FailsAsync(HttpMethod.Post, $"/archive/documents/{ids[0]}/file", new { type = "Resolution", body = "Praesidium", title = "Zeltkauf", date = "2027-01-01" }, "Zukunft");
        await app.FailsAsync(HttpMethod.Post, $"/archive/documents/{ids[0]}/file", new { type = "Resolution", body = "Praesidium", title = "Zeltkauf" }, "Datum");

        // The second one is dated in the current year, which must not take a number of the current register.
        var first = await app.CallAsync(HttpMethod.Post, $"/archive/documents/{ids[0]}/file", new { type = "Resolution", body = "Praesidium", title = "Zeltkauf", date = "2019-03-14", originalNumber = "7/2019" });
        var second = await app.CallAsync(HttpMethod.Post, $"/archive/documents/{ids[1]}/file", new { type = "Resolution", body = "Praesidium", title = "Wahl", date = "2026-12-01" });
        Assert.Equal("P-Ü-001", first.GetProperty("resolutionLabel").GetString());
        Assert.Equal("P-Ü-002", second.GetProperty("resolutionLabel").GetString());

        var regular = await app.CallAsync(HttpMethod.Post, "/resolutions", new { body = "Praesidium", title = "Laufender Beschluss", text = "Text", yes = 3, no = 0, abstain = 0 });
        Assert.Equal("P-2026-001", regular.GetProperty("label").GetString());
        Assert.Equal("P-2026-002", (await app.CallAsync(HttpMethod.Post, "/resolutions", new { body = "Praesidium", title = "Noch einer", text = "Text", yes = 3, no = 0, abstain = 0 })).GetProperty("label").GetString());

        // The register shows the original date and the day of the entry, who entered it, the number on the paper and the scan.
        var found = (await app.CallAsync(HttpMethod.Get, "/resolutions/search?q=P-%C3%9C-001")).EnumerateArray().Single();
        Assert.True(found.GetProperty("historic").GetBoolean());
        Assert.Equal("2019-03-14", found.GetProperty("date").GetString());
        Assert.StartsWith("2026-12-12", found.GetProperty("enteredAt").GetString());
        Assert.Equal("tester", found.GetProperty("enteredBy").GetString());
        Assert.Equal("7/2019", found.GetProperty("originalNumber").GetString());
        Assert.NotEqual(Guid.Empty, found.GetProperty("scanId").GetGuid());
        Assert.Equal(4, (await app.CallAsync(HttpMethod.Get, "/resolutions/search")).GetArrayLength());
        var pdf = await app.RawAsync(HttpMethod.Get, $"/resolutions/{found.GetProperty("id").GetGuid()}/pdf");
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
    }

    [Fact]
    public async Task Receipts_of_a_closed_year_are_filed_without_bookings_and_of_an_open_year_go_to_the_inbox()
    {
        await using var app = new App(pg);
        await app.DbAsync(async db => { db.FiscalYears.Add(new FiscalYear { Year = 2020, ClosedAt = Start, ClosedBy = "x" }); await db.SaveChangesAsync(); return 0; });
        var closed = await OneDocAsync(app, await app.BatchAsync("a"), TestPdf.Make("Rechnung Nr. 1\nBaumarkt Muster\nRechnungsdatum 03.12.2020\nSumme EUR 12,90\nMwSt 20%"));
        var open = await OneDocAsync(app, await app.BatchAsync("b"), TestPdf.Make("Rechnung Nr. 2\nBaumarkt Muster\nRechnungsdatum 03.12.2026\nSumme EUR 20,00\nMwSt 20%"));

        await app.FailsAsync(HttpMethod.Post, $"/archive/documents/{closed}/file", new { type = "Receipt", title = "Beleg", date = "2020-12-03" }, "Betrag");
        await app.FailsAsync(HttpMethod.Post, $"/archive/documents/{closed}/file", new { type = "Receipt", title = "Beleg", date = "2020-12-03", amount = 12.905 }, "Nachkomma");
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{closed}/file", new { type = "Receipt", title = "Beleg", date = "2020-12-03", amount = 12.90, supplier = "Baumarkt Muster" });
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{open}/file", new { type = "Receipt", title = "Beleg", date = "2026-12-03", amount = 20.00, supplier = "Baumarkt Muster" });

        var receipts = await app.DbAsync(db => db.Receipts.AsNoTracking().OrderBy(r => r.Amount ?? r.SuggestedAmount).ToListAsync());
        var (c, o) = (receipts.Single(r => r.Status == ReceiptStatus.Confirmed), receipts.Single(r => r.Status == ReceiptStatus.Pending));
        Assert.Equal((new DateOnly(2020, 12, 3), 12.90m, "Baumarkt Muster"), (c.Date, c.Amount, c.Supplier));
        Assert.StartsWith("archive/2020/", c.StorageKey);
        Assert.Null(c.BankTransactionId);
        Assert.Equal("tester", c.ConfirmedBy);
        Assert.StartsWith("inbox/", o.StorageKey);
        Assert.Equal(20.00m, o.SuggestedAmount);
        foreach (var r in receipts) Assert.True(File.Exists(Path.Combine(app.Root, r.StorageKey)));
        // No booking was made.
        Assert.Equal(0, await app.DbAsync(db => db.CashEntries.CountAsync()));
        Assert.Equal(0, await app.DbAsync(db => db.BankTransactions.CountAsync()));
    }

    [Fact]
    public async Task Uploads_are_checked_by_their_content_and_by_the_limits()
    {
        await using var app = new App(pg, ("Club:Archive:MaxScansPerBatch", "3"), ("Club:Archive:MaxFileBytes", "4000"));
        var batch = await app.BatchAsync();
        await app.FailsAsync(HttpMethod.Post, $"/archive/batches/{batch}/scans", new MultipartFormDataContent { { new ByteArrayContent("kein Scan"u8.ToArray()), "file", "scan.pdf" } }, "Dateityp");
        await app.FailsAsync(HttpMethod.Post, $"/archive/batches/{batch}/scans", new MultipartFormDataContent { { new ByteArrayContent([]), "file", "scan.pdf" } }, "leer");
        await app.FailsAsync(HttpMethod.Post, $"/archive/batches/{batch}/scans", new MultipartFormDataContent { { new ByteArrayContent([.. "%PDF-1.4 "u8, .. new byte[5000]]), "file", "scan.pdf" } }, "größer");
        // HEIC is not read.
        await app.FailsAsync(HttpMethod.Post, $"/archive/batches/{batch}/scans", new MultipartFormDataContent { { new ByteArrayContent([0, 0, 0, 24, .. "ftypheic"u8, 0, 0, 0, 0]), "file", "a.heic" } }, "Dateityp");

        // The name never decides about the path or the type: the file stays what it is, under a key built from its hash.
        var pdf = TestPdf.Make(Resolution);
        var id = await app.UploadAsync(batch, pdf, "../../etc/passwd");
        var scan = await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync(s => s.Id == id));
        Assert.DoesNotContain("passwd", scan.StorageKey);
        Assert.StartsWith("archive-scans/", scan.StorageKey);
        Assert.Equal("passwd.pdf", scan.FileName);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pdf)).ToLowerInvariant(), scan.Sha256);
        Assert.Equal(pdf, await File.ReadAllBytesAsync(Path.Combine(app.Root, scan.StorageKey)));

        // The same file again is recognised, not stored a second time.
        var again = await (await app.UploadRawAsync(batch, pdf, "andere.pdf")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(again.GetProperty("duplicate").GetBoolean());
        Assert.Equal(id, again.GetProperty("scanId").GetGuid());
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveScans.CountAsync()));

        await app.UploadAsync(batch, TestPdf.Make("Zwei"), "2.pdf");
        await app.UploadAsync(batch, TestPdf.Make("Drei"), "3.pdf");
        await app.FailsAsync(HttpMethod.Post, $"/archive/batches/{batch}/scans", new MultipartFormDataContent { { new ByteArrayContent(TestPdf.Make("Vier")), "file", "4.pdf" } }, "höchstens 3");

        // Without the right role nothing is stored.
        Assert.Equal(HttpStatusCode.Forbidden, (await app.RawAsync(HttpMethod.Get, "/archive", null, "kassier")).StatusCode);
    }

    [Fact]
    public async Task A_broken_file_does_not_stop_the_worker_and_waits_for_a_person()
    {
        await using var app = new App(pg, ("Club:Archive:MaxPagesPerScan", "2"), ("Club:Archive:MaxPagesPerBatch", "3"));
        var batch = await app.BatchAsync();
        var broken = await app.UploadAsync(batch, [.. "%PDF-1.4\nthis is not a pdf at all"u8], "kaputt.pdf");
        app.Clock.Now = app.Clock.Now.AddSeconds(1);
        var large = await app.UploadAsync(batch, TestPdf.Make("Eins", "Zwei", "Drei"), "lang.pdf");
        app.Clock.Now = app.Clock.Now.AddSeconds(1);
        var good = await app.UploadAsync(batch, TestPdf.Make(Resolution, "Seite 2\nText"), "gut.pdf");
        app.Clock.Now = app.Clock.Now.AddSeconds(1);
        var tooMany = await app.UploadAsync(batch, TestPdf.Make(Resolution + " 2", "Seite 2\nText"), "batch.pdf");
        await app.ProcessAllAsync();

        var scans = await app.DbAsync(db => db.ArchiveScans.AsNoTracking().ToDictionaryAsync(s => s.Id));
        Assert.Equal((ScanStatus.Failed, "unreadable", 3), (scans[broken].Status, scans[broken].Failure, scans[broken].Attempts));
        Assert.Equal((ScanStatus.Failed, "too-many-pages", 1), (scans[large].Status, scans[large].Failure, scans[large].Attempts));
        Assert.Equal(ScanStatus.Done, scans[good].Status);
        Assert.Equal((ScanStatus.Failed, "batch-too-large"), (scans[tooMany].Status, scans[tooMany].Failure));
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveDocuments.CountAsync()));
        // The failed file is still there, unchanged, and a person can try again or remove it.
        Assert.True(File.Exists(Path.Combine(app.Root, scans[broken].StorageKey)));
        await app.CallAsync(HttpMethod.Post, $"/archive/scans/{broken}/retry");
        Assert.Equal(ScanStatus.Queued, (await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync(s => s.Id == broken))).Status);
        await app.ProcessAllAsync();
        await app.CallAsync(HttpMethod.Delete, $"/archive/scans/{broken}");
        Assert.False(File.Exists(Path.Combine(app.Root, scans[broken].StorageKey)));
        Assert.DoesNotContain(app.Log.Lines, l => l.Contains(Secret));
    }

    [Fact]
    public async Task After_a_restart_an_abandoned_claim_is_taken_up_again_and_nothing_is_processed_twice()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        var id = await app.UploadAsync(batch, TestPdf.Make(Resolution));
        // A worker that died: it claimed the scan a long time ago.
        await app.DbAsync(async db =>
        {
            var s = await db.ArchiveScans.SingleAsync();
            (s.Status, s.ClaimedAt, s.ClaimToken, s.Attempts) = (ScanStatus.Processing, Start.AddHours(-2), Guid.NewGuid(), 1);
            await db.SaveChangesAsync();
            return 0;
        });
        // A running one is left alone.
        app.Clock.Now = Start.AddHours(-2).AddMinutes(5);
        Assert.False(await app.ProcessAsync());
        app.Clock.Now = Start;
        Assert.True(await app.ProcessAsync());
        Assert.Equal((ScanStatus.Done, 2), await app.DbAsync(async db => { var s = await db.ArchiveScans.AsNoTracking().SingleAsync(); return (s.Status, s.Attempts); }));
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveDocuments.CountAsync()));

        // Two workers at the same time: one scan, one result.
        var second = await app.UploadAsync(batch, TestPdf.Make("Rechnung Nr. 9\nBaumarkt Muster\nRechnungsdatum 03.12.2020\nSumme EUR 1,00\nMwSt 20%"));
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => app.ProcessAsync()));
        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(2, await app.DbAsync(db => db.ArchiveDocuments.CountAsync()));
        Assert.Equal(2, await app.DbAsync(db => db.ArchivePages.CountAsync()));
        Assert.NotEqual(id, second);

        // A scan that keeps being abandoned ends as failed.
        var third = await app.UploadAsync(batch, TestPdf.Make("Anderer Text"));
        await app.DbAsync(async db =>
        {
            var s = await db.ArchiveScans.SingleAsync(x => x.Id == third);
            (s.Status, s.ClaimedAt, s.ClaimToken, s.Attempts) = (ScanStatus.Processing, Start.AddHours(-2), Guid.NewGuid(), 3);
            await db.SaveChangesAsync();
            return 0;
        });
        Assert.False(await app.ProcessAsync());
        var failed = await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync(x => x.Id == third));
        Assert.Equal((ScanStatus.Failed, "aborted"), (failed.Status, failed.Failure));
    }

    [Fact]
    public async Task Pictures_are_read_with_the_local_recognition_and_pages_can_be_split_and_joined_by_hand()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, Png, "foto.png");
        await app.UploadAsync(batch, TestPdf.Make("Rechnung Nr. 5\nBaumarkt Muster\nRechnungsdatum 03.12.2020\nSumme EUR 5,00\nMwSt 20%", "Rechnung Nr. 6\nBaumarkt Muster\nRechnungsdatum 04.12.2020\nSumme EUR 6,00\nMwSt 20%"));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        Assert.Equal(3, docs.Count);
        Assert.Contains(docs, d => d.GetProperty("scanName").GetString() == "foto.png" && d.GetProperty("suggestedType").GetString() == "Receipt");

        var pdf = docs.Where(d => d.GetProperty("scanName").GetString() == "scan.pdf").ToList();
        Assert.Equal(2, pdf.Count);
        var first = pdf[0].GetProperty("id").GetGuid();
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{first}/join");
        Assert.Equal(2, (await app.DocsAsync(batch)).Count);
        await app.FailsAsync(HttpMethod.Post, $"/archive/documents/{first}/join", null, "folgt keine");
        await app.FailsAsync(HttpMethod.Post, $"/archive/documents/{first}/split", new { page = 1 }, "nicht teilen");
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{first}/split", new { page = 2 });
        var after = (await app.DocsAsync(batch)).Where(d => d.GetProperty("scanName").GetString() == "scan.pdf").ToList();
        Assert.Equal([(1, 1), (2, 2)], after.Select(d => (d.GetProperty("firstPage").GetInt32(), d.GetProperty("lastPage").GetInt32())));

        // Discarding every document of a file removes the file; the original of a filed one stays.
        var picture = docs.Single(d => d.GetProperty("scanName").GetString() == "foto.png").GetProperty("id").GetGuid();
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{picture}/discard");
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveScans.CountAsync(s => s.FileName == "scan.pdf")));
        Assert.Equal(0, await app.DbAsync(db => db.ArchiveScans.CountAsync(s => s.FileName == "foto.png")));
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{after[0].GetProperty("id").GetGuid()}/file", new { type = "Other", title = "Beleg" });
        // The document says that its scan is kept as long as the other document of the same scan is.
        var filed = (await app.CallAsync(HttpMethod.Get, "/archive/documents?status=Filed")).EnumerateArray().Single();
        Assert.Equal(1, filed.GetProperty("otherDocuments").GetInt32());
        await app.FailsAsync(HttpMethod.Post, $"/archive/documents/{after[0].GetProperty("id").GetGuid()}/split", new { page = 2 }, "schon bearbeitet");
        await app.FailsAsync(HttpMethod.Delete, $"/archive/scans/{after[0].GetProperty("scanId").GetGuid()}", null, "Original bleibt");
    }

    [Fact]
    public async Task Retention_export_and_anonymisation_follow_the_type_of_the_document()
    {
        await using var app = new App(pg);
        var anna = Person(1, "Anna", "Musterfrau", MemberStatus.Left);
        anna.ExitDate = new DateOnly(2024, 1, 1);
        var bert = Person(2, "Bert", "Beispiel");
        await app.DbAsync(async db => { db.Members.AddRange(anna, bert); await db.SaveChangesAsync(); return 0; });

        async Task<Guid> FileAsync(string text, object input)
        {
            var batch = await app.BatchAsync(Guid.NewGuid().ToString("N")[..8]);
            var id = await OneDocAsync(app, batch, TestPdf.Make(text));
            await app.CallAsync(HttpMethod.Post, $"/archive/documents/{id}/file", input);
            return id;
        }
        var application = await FileAsync("Aufnahmeantrag Anna Musterfrau\nHiermit beantrage ich die Aufnahme.", new { type = "Application", title = "Antrag Anna Musterfrau", personIds = new[] { anna.Id } });
        var letter = await FileAsync("Sehr geehrte Damen und Herren,\nMit freundlichen Grüßen Anna Musterfrau\nam 01.02.2020", new { type = "Letter", title = "Schreiben von Anna Musterfrau", date = "2020-02-01", personIds = new[] { anna.Id } });
        var contract = await FileAsync("Mietvertrag\nVertragspartner Vermieter\nLaufzeit 5 Jahre\nvom 01.02.2020", new { type = "Contract", title = "Mietvertrag Halle", date = "2020-02-01" });
        var oldLetter = await FileAsync("Sehr geehrte Damen und Herren,\nMit freundlichen Grüßen\nanbei 01.03.2020", new { type = "Letter", title = "Altes Schreiben", date = "2020-03-01" });
        var memberLetter = await FileAsync("Sehr geehrte Damen und Herren,\nMit freundlichen Grüßen Bert\nam 01.04.2020", new { type = "Letter", title = "Brief von Bert Beispiel", date = "2020-04-01", personIds = new[] { bert.Id } });

        // Retention ends are set by the type: contracts seven years, applications and letters three, counted from the filing.
        var docs = await app.DbAsync(db => db.ArchiveDocuments.AsNoTracking().ToDictionaryAsync(d => d.Id));
        Assert.Equal(new DateOnly(2029, 12, 12), docs[application].RetainUntil);
        Assert.Equal(new DateOnly(2033, 12, 12), docs[contract].RetainUntil);

        // The export names the filed documents of the person.
        var export = JsonSerializer.Serialize(await app.DbAsync(db => PersonalData.ForMemberAsync(db, db.Members.First(m => m.Id == anna.Id), default)));
        Assert.Contains("Antrag Anna Musterfrau", export);
        Assert.Contains("Schreiben von Anna Musterfrau", export);
        Assert.DoesNotContain("Brief von Bert", export);

        // The daily job deletes what is due, but leaves contracts and the papers of somebody who is still a member.
        await app.DbAsync(async db =>
        {
            foreach (var d in await db.ArchiveDocuments.Where(d => d.Type != ArchiveType.Application).ToListAsync()) d.RetainUntil = new DateOnly(2026, 1, 1);
            await db.SaveChangesAsync();
            return 0;
        });
        Assert.Equal(4, (await app.CallAsync(HttpMethod.Get, "/archive")).GetProperty("due").GetInt32());
        var deleted = await app.ScopeAsync(s => s.GetServices<Vereinsmeier.Api.Applications.IDailyMemberJob>().Single(j => j.Name == "archive-retention").RunAsync());
        Assert.Equal(2, deleted); // the old letter, and the letter of Anna, who has left
        var left = (await app.DbAsync(db => db.ArchiveDocuments.AsNoTracking().Select(d => d.Id).ToListAsync()));
        Assert.Contains(contract, left);
        Assert.Contains(memberLetter, left);
        Assert.DoesNotContain(oldLetter, left);
        Assert.DoesNotContain(letter, left);
        await app.CallAsync(HttpMethod.Delete, $"/archive/documents/{contract}");
        await app.FailsAsync(HttpMethod.Delete, $"/archive/documents/{application}", null, "Aufbewahrungsfrist");

        // Anonymisation: the application goes with its scan.
        var applicationScan = docs[application].ScanId;
        var key = (await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync(s => s.Id == applicationScan))).StorageKey;
        Assert.True(File.Exists(Path.Combine(app.Root, key)));
        app.Clock.Now = new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);
        await app.ScopeAsync(s => s.GetRequiredService<RetentionService>().RunAsync());
        Assert.False(File.Exists(Path.Combine(app.Root, key)));
        Assert.DoesNotContain(applicationScan, await app.DbAsync(db => db.ArchiveScans.AsNoTracking().Select(s => s.Id).ToListAsync()));
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveDocuments.CountAsync()));
    }

    [Fact]
    public async Task The_account_of_the_app_cannot_change_the_audit_log_but_works_with_the_archive()
    {
        await using var app = new App(pg);
        var rights = await app.DbAsync(db => DatabaseAccounts.RightsAsync(db));
        Assert.True(rights.AuditTable);
        Assert.False(rights.ChangesAudit);
        Assert.False(rights.ChangesSchema);
        var batch = await app.BatchAsync();
        await OneDocAsync(app, batch, TestPdf.Make(Resolution));
        Assert.True(await app.DbAsync(db => db.AuditEntries.AnyAsync(a => a.Entity == nameof(ArchiveScan))));
        Assert.Null(await app.DbAsync(db => AuditChain.FirstBrokenAsync(db)));
    }
}
