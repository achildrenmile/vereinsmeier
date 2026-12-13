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
                    s.AddSingleton<IReceiptOcr>(new PictureOcr(settings.Any(x => x.Key == "Test:NoText") ? "" : $"Quittung\nKassabon Nr. 7\nBaumarkt Muster\nSumme EUR 12,90\nDatum: 03.12.2020\n{Secret}"));
                    if (settings.Any(x => x.Key == "Test:LostCommit")) s.ConfigureDbContext<VereinsDb>(o => o.AddInterceptors(new LostCommit()));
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

        var regular = await app.CallAsync(HttpMethod.Post, "/resolutions", new { body = "Praesidium", title = "Laufender Beschluss", text = "Text", yes = 3, no = 0, abstain = 0, reason = "keine Sitzung nötig" });
        Assert.Equal("P-2026-001", regular.GetProperty("label").GetString());
        Assert.Equal("P-2026-002", (await app.CallAsync(HttpMethod.Post, "/resolutions", new { body = "Praesidium", title = "Noch einer", text = "Text", yes = 3, no = 0, abstain = 0, reason = "keine Sitzung nötig" })).GetProperty("label").GetString());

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
        var export = JsonSerializer.Serialize(await app.DbAsync(db => PersonalData.ForMemberAsync(db, db.Members.First(m => m.Id == anna.Id), false, default)));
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

    // --- Documents of other people, taken-over resolutions and anonymisation ---

    private const string Bill = "Rechnung Nr. 4711\nBaumarkt Muster\nRechnungsdatum 03.12.2026\nSumme EUR 12,90\nMwSt 20%";
    private const string ApplicationPage = "Aufnahmeantrag Anna Musterfrau\nHiermit beantrage ich die Aufnahme. Geburtsdatum 01.01.1980 Testgasse 5";

    private static string AllText(byte[] pdf)
    {
        using var d = UglyToad.PdfPig.PdfDocument.Open(pdf);
        return string.Join("\n", d.GetPages().Select(p => p.Text));
    }

    private static async Task<Member> LeftMemberAsync(App app)
    {
        var anna = Person(1, "Anna", "Musterfrau", MemberStatus.Left);
        anna.ExitDate = new DateOnly(2024, 1, 1);
        await app.DbAsync(async db => { db.Members.Add(anna); await db.SaveChangesAsync(); return 0; });
        return anna;
    }

    private static async Task AnonymiseAsync(App app, Guid member)
    {
        app.Clock.Now = new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);
        await app.ScopeAsync(s => s.GetRequiredService<RetentionService>().RunAsync());
        Assert.NotNull(await app.DbAsync(db => db.Members.Where(m => m.Id == member).Select(m => m.AnonymisedAt).SingleAsync()));
    }

    [Fact]
    public async Task A_receipt_made_from_one_page_holds_only_that_page()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make(Bill, ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        Assert.Equal(2, docs.Count);
        var scan = docs[0].GetProperty("scanId").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await app.RawAsync(HttpMethod.Get, $"/archive/scans/{scan}/file", null, "kassier")).StatusCode);
        var filed = await app.CallAsync(HttpMethod.Post, $"/archive/documents/{docs[0].GetProperty("id").GetGuid()}/file", new { type = "Receipt", title = "Beleg", date = "2026-12-03", amount = 12.90, supplier = "Baumarkt" });
        var r = await app.RawAsync(HttpMethod.Get, $"/receipts/{filed.GetProperty("receiptId").GetGuid()}/file", null, "kassier");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.DoesNotContain("Aufnahmeantrag", AllText(await r.Content.ReadAsByteArrayAsync()));
    }

    [Fact]
    public async Task The_application_of_an_anonymised_member_is_gone_from_every_stored_file()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make(Bill, ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{docs[0].GetProperty("id").GetGuid()}/file", new { type = "Receipt", title = "Beleg", date = "2026-12-03", amount = 12.90, supplier = "Baumarkt" });
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{docs[1].GetProperty("id").GetGuid()}/file", new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        await AnonymiseAsync(app, anna.Id);
        var left = Directory.GetFiles(app.Root, "*.pdf", SearchOption.AllDirectories).Where(f => AllText(File.ReadAllBytes(f)).Contains("Aufnahmeantrag Anna")).Select(f => Path.GetRelativePath(app.Root, f)).ToList();
        Assert.True(left.Count == 0, string.Join(" | ", left));
    }

    [Fact]
    public async Task Title_and_file_name_of_a_filed_letter_lose_the_name_of_an_anonymised_member()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make("Betreff: Austritt von Anna Musterfrau\nSehr geehrte Damen und Herren,\nmit freundlichen Grüßen\nam 01.02.2020"), "Musterfrau-Austritt.pdf");
        await app.ProcessAllAsync();
        var id = (await app.DocsAsync(batch)).Single().GetProperty("id").GetGuid();
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{id}/file", new { type = "Letter", title = "Austritt Anna Musterfrau", date = "2020-02-01", personIds = new[] { anna.Id } });
        await AnonymiseAsync(app, anna.Id);
        var d = await app.CallAsync(HttpMethod.Get, $"/archive/documents/{id}");
        Assert.Equal("Anonymisiert", d.GetProperty("title").GetString());
        Assert.DoesNotContain("Musterfrau", d.GetRawText());
    }

    [Fact]
    public async Task Titles_of_contracts_and_shared_applications_lose_the_name()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var bert = Person(2, "Bert", "Beispiel");
        await app.DbAsync(async db => { db.Members.Add(bert); await db.SaveChangesAsync(); return 0; });
        var a = await OneDocAsync(app, await app.BatchAsync("a"), TestPdf.Make("Zettel eins ohne Art und Hinweis"));
        var b = await OneDocAsync(app, await app.BatchAsync("b"), TestPdf.Make("Zettel zwei ohne Art und Hinweis"));
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{a}/file", new { type = "Application", title = "Familienantrag Anna Musterfrau", personIds = new[] { anna.Id, bert.Id } });
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{b}/file", new { type = "Contract", title = "Leihvertrag Anna Musterfrau", date = "2020-01-01", personIds = new[] { anna.Id } });
        await AnonymiseAsync(app, anna.Id);
        var titles = await app.DbAsync(db => db.ArchiveDocuments.Select(x => x.Title).ToListAsync());
        Assert.True(titles.All(t => !t!.Contains("Musterfrau")), string.Join(" | ", titles));
    }

    [Fact]
    public async Task An_undecided_document_of_an_anonymised_member_loses_its_recognised_text()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var id = await OneDocAsync(app, await app.BatchAsync(), TestPdf.Make(ApplicationPage));
        Assert.Contains(anna.Id, (await app.DbAsync(db => db.ArchiveDocuments.AsNoTracking().SingleAsync(d => d.Id == id))).SuggestedPersonIds);
        await AnonymiseAsync(app, anna.Id);
        // Years later, after every daily job.
        app.Clock.Now = new DateTimeOffset(2040, 1, 20, 10, 0, 0, TimeSpan.Zero);
        await app.ScopeAsync(s => s.GetServices<Vereinsmeier.Api.Applications.IDailyMemberJob>().Single(j => j.Name == "archive-retention").RunAsync());
        var text = string.Concat(await app.DbAsync(db => db.ArchivePages.Select(p => p.Text).ToListAsync())) + string.Concat(await app.DbAsync(db => db.ArchiveDocuments.Select(p => p.SuggestedTitle).ToListAsync()));
        Assert.DoesNotContain("Musterfrau", text);
    }

    [Fact]
    public async Task A_taken_over_resolution_cannot_admit_or_expel_somebody_today()
    {
        await using var app = new App(pg);
        var applicant = Person(1, "Carl", "Bewerber", MemberStatus.Applied);
        (applicant.Number, applicant.EntryDate) = (null, null);
        var member = Person(2, "Dora", "Aktiv");
        member.EntryDate = new DateOnly(2010, 1, 1);
        await app.DbAsync(async db => { db.Members.AddRange(applicant, member); await db.SaveChangesAsync(); return 0; });
        // Any sheet of paper, filed by one person, without votes, quorum or conflict check.
        var id = await OneDocAsync(app, await app.BatchAsync(), TestPdf.Make("Einkaufszettel Brot und Butter"));
        var filed = await app.CallAsync(HttpMethod.Post, $"/archive/documents/{id}/file", new { type = "Resolution", body = "Praesidium", title = "Irgendetwas", date = "2019-03-14" });
        var resolution = filed.GetProperty("resolutionId").GetGuid();

        var admit = await app.RawAsync(HttpMethod.Post, $"/members/{applicant.Id}/admit", new { resolutionId = resolution, type = "Ordinary" });
        var exit = await app.RawAsync(HttpMethod.Post, $"/members/{member.Id}/exit", new { reason = "Expelled", date = "2019-03-14", resolutionId = resolution });
        var result = await app.DbAsync(db => db.Members.AsNoTracking().OrderBy(m => m.LastName).Select(m => $"{m.LastName}: {m.Status} entry {m.EntryDate} exit {m.ExitDate}").ToListAsync());
        Assert.True(admit.StatusCode == HttpStatusCode.UnprocessableEntity && exit.StatusCode == HttpStatusCode.UnprocessableEntity, $"admit {admit.StatusCode}, exit {exit.StatusCode}; {string.Join(" | ", result)}");
    }

    [Fact]
    public async Task Numbers_outside_the_lists_are_refused()
    {
        await using var app = new App(pg);
        var a = await OneDocAsync(app, await app.BatchAsync("a"), TestPdf.Make("Zettel eins ohne Art und Hinweis"));
        var b = await OneDocAsync(app, await app.BatchAsync("b"), TestPdf.Make("Zettel zwei ohne Art und Hinweis"));
        var r1 = await app.RawAsync(HttpMethod.Post, $"/archive/documents/{a}/file", new { type = 99, title = "x" });
        var r2 = await app.RawAsync(HttpMethod.Post, $"/archive/documents/{b}/file", new { type = "Resolution", body = 99, outcome = 77, date = "2019-01-01", title = "x" });
        Assert.True(!r1.IsSuccessStatusCode && !r2.IsSuccessStatusCode, $"{r1.StatusCode} {await r1.Content.ReadAsStringAsync()} | {r2.StatusCode} {await r2.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task The_file_name_stays_out_of_the_audit_log_when_filed_as_receipt()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make(Bill), "Spende-Ottilie-Quellenfrei.pdf");
        await app.ProcessAllAsync();
        var id = (await app.DocsAsync(batch)).Single().GetProperty("id").GetGuid();
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{id}/file", new { type = "Receipt", title = "Beleg", date = "2026-12-03", amount = 12.90, supplier = "Baumarkt" });
        var rows = await app.DbAsync(db => db.AuditEntries.Where(a => a.Changes.Contains("Quellenfrei")).Select(a => a.Entity).ToListAsync());
        Assert.True(rows.Count == 0, string.Join(",", rows));
    }

    [Fact]
    public async Task Anonymising_while_the_last_open_page_is_discarded_leaves_no_file()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make(ApplicationPage, "", "Zettel ohne Art und Hinweis"));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        Assert.Equal(2, docs.Count);
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{docs[0].GetProperty("id").GetGuid()}/file", new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        app.Clock.Now = new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);
        // The audit lock is held, so both have read before either one writes.
        var connection = app.Factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["ConnectionStrings:Db"]!;
        await using var gate = new Npgsql.NpgsqlConnection(connection);
        await gate.OpenAsync();
        await using var tx = await gate.BeginTransactionAsync();
        await new Npgsql.NpgsqlCommand("SELECT pg_advisory_xact_lock(7300802)", gate, tx).ExecuteNonQueryAsync();
        var discard = Task.Run(() => app.RawAsync(HttpMethod.Post, $"/archive/documents/{docs[1].GetProperty("id").GetGuid()}/discard"));
        var anonymise = Task.Run(() => app.ScopeAsync(s => s.GetRequiredService<RetentionService>().RunAsync()));
        await Task.Delay(3000);
        await tx.CommitAsync();
        Assert.True((await discard).IsSuccessStatusCode);
        await anonymise;
        Assert.NotNull(await app.DbAsync(db => db.Members.Where(m => m.Id == anna.Id).Select(m => m.AnonymisedAt).SingleAsync()));
        var states = await app.DbAsync(db => db.ArchiveDocuments.Select(d => d.Status.ToString()).ToListAsync());
        var files = Directory.GetFiles(app.Root, "*.pdf", SearchOption.AllDirectories);
        Assert.True(files.Length == 0, $"{files.Length} file(s), documents: {string.Join(",", states)}");
    }

    // --- Concurrency and downloads ---

    [Fact]
    public async Task Parallel_filing_splitting_and_discarding_give_one_decision_and_gapless_numbers()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make(Enumerable.Range(1, 12).Select(i => i % 2 == 1 ? $"Beschluss Nr. {i}\nDatum: 14.03.2019\nDas Praesidium beschliesst einstimmig." : "Seite 2\nText der Fortsetzung").ToArray()));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        Assert.Equal(6, docs.Count);
        var all = new List<Task<HttpResponseMessage>>();
        foreach (var d in docs)
        {
            var url = $"/archive/documents/{d.GetProperty("id").GetGuid()}";
            var body = new { type = "Resolution", body = "Praesidium", title = "T", date = "2019-03-14" };
            all.Add(app.RawAsync(HttpMethod.Post, url + "/file", body));
            all.Add(app.RawAsync(HttpMethod.Post, url + "/split", new { page = d.GetProperty("lastPage").GetInt32() }));
            all.Add(app.RawAsync(HttpMethod.Post, url + "/file", body));
            all.Add(app.RawAsync(HttpMethod.Post, url + "/join"));
            all.Add(app.RawAsync(HttpMethod.Post, url + "/discard"));
        }
        var results = await Task.WhenAll(all);
        Assert.DoesNotContain(results, r => (int)r.StatusCode >= 500);
        var numbers = await app.DbAsync(db => db.Resolutions.OrderBy(r => r.Number).Select(r => r.Number).ToListAsync());
        Assert.Equal(Enumerable.Range(1, numbers.Count), numbers);
        var ranges = await app.DbAsync(db => db.ArchiveDocuments.OrderBy(d => d.FirstPage).Select(d => new { d.FirstPage, d.LastPage, d.Status, d.ResolutionId }).ToListAsync());
        for (var i = 1; i < ranges.Count; i++) Assert.True(ranges[i].FirstPage > ranges[i - 1].LastPage, "overlap");
        Assert.Equal(numbers.Count, ranges.Count(r => r.ResolutionId != null));
        Assert.All(ranges.Where(r => r.Status == DocumentStatus.Filed), r => Assert.NotNull(r.ResolutionId));
    }

    [Fact]
    public async Task A_file_that_looks_like_a_web_page_is_served_as_a_download_that_runs_nothing()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        var id = await app.UploadAsync(batch, [.. "<html><script>alert(1)</script>\n%PDF-1.4\n"u8], "seite.html");
        var r = await app.RawAsync(HttpMethod.Get, $"/archive/scans/{id}/file");
        Assert.Equal("application/pdf", r.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", r.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("default-src 'none'", r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.UploadRawAsync(batch, [.. "<svg xmlns='http://www.w3.org/2000/svg' onload='alert(1)'/>"u8], "a.svg")).StatusCode);
        foreach (var role in new[] { "kassier", "rechnungspruefer", "mitglied", "schriftfuehrer" })
            Assert.Equal(HttpStatusCode.Forbidden, (await app.RawAsync(HttpMethod.Get, $"/archive/scans/{id}/file", null, role)).StatusCode);
    }

    [Fact]
    public async Task Taken_over_resolutions_are_listed_only_where_an_old_decision_is_the_source()
    {
        await using var app = new App(pg);
        var id = await OneDocAsync(app, await app.BatchAsync(), TestPdf.Make("Einkaufszettel Brot und Butter"));
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{id}/file", new { type = "Resolution", body = "Praesidium", title = "Alt", date = "2019-03-14" });
        Assert.Equal(0, (await app.CallAsync(HttpMethod.Get, "/resolutions")).GetArrayLength());
        Assert.Equal(1, (await app.CallAsync(HttpMethod.Get, "/resolutions?historic=true")).GetArrayLength());
    }

    [Fact]
    public async Task A_taken_over_resolution_cannot_be_the_reason_for_a_booking_or_a_change_of_type()
    {
        await using var app = new App(pg);
        var member = Person(1, "Dora", "Aktiv");
        member.EntryDate = new DateOnly(2010, 1, 1);
        await app.DbAsync(async db => { db.Members.Add(member); await db.SaveChangesAsync(); return 0; });
        var id = await OneDocAsync(app, await app.BatchAsync(), TestPdf.Make("Einkaufszettel Brot und Butter"));
        var resolution = (await app.CallAsync(HttpMethod.Post, $"/archive/documents/{id}/file", new { type = "Resolution", body = "Praesidium", title = "Alt", date = "2019-03-14" })).GetProperty("resolutionId").GetGuid();
        var change = await app.RawAsync(HttpMethod.Post, $"/members/{member.Id}/type", new { type = "Supporting", resolutionId = resolution });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, change.StatusCode);
        var link = await app.RawAsync(HttpMethod.Put, $"/resolutions/{resolution}/links", new { memberIds = Array.Empty<Guid>(), cashEntryIds = new[] { Guid.NewGuid() } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, link.StatusCode);
    }

    [Fact]
    public async Task A_page_that_cannot_be_removed_is_an_open_task_that_is_never_silent_and_is_done_later()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        var pdf = TestPdf.Make(Bill, ApplicationPage);
        var scan = await app.UploadAsync(batch, pdf);
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{docs[0].GetProperty("id").GetGuid()}/file", new { type = "Other", title = "Zettel" });
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{docs[1].GetProperty("id").GetGuid()}/file", new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        var path = Path.Combine(app.Root, (await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync(s => s.Id == scan))).StorageKey);
        await File.WriteAllBytesAsync(path, [.. "%PDF-1.4\nbroken"u8]);

        await AnonymiseAsync(app, anna.Id);
        var overview = await app.CallAsync(HttpMethod.Get, "/archive");
        Assert.Equal(1, overview.GetProperty("removalsOpen").GetInt32());
        var doc = await app.CallAsync(HttpMethod.Get, $"/archive/documents/{docs[1].GetProperty("id").GetGuid()}");
        Assert.True(doc.GetProperty("removalPending").GetBoolean());
        Assert.Equal("Anonymisiert", doc.GetProperty("title").GetString());
        Assert.Equal(0, (await app.CallAsync(HttpMethod.Post, "/archive/removals/retry")).GetProperty("done").GetInt32());

        await File.WriteAllBytesAsync(path, pdf);
        var retried = await app.CallAsync(HttpMethod.Post, "/archive/removals/retry");
        Assert.Equal(1, retried.GetProperty("done").GetInt32());
        Assert.Equal(0, retried.GetProperty("open").GetInt32());
        var files = Directory.GetFiles(app.Root, "*.pdf", SearchOption.AllDirectories).Where(f => AllText(File.ReadAllBytes(f)).Contains("Aufnahmeantrag")).ToList();
        Assert.Empty(files);
        var reduced = await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync());
        Assert.NotNull(reduced.ReducedAt);
        Assert.Equal(1, reduced.PageCount);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(app.Root, reduced.StorageKey)))).ToLowerInvariant(), reduced.Sha256);
        Assert.Equal((1, 1), await app.DbAsync(async db => { var d = await db.ArchiveDocuments.AsNoTracking().SingleAsync(); return (d.FirstPage, d.LastPage); }));
    }

    [Fact]
    public async Task Batches_that_wait_for_long_are_reminded_of_once_and_nothing_is_deleted()
    {
        await using var app = new App(pg, ("Club:Archive:OpenReminderDays", "30"));
        var boss = Person(1, "Paula", "Praesident");
        boss.PraesidiumFunction = "Präsident";
        await app.DbAsync(async db => { db.Members.Add(boss); await db.SaveChangesAsync(); return 0; });
        await OneDocAsync(app, await app.BatchAsync(), TestPdf.Make("Zettel ohne Art und Hinweis"));
        async Task<int> RunAsync() { await app.ScopeAsync(s => s.GetServices<Vereinsmeier.Api.Applications.IDailyMemberJob>().Single(j => j.Name == "archive-retention").RunAsync()); return await app.DbAsync(db => db.SentMails.CountAsync(m => m.Kind == "archive-open-reminder")); }
        app.Clock.Now = Start.AddDays(20);
        Assert.Equal(0, await RunAsync());
        app.Clock.Now = Start.AddDays(31);
        Assert.Equal(1, await RunAsync());
        Assert.Equal(1, await RunAsync());
        Assert.Equal(1, (await app.CallAsync(HttpMethod.Get, "/archive")).GetProperty("batches")[0].GetProperty("waitingTooLong").GetInt32());
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveDocuments.CountAsync()));
        var mail = await app.DbAsync(db => db.SentMails.Where(m => m.Kind == "archive-open-reminder").Select(m => m.Subject).SingleAsync());
        Assert.DoesNotContain("Ordner", mail);
    }

    // --- Cutting files, removing pages, deleting files ---

    /// <summary>Two pages that use one resource dictionary, as LibreOffice and others write it: each page draws its own object from it.</summary>
    private static byte[] SharedResources(string first, string second)
    {
        static string Draw(string t) => $"BT /F1 11 Tf 50 780 Td 15 TL {string.Join(' ', t.Split('\n').Select(l => $"({l}) Tj T*"))} ET";
        static string Form(string t) => $"<</Type/XObject/Subtype/Form/BBox[0 0 595 842]/Resources<</Font<</F1 3 0 R>>>>/Length {Draw(t).Length}>>\nstream\n{Draw(t)}\nendstream";
        string[] objects =
        [
            "<</Type/Catalog/Pages 2 0 R>>", "<</Type/Pages/Kids[5 0 R 7 0 R]/Count 2>>", "<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding/WinAnsiEncoding>>",
            "<</Font<</F1 3 0 R>>/XObject<</P1 9 0 R/P2 10 0 R>>>>",
            "<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]/Contents 6 0 R/Resources 4 0 R>>", "<</Length 6>>\nstream\n/P1 Do\nendstream",
            "<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]/Contents 8 0 R/Resources 4 0 R>>", "<</Length 6>>\nstream\n/P2 Do\nendstream",
            Form(first), Form(second),
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        foreach (var o in objects) { offsets.Add(pdf.Length); pdf.Append($"{offsets.Count} 0 obj\n{o}\nendobj\n"); }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n").Append(string.Concat(offsets.Select(o => $"{o:D10} 00000 n \n"))).Append($"trailer\n<</Root 1 0 R/Size {objects.Length + 1}>>\nstartxref\n{xref}\n%%EOF");
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }

    /// <summary>Everything in the file, also objects no page shows.</summary>
#pragma warning disable CA1416
    private static string Raw(byte[] pdf)
    {
        var text = new StringBuilder(Encoding.Latin1.GetString(pdf));
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text.ToString(), "stream\r?\n"))
            try
            {
                using var z = new System.IO.Compression.ZLibStream(new MemoryStream(pdf, m.Index + m.Length, pdf.Length - m.Index - m.Length), System.IO.Compression.CompressionMode.Decompress);
                using var o = new MemoryStream();
                z.CopyTo(o);
                text.Append(Encoding.Latin1.GetString(o.ToArray()));
            }
            catch (InvalidDataException) { }
        return text.ToString();
    }

    private static List<string> FilesWith(App app, string text) =>
        Directory.GetFiles(app.Root, "*.pdf", SearchOption.AllDirectories).Where(f => Raw(File.ReadAllBytes(f)).Contains(text)).Select(f => Path.GetRelativePath(app.Root, f)).ToList();

    private static Task<JsonElement> FileAsync(App app, JsonElement doc, object body) => app.CallAsync(HttpMethod.Post, $"/archive/documents/{doc.GetProperty("id").GetGuid()}/file", body);
    private static Task DailyAsync(App app) => app.ScopeAsync(s => s.GetServices<Vereinsmeier.Api.Applications.IDailyMemberJob>().Single(j => j.Name == "archive-retention").RunAsync());

    [Fact]
    public async Task A_receipt_from_a_file_with_shared_resources_holds_nothing_of_the_other_page()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, SharedResources(Bill, ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        Assert.Equal(2, docs.Count);
        var filed = await FileAsync(app, docs[0], new { type = "Receipt", title = "Beleg", date = "2026-12-03", amount = 12.90, supplier = "Baumarkt" });
        var r = await app.RawAsync(HttpMethod.Get, $"/receipts/{filed.GetProperty("receiptId").GetGuid()}/file", null, "kassier");
        Assert.DoesNotContain("Aufnahmeantrag", Raw(await r.Content.ReadAsByteArrayAsync()));
    }

    [Fact]
    public async Task The_cut_scan_holds_nothing_of_the_anonymised_person()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, SharedResources(Bill, ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        await AnonymiseAsync(app, anna.Id);
        Assert.Equal(0, await app.DbAsync(db => db.ArchiveDocuments.CountAsync(d => d.RemovalPending)));
        Assert.Empty(FilesWith(app, "Aufnahmeantrag"));
    }

    [Fact]
    public async Task The_daily_job_does_not_drop_the_open_task_and_leave_the_pages()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        var pdf = TestPdf.Make("Beschluss Nr. 1\nDatum: 14.03.2019\nDas Praesidium beschliesst einstimmig.", ApplicationPage);
        var scan = await app.UploadAsync(batch, pdf);
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Resolution", body = "Praesidium", title = "Alt", date = "2019-03-14" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        var path = Path.Combine(app.Root, (await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync(s => s.Id == scan))).StorageKey);
        await File.WriteAllBytesAsync(path, [.. "%PDF-1.4\nbroken"u8]);
        await AnonymiseAsync(app, anna.Id);
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveDocuments.CountAsync(d => d.RemovalPending)));
        app.Clock.Now = new DateTimeOffset(2030, 1, 20, 10, 0, 0, TimeSpan.Zero);
        await DailyAsync(app);
        // The file is readable again: the next run could cut it, if the task still existed.
        await File.WriteAllBytesAsync(path, pdf);
        await DailyAsync(app);
        Assert.True(FilesWith(app, "Aufnahmeantrag").Count == 0, $"page still stored, open tasks: {await app.DbAsync(db => db.ArchiveDocuments.CountAsync(d => d.RemovalPending))}");
    }

    [Fact]
    public async Task An_application_deleted_by_retention_before_the_anonymisation_is_gone_from_the_scan()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make("Beschluss Nr. 1\nDatum: 14.03.2019\nDas Praesidium beschliesst einstimmig.", ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Resolution", body = "Praesidium", title = "Alt", date = "2019-03-14" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        app.Clock.Now = new DateTimeOffset(2030, 1, 20, 10, 0, 0, TimeSpan.Zero);
        await DailyAsync(app);
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveDocuments.CountAsync()));
        await app.ScopeAsync(s => s.GetRequiredService<RetentionService>().RunAsync());
        Assert.NotNull(await app.DbAsync(db => db.Members.Where(m => m.Id == anna.Id).Select(m => m.AnonymisedAt).SingleAsync()));
        await DailyAsync(app);
        Assert.Empty(FilesWith(app, "Aufnahmeantrag"));
    }

    [Fact]
    public async Task A_discarded_application_is_gone_from_the_scan_after_the_anonymisation()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make("Beschluss Nr. 1\nDatum: 14.03.2019\nDas Praesidium beschliesst einstimmig.", ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        Assert.Contains(anna.Id, (await app.DbAsync(db => db.ArchiveDocuments.AsNoTracking().OrderBy(d => d.FirstPage).LastAsync())).SuggestedPersonIds);
        await FileAsync(app, docs[0], new { type = "Resolution", body = "Praesidium", title = "Alt", date = "2019-03-14" });
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{docs[1].GetProperty("id").GetGuid()}/discard");
        await AnonymiseAsync(app, anna.Id);
        await DailyAsync(app);
        Assert.Empty(FilesWith(app, "Aufnahmeantrag"));
    }

    [Fact]
    public async Task Anonymising_first_and_discarding_second_do_not_block_each_other()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make(ApplicationPage, "", "Zettel ohne Art und Hinweis"));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        app.Clock.Now = new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);
        var connection = app.Factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["ConnectionStrings:Db"]!;
        await using var gate = new Npgsql.NpgsqlConnection(connection);
        await gate.OpenAsync();
        await using var tx = await gate.BeginTransactionAsync();
        await new Npgsql.NpgsqlCommand("SELECT pg_advisory_xact_lock(7300802)", gate, tx).ExecuteNonQueryAsync();
        var anonymise = Task.Run(() => app.ScopeAsync(s => s.GetRequiredService<RetentionService>().RunAsync()));
        await Task.Delay(2500);
        var discard = Task.Run(() => app.RawAsync(HttpMethod.Post, $"/archive/documents/{docs[1].GetProperty("id").GetGuid()}/discard"));
        await Task.Delay(2500);
        await tx.CommitAsync();
        var failed = await Record.ExceptionAsync(() => anonymise);
        var status = (await discard).StatusCode;
        Assert.True(failed is null && (int)status < 300, $"anonymise: {failed?.GetType().Name} {failed?.InnerException?.Message ?? failed?.Message}; discard: {status}");
    }

    [Fact]
    public async Task An_old_file_that_could_not_be_deleted_is_not_forgotten()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make(Bill, ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        var folder = Path.Combine(app.Root, "archive-scans", "2026-12");
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        app.Clock.Now = new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);
        var first = await Record.ExceptionAsync(() => app.ScopeAsync(s => s.GetRequiredService<RetentionService>().RunAsync()));
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        app.Clock.Now = app.Clock.Now.AddDays(1);
        await app.ScopeAsync(s => s.GetRequiredService<RetentionService>().RunAsync());
        await DailyAsync(app);
        var left = FilesWith(app, "Aufnahmeantrag");
        Assert.True(left.Count == 0, $"first run: {first?.GetType().Name}; left: {string.Join(",", left)}; open tasks {await app.DbAsync(db => db.ArchiveDocuments.CountAsync(d => d.RemovalPending))}");
    }

    [Fact]
    public async Task Page_numbers_and_content_of_the_other_documents_stay_right()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make("Beschluss Nr. 1\nDatum: 14.03.2019\nErster Beschluss einstimmig.", "Seite 2\nFortsetzung Erster", ApplicationPage, "Seite 2\nFortsetzung Antrag", "Beschluss Nr. 2\nDatum: 15.03.2019\nZweiter Beschluss einstimmig.", "Seite 2\nFortsetzung Zweiter"));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        Assert.Equal(3, docs.Count);
        await FileAsync(app, docs[0], new { type = "Resolution", body = "Praesidium", title = "Eins", date = "2019-03-14" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        var originalSha = await app.DbAsync(db => db.ArchiveScans.AsNoTracking().Select(x => x.Sha256).SingleAsync());
        await AnonymiseAsync(app, anna.Id);
        var rows = await app.DbAsync(db => db.ArchiveDocuments.AsNoTracking().OrderBy(d => d.FirstPage).Select(d => new { d.FirstPage, d.LastPage, d.Status }).ToListAsync());
        Assert.Equal([(1, 2), (3, 4)], rows.Select(r => (r.FirstPage, r.LastPage)));
        var file = Assert.Single(Directory.GetFiles(app.Root, "*.pdf", SearchOption.AllDirectories));
        // A cut file is a picture copy: four pages, no text layer; the recognised text of the undecided document is in the database.
        using var d = UglyToad.PdfPig.PdfDocument.Open(File.ReadAllBytes(file));
        Assert.Equal(4, d.NumberOfPages);
        Assert.All(Enumerable.Range(1, 4), n => Assert.Equal("", d.GetPage(n).Text));
        Assert.Contains("Zweiter Beschluss", await app.DbAsync(db => db.ArchivePages.Where(p => p.Number == 3).Select(p => p.Text).SingleAsync()));
        // The hash of the original stays in the log: the audit entry of the scan holds the old and the new hash.
        var scan = await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync());
        Assert.NotNull(scan.ReducedAt);
        var entries = await app.DbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Entity == "ArchiveScan" && a.Action == "Modified").Select(a => a.Changes).ToListAsync());
        Assert.Contains(entries, c => c.Contains(originalSha) && c.Contains(scan.Sha256));
    }

    [Fact]
    public async Task Deleting_a_whole_scan_needs_an_open_task_and_the_right_role()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        var scan = await app.UploadAsync(batch, TestPdf.Make("Beschluss Nr. 1\nDatum: 14.03.2019\nDas Praesidium beschliesst einstimmig.", ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        var resolution = (await FileAsync(app, docs[0], new { type = "Resolution", body = "Praesidium", title = "Alt", date = "2019-03-14" })).GetProperty("resolutionId").GetGuid();
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.RawAsync(HttpMethod.Delete, $"/archive/scans/{scan}?withDocuments=true")).StatusCode);
        await File.WriteAllBytesAsync(Path.Combine(app.Root, (await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync())).StorageKey), [.. "%PDF-1.4\nbroken"u8]);
        await AnonymiseAsync(app, anna.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.RawAsync(HttpMethod.Delete, $"/archive/scans/{scan}?withDocuments=true", null, "kassier")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.RawAsync(HttpMethod.Post, "/archive/removals/retry", null, "kassier")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.RawAsync(HttpMethod.Delete, $"/archive/scans/{scan}")).StatusCode);
        Assert.True((await app.RawAsync(HttpMethod.Delete, $"/archive/scans/{scan}?withDocuments=true")).IsSuccessStatusCode);
        Assert.Empty(Directory.GetFiles(app.Root, "*.pdf", SearchOption.AllDirectories));
        Assert.Equal(1, await app.DbAsync(db => db.Resolutions.CountAsync(r => r.Id == resolution)));
        Assert.True((await app.RawAsync(HttpMethod.Get, "/resolutions?historic=true")).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Taken_over_resolutions_are_refused_on_every_way_to_a_decision()
    {
        await using var app = new App(pg);
        var applicant = Person(1, "Carl", "Bewerber", MemberStatus.Applied);
        (applicant.Number, applicant.EntryDate) = (null, null);
        var member = Person(2, "Dora", "Aktiv");
        member.EntryDate = new DateOnly(2010, 1, 1);
        await app.DbAsync(async db => { db.Members.AddRange(applicant, member); await db.SaveChangesAsync(); return 0; });
        var id = await OneDocAsync(app, await app.BatchAsync(), TestPdf.Make("Einkaufszettel Brot und Butter"));
        // Dated today, linked to both: neither the date nor the link makes it a decision.
        var resolution = (await app.CallAsync(HttpMethod.Post, $"/archive/documents/{id}/file", new { type = "Resolution", body = "Praesidium", title = "Heute", date = "2026-12-12", personIds = new[] { applicant.Id, member.Id } })).GetProperty("resolutionId").GetGuid();
        foreach (var (url, body) in new (string, object)[]
        {
            ($"/members/{applicant.Id}/admit", new { resolutionId = resolution, type = "Ordinary" }), ($"/members/{applicant.Id}/reject", new { resolutionId = resolution }),
            ($"/members/{member.Id}/exit", new { reason = "Expelled", date = "2026-12-12", resolutionId = resolution }), ($"/members/{member.Id}/exit", new { reason = "Arrears", date = "2026-12-12", resolutionId = resolution }),
            ($"/members/{member.Id}/exit", new { reason = "Voluntary", date = "2026-12-12", resolutionId = resolution }),
        })
        {
            var r = await app.RawAsync(HttpMethod.Post, url, body);
            Assert.True(r.StatusCode == HttpStatusCode.UnprocessableEntity, $"{url}: {r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        }
        // The flag cannot be sent along with a normal resolution, nor changed by the links.
        await app.RawAsync(HttpMethod.Put, $"/resolutions/{resolution}/links", new { memberIds = new[] { member.Id }, cashEntryIds = Array.Empty<Guid>(), historic = false });
        Assert.True(await app.DbAsync(db => db.Resolutions.Where(r => r.Id == resolution).Select(r => r.Historic).SingleAsync()));
    }

    // --- Copies of scans: page numbers, fingerprints, empty pages, the renderer ---

    /// <summary>One page per entry; the width of the page tells them apart in the picture copy. A null entry is a page object that is missing in the file.</summary>
    private static byte[] Widths(params (int Width, string Text)?[] pages)
    {
        var o = new SortedDictionary<int, string> { [1] = "<</Type/Catalog/Pages 2 0 R>>", [3] = "<</Type/Font/Subtype/Type1/BaseFont/Helvetica/Encoding/WinAnsiEncoding>>" };
        var kids = "";
        for (var i = 0; i < pages.Length; i++)
        {
            kids += $"{10 + i * 2} 0 R ";
            if (pages[i] is not { } p) continue;
            var draw = p.Text.StartsWith("RAW ") ? p.Text[4..] : $"BT /F1 11 Tf 20 780 Td 15 TL {string.Join(' ', p.Text.Split('\n').Select(l => $"({l}) Tj T*"))} ET";
            if (p.Text.StartsWith("IMG "))
            {
                var jpeg = Convert.FromBase64String(p.Text[4..]);
                draw = $"q {p.Width} 0 0 842 0 0 cm /I Do Q";
                o[100 + i] = $"<</Type/XObject/Subtype/Image/Width 800/Height 1130/ColorSpace/DeviceGray/BitsPerComponent 8/Filter/DCTDecode/Length {jpeg.Length}>>\nstream\n{Encoding.Latin1.GetString(jpeg)}\nendstream";
                o[10 + i * 2] = $"<</Type/Page/Parent 2 0 R/MediaBox[0 0 {p.Width} 842]/Contents {11 + i * 2} 0 R/Resources<</XObject<</I {100 + i} 0 R>>>>>>";
            }
            else o[10 + i * 2] = $"<</Type/Page/Parent 2 0 R/MediaBox[0 0 {p.Width} 842]/Contents {11 + i * 2} 0 R/Resources<</Font<</F1 3 0 R>>>>>>";
            o[11 + i * 2] = $"<</Length {Encoding.Latin1.GetByteCount(draw)}>>\nstream\n{draw}\nendstream";
        }
        o[2] = $"<</Type/Pages/Kids[{kids}]/Count {pages.Length}>>";
        var text = "%PDF-1.4\n";
        var at = new Dictionary<int, int>();
        foreach (var (n, body) in o) { at[n] = text.Length; text += $"{n} 0 obj\n{body}\nendobj\n"; }
        var size = 100 + pages.Length;
        var xref = Encoding.Latin1.GetByteCount(text);
        text += $"xref\n0 {size}\n0000000000 65535 f \n" + string.Concat(Enumerable.Range(1, size - 1).Select(n => at.TryGetValue(n, out var x) ? $"{x:D10} 00000 n \n" : "0000000000 65535 f \n"));
        return Encoding.Latin1.GetBytes(text + $"trailer\n<</Root 1 0 R/Size {size}>>\nstartxref\n{xref}\n%%EOF");
    }

    private static List<int> PageWidths(string file)
    {
        using var d = UglyToad.PdfPig.PdfDocument.Open(File.ReadAllBytes(file));
        return d.GetPages().Select(p => (int)Math.Round(p.Width)).ToList();
    }

    private static List<string> Stored(App app) => Directory.GetFiles(Path.Combine(app.Root, "archive-scans"), "*", SearchOption.AllDirectories).ToList();

    private static string Script(App app, string body)
    {
        var f = Path.Combine(app.Root, "render.sh");
        File.WriteAllText(f, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return f;
    }

    [Fact]
    public async Task A_damaged_page_tree_does_not_make_the_copy_keep_the_wrong_page()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, Widths((500, Bill), null, (550, Resolution), (400, ApplicationPage)));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        var shape = string.Join("; ", docs.Select(d => $"{d.GetProperty("firstPage")}-{d.GetProperty("lastPage")} {d.GetProperty("suggestedType")}"));
        foreach (var d in docs)
        {
            var isApplication = d.GetProperty("firstPage").GetInt32() == 4;
            await FileAsync(app, d, isApplication ? new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } } : new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        }
        await AnonymiseAsync(app, anna.Id);
        var pending = await app.DbAsync(db => db.ArchiveDocuments.CountAsync(d => d.RemovalPending));
        var widths = Stored(app).Select(PageWidths).ToList();
        Assert.True(pending > 0 || widths.All(w => !w.Contains(400) && w.Contains(550)), $"documents {shape}; pending {pending}; widths in the stored files: {string.Join(" / ", widths.Select(w => string.Join(",", w)))} (400 = application, 550 = minutes to keep)");
    }

    [Fact]
    public async Task A_kept_page_that_comes_out_empty_is_noticed_after_everything_was_decided()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        // Text that the reader of the app sees, but that the renderer does not draw.
        await app.UploadAsync(batch, Widths((500, "RAW BT 3 Tr /F1 11 Tf 20 780 Td 15 TL (Rechnung Nr. 4711) Tj T* (Baumarkt Muster Summe EUR 12,90) Tj ET"), (400, ApplicationPage)));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        Assert.Equal(2, docs.Count);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        await AnonymiseAsync(app, anna.Id);
        await DailyAsync(app);
        Assert.True(await app.DbAsync(db => db.ArchiveDocuments.CountAsync(d => d.RemovalPending)) == 1, $"no open task, original gone; stored: {string.Join(" / ", Stored(app).Select(f => string.Join(",", PageWidths(f))))}");
    }

    [Fact]
    public async Task Other_changes_do_not_wait_for_the_renderer()
    {
        await using var app0 = new App(pg);
        var script = Script(app0, "sleep 6\nexec pdftoppm \"$@\"");
        await using var app = new App(pg, ("Club:Archive:RenderCommand", script));
        var anna = await LeftMemberAsync(app);
        var other = Person(2, "Bert", "Beispiel");
        await app.DbAsync(async db => { db.Members.Add(other); await db.SaveChangesAsync(); return 0; });
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, Widths((500, Bill), (510, Resolution), (520, Bill), (530, Resolution), (400, ApplicationPage)));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        foreach (var d in docs)
            await FileAsync(app, d, d.GetProperty("lastPage").GetInt32() == 5 ? new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } } : new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        app.Clock.Now = new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);
        var run = app.ScopeAsync(s => s.GetRequiredService<RetentionService>().RunAsync());
        await Task.Delay(4000);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var error = await Record.ExceptionAsync(() => app.DbAsync(async db => { (await db.Members.SingleAsync(m => m.Id == other.Id)).City = "Neustadt"; await db.SaveChangesAsync(); return 0; }));
        var waited = watch.Elapsed;
        await run;
        Assert.True(error is null && waited < TimeSpan.FromSeconds(5), $"an unrelated change of a member waited {waited.TotalSeconds:0} s: {error?.GetType().Name} {error?.InnerException?.Message}; the whole run {watch.Elapsed.TotalSeconds:0} s for 4 pages of 12 s");
    }

    [Fact]
    public async Task The_new_file_is_not_forgotten_when_the_transaction_fails()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, Widths((500, Bill), (400, ApplicationPage)));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        // The commit fails: a deferred constraint, as a lost connection would do.
        var name = await app.DbAsync(db => Task.FromResult(db.Database.GetDbConnection().Database));
        pg.AsOwner(name, """
            CREATE FUNCTION fail_commit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'commit fails'; END $$;
            CREATE CONSTRAINT TRIGGER t_fail AFTER INSERT ON archive_file_deletions DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION fail_commit();
            """);
        app.Clock.Now = new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 3; i++) await Record.ExceptionAsync(() => app.ScopeAsync(s => s.GetRequiredService<RetentionService>().RunAsync()));
        Assert.True(Stored(app).Count == 1, $"{Stored(app).Count} files stored after 3 failed runs, queue {await app.DbAsync(db => db.ArchiveFileDeletions.CountAsync())}");
    }

    [Fact]
    public async Task A_renderer_that_hangs_leaves_no_process_and_no_folder()
    {
        await using var app = new App(pg);
        var tag = "7" + Random.Shared.Next(100000, 999999);
        var script = Script(app, $"sleep {tag} &\nsleep {tag}");
        var before = Directory.GetDirectories(Path.GetTempPath(), "vm-render-*").Length;
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveRender.PictureCopyAsync(TestPdf.Make(Bill), [new(1, true)], new ArchiveOptions { RenderCommand = script, RenderPageTimeoutSeconds = 1 }, CancellationToken.None));
        Assert.Equal(before, Directory.GetDirectories(Path.GetTempPath(), "vm-render-*").Length);
        var alive = Directory.GetDirectories("/proc").Where(d => int.TryParse(Path.GetFileName(d), out _)).Count(d => { try { return File.ReadAllText(Path.Combine(d, "cmdline")).Contains(tag); } catch (Exception) { return false; } });
        Assert.Equal(0, alive);
    }

    [Theory]
    [InlineData("a page number", "BT /F1 9 Tf 290 30 Td (3) Tj ET")]
    [InlineData("a short line", "BT /F1 9 Tf 20 780 Td (gez. M. M.) Tj ET")]
    [InlineData("pale pencil", "0.97 g BT /F1 11 Tf 20 780 Td (Bleistiftnotiz mit Text ueber die ganze Zeile) Tj ET")]
    [InlineData("pale grey", "0.85 g BT /F1 11 Tf 20 780 Td (Bleistiftnotiz mit Text ueber die ganze Zeile) Tj ET")]
    public async Task Pages_with_little_on_them_are_not_refused(string name, string draw)
    {
        var e = await Record.ExceptionAsync(() => ArchiveRender.PictureCopyAsync(Widths((595, "RAW " + draw)), [new(1, true)], new ArchiveOptions(), CancellationToken.None));
        Assert.True(e is null, $"{name}: {e?.Message}");
    }

    [Fact]
    public async Task Parallel_drains_lose_nothing()
    {
        await using var app = new App(pg);
        var store = Path.Combine(app.Root, "archive-scans");
        Directory.CreateDirectory(store);
        await app.DbAsync(async db =>
        {
            for (var i = 0; i < 40; i++) { File.WriteAllText(Path.Combine(store, $"x{i}"), "x"); ArchiveFiles.Queue(db, $"archive-scans/x{i}", app.Clock); }
            return await db.SaveChangesAsync();
        });
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => app.ScopeAsync(s => ArchiveFiles.DrainAsync(s.GetRequiredService<VereinsDb>(), s.GetRequiredService<IFileStore>(), app.Clock, null))));
        await app.ScopeAsync(s => ArchiveFiles.DrainAsync(s.GetRequiredService<VereinsDb>(), s.GetRequiredService<IFileStore>(), app.Clock, null));
        Assert.Equal((0, 0), (Stored(app).Count, await app.DbAsync(db => db.ArchiveFileDeletions.CountAsync())));
    }

    /// <summary>A sheet scanned on both sides: the back is a white picture. The person joins the two sheets of the contract again.</summary>
    [Fact]
    public async Task A_white_back_side_does_not_block_the_removal_for_ever()
    {
        await using var app = new App(pg, ("Test:NoText", "1"));
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        // A light grey JPEG of 800 x 1130 pixels, as a scanner makes it from an empty page.
        var white = "IMG /9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAA0JCgsKCA0LCgsODg0PEyAVExISEyccHhcgLikxMC4pLSwzOko+MzZGNywtQFdBRkxOUlNSMj5aYVpQYEpRUk//wAALCARqAyABAREA/8QAFQABAQAAAAAAAAAAAAAAAAAAAAf/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/9oACAEBAAA/AKYAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/9k=";
        var scan = await app.UploadAsync(batch, Widths((500, Bill), (500, white), (500, "Zweites Blatt des Vertrags mit weiteren Bestimmungen"), (400, ApplicationPage)));
        await app.ProcessAllAsync();
        await app.DbAsync(async db =>
        {
            // What joining does: one document over pages 1 to 3.
            var d = await db.ArchiveDocuments.Where(x => x.ScanId == scan).OrderBy(x => x.FirstPage).ToListAsync();
            Assert.Equal([1, 3, 4], d.Select(x => x.FirstPage));
            d[0].LastPage = 3;
            db.ArchiveDocuments.Remove(d[1]);
            return await db.SaveChangesAsync();
        });
        var flags = await app.DbAsync(db => db.ArchiveScans.AsNoTracking().Where(x => x.Id == scan).Select(x => x.ContentPages).SingleAsync());
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        await AnonymiseAsync(app, anna.Id);
        await DailyAsync(app);
        var pending = await app.DbAsync(db => db.ArchiveDocuments.CountAsync(d => d.RemovalPending));
        Assert.True(pending == 0, $"{pending} open; pages with content: {string.Join(",", flags)}; application still stored: {FilesWith(app, "Aufnahmeantrag").Count}");
    }

    // --- Lost answers of a commit, two decisions at once, cleaning up ---

    /// <summary>The database commits, but the answer does not arrive (connection lost, or the browser was closed at that moment).</summary>
    private sealed class LostCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public static bool Armed;
        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction t, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData e, CancellationToken ct = default)
        {
            if (!Armed) return Task.CompletedTask;
            Armed = false;
            throw new OperationCanceledException("the answer of the commit was lost");
        }
    }

    [Fact]
    public async Task A_lost_answer_of_the_commit_does_not_delete_the_new_file()
    {
        await using var app = new App(pg, ("Test:LostCommit", "1"));
        var batch = await app.BatchAsync();
        var scan = await app.UploadAsync(batch, Widths((500, Bill), (400, ApplicationPage)));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        LostCommit.Armed = true;
        var error = await Record.ExceptionAsync(() => app.ScopeAsync(async s => { await s.GetRequiredService<ArchiveService>().DiscardAsync(docs[1].GetProperty("id").GetGuid()); return 0; }));
        await DailyAsync(app);
        var key = await app.DbAsync(db => db.ArchiveScans.Where(x => x.Id == scan).Select(x => x.StorageKey).SingleAsync());
        Assert.True(File.Exists(PdfOf(app, key)), $"{error?.GetType().Name}; the contract is still listed, but no file is left: {Stored(app).Count} files");
    }

    [Fact]
    public async Task Two_people_of_one_scan_at_once_and_two_decisions_at_once_end_right()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var bert = Person(2, "Bert", "Beispiel", MemberStatus.Left);
        bert.ExitDate = new DateOnly(2024, 1, 1);
        await app.DbAsync(async db => { db.Members.Add(bert); await db.SaveChangesAsync(); return 0; });
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, Widths((500, Bill), (400, ApplicationPage), (410, ApplicationPage.Replace("Anna Musterfrau", "Bert Beispiel")), (550, Resolution), (420, "Rechnung Nr. 99\nWerbung die niemand braucht und die verworfen wird\nRechnungsdatum 01.02.2020\nSumme EUR 1,00")));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        Assert.Equal(5, docs.Count);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        await FileAsync(app, docs[2], new { type = "Application", title = "Antrag", personIds = new[] { bert.Id } });
        // The last two decisions at the same moment.
        await Task.WhenAll(Task.Run(() => FileAsync(app, docs[3], new { type = "Contract", title = "Vertrag 2", date = "2020-01-01" })),
            Task.Run(() => app.RawAsync(HttpMethod.Post, $"/archive/documents/{docs[4].GetProperty("id").GetGuid()}/discard")));
        app.Clock.Now = new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero);
        var errors = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => Record.ExceptionAsync(() => app.ScopeAsync(s => s.GetRequiredService<RetentionService>().RunAsync())))));
        var between = string.Join(" / ", Stored(app).Select(f => string.Join(",", PageWidths(f))));
        await DailyAsync(app);
        await DailyAsync(app);
        var files = Stored(app).Select(PageWidths).ToList();
        var ranges = await app.DbAsync(db => db.ArchiveDocuments.OrderBy(d => d.FirstPage).Select(d => d.FirstPage + "-" + d.LastPage + " " + d.Title + " " + d.RemovalPending).ToListAsync());
        Assert.True(files.Count == 1 && files[0].SequenceEqual([500, 550]), $"right after: {between}; after two days: {string.Join(" / ", files.Select(w => string.Join(",", w)))}; {string.Join("; ", ranges)}; errors {string.Join(",", errors.Select(e => e?.GetType().Name ?? "-"))}");
    }

    [Fact]
    public async Task Cleaning_up_does_not_disturb_a_running_job()
    {
        await using var app = new App(pg);
        var o = new ArchiveOptions { RenderPath = Path.Combine(app.Root, "work") };
        var job = ArchiveRender.RenderAsync(TestPdf.Make(Enumerable.Repeat(Bill, 15).ToArray()), Enumerable.Range(1, 15), o, CancellationToken.None);
        while (!job.IsCompleted) { ArchiveRender.CleanUp(o, TimeProvider.System); await Task.Delay(20); }
        Assert.Equal(15, (await job).Count);
        Assert.Empty(Directory.GetDirectories(o.RenderPath));
    }

    [Fact]
    public async Task A_file_that_cannot_be_cut_says_so_after_reading_and_can_be_read_again()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        var scan = await app.UploadAsync(batch, Widths((500, Bill), (400, ApplicationPage)));
        await app.ProcessAllAsync();
        var fine = (await app.CallAsync(HttpMethod.Get, $"/archive/batches/{batch}")).GetProperty("scans")[0];
        Assert.Equal(JsonValueKind.Null, fine.GetProperty("notCuttable").ValueKind);
        Assert.False(fine.GetProperty("canReread").GetBoolean());
        await app.DbAsync(async db => { (await db.ArchiveScans.SingleAsync(x => x.Id == scan)).PageFingerprints = []; await db.SaveChangesAsync(); return 0; });
        var shown = (await app.CallAsync(HttpMethod.Get, $"/archive/batches/{batch}")).GetProperty("scans")[0];
        Assert.Contains("neu scannen", shown.GetProperty("notCuttable").GetString());
        Assert.True(shown.GetProperty("canReread").GetBoolean());
        await app.CallAsync(HttpMethod.Post, $"/archive/scans/{scan}/reread");
        Assert.Equal(0, await app.DbAsync(db => db.ArchiveDocuments.CountAsync(d => d.ScanId == scan)));
        await app.ProcessAllAsync();
        var again = await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync(x => x.Id == scan));
        Assert.Equal((ScanStatus.Done, again.PageCount), (again.Status, again.PageFingerprints.Count));
        Assert.Equal(2, (await app.DocsAsync(batch)).Count);
    }

    [Fact]
    public async Task A_file_with_decisions_is_not_read_again()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        var scan = await app.UploadAsync(batch, Widths((500, Bill), (400, ApplicationPage)));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        await app.DbAsync(async db => { (await db.ArchiveScans.SingleAsync(x => x.Id == scan)).PageFingerprints = []; await db.SaveChangesAsync(); return 0; });
        var shown = (await app.CallAsync(HttpMethod.Get, $"/archive/batches/{batch}")).GetProperty("scans")[0];
        Assert.False(shown.GetProperty("canReread").GetBoolean());
        await app.FailsAsync(HttpMethod.Post, $"/archive/scans/{scan}/reread", null, "schon entschieden");
    }

    [Fact]
    public async Task Only_the_pages_that_stay_count_against_the_size_limit_of_a_copy()
    {
        var pdf = Widths((500, Bill), (500, ApplicationPage), (500, Resolution), (500, Bill));
        var sizes = (await ArchiveRender.RenderAsync(pdf, [1, 2, 3, 4], new ArchiveOptions(), CancellationToken.None)).Select(p => (long)p.Jpeg.Length).ToList();
        var limit = sizes.Max() * 3 / 2;
        Assert.True(sizes.Sum() > limit, "the test needs pages that are too large together");
        await using var app = new App(pg, ("Club:Archive:PictureLimitBytes", limit.ToString()));
        var batch = await app.BatchAsync();
        var scan = await app.UploadAsync(batch, pdf);
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        foreach (var d in docs.Skip(1)) await app.CallAsync(HttpMethod.Post, $"/archive/documents/{d.GetProperty("id").GetGuid()}/discard");
        await DailyAsync(app);
        var kept = await app.DbAsync(db => db.ArchiveScans.AsNoTracking().Where(x => x.Id == scan).Select(x => x.PageCount).SingleAsync());
        Assert.True(kept == 1, $"{docs.Count} documents, {kept} pages left; the copy of one page fits, all four do not");
    }

    private static string PdfOf(App app, string key) => Path.Combine(app.Root, key);

    [Fact]
    public async Task Discarded_pages_are_cut_out_when_the_last_document_of_the_scan_is_decided()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make("Beschluss Nr. 1\nDatum: 14.03.2019\nDas Praesidium beschliesst einstimmig.", ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Resolution", body = "Praesidium", title = "Alt", date = "2019-03-14" });
        // One document is still undecided: nothing is cut yet.
        Assert.Contains("Aufnahmeantrag", AllText(File.ReadAllBytes(Assert.Single(Directory.GetFiles(app.Root, "*.pdf", SearchOption.AllDirectories)))));
        await app.CallAsync(HttpMethod.Post, $"/archive/documents/{docs[1].GetProperty("id").GetGuid()}/discard");
        var file = Assert.Single(Directory.GetFiles(app.Root, "*.pdf", SearchOption.AllDirectories));
        Assert.Empty(FilesWith(app, "Aufnahmeantrag"));
        using (var d = UglyToad.PdfPig.PdfDocument.Open(File.ReadAllBytes(file))) Assert.Equal(1, d.NumberOfPages);
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveDocuments.CountAsync()));
        Assert.Equal(0, await app.DbAsync(db => db.ArchiveDocuments.CountAsync(x => x.RemovalPending)));
        Assert.Equal(0, await app.DbAsync(db => db.ArchiveFileDeletions.CountAsync()));
    }

    [Fact]
    public async Task Deleting_a_document_by_hand_removes_its_pages_and_never_only_the_entry()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        var scan = await app.UploadAsync(batch, TestPdf.Make("Vertrag mit der Gemeinde\nDatum: 01.02.2020\nzwischen den Vertragsparteien", ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-02-01" });
        var letter = (await FileAsync(app, docs[1], new { type = "Letter", title = "Brief", date = "2020-01-01" })).GetProperty("id").GetGuid();
        app.Clock.Now = new DateTimeOffset(2031, 1, 20, 10, 0, 0, TimeSpan.Zero);
        var key = (await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync(s => s.Id == scan))).StorageKey;
        // The file cannot be read: the entry stays, so the pages are not left behind without a task.
        var original = await File.ReadAllBytesAsync(PdfOf(app, key));
        await File.WriteAllBytesAsync(PdfOf(app, key), [.. "%PDF-1.4\nbroken"u8]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.RawAsync(HttpMethod.Delete, $"/archive/documents/{letter}")).StatusCode);
        Assert.Equal(2, await app.DbAsync(db => db.ArchiveDocuments.CountAsync()));
        await File.WriteAllBytesAsync(PdfOf(app, key), original);
        Assert.True((await app.RawAsync(HttpMethod.Delete, $"/archive/documents/{letter}")).IsSuccessStatusCode);
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveDocuments.CountAsync()));
        Assert.Empty(FilesWith(app, "Aufnahmeantrag"));
        Assert.Single(Directory.GetFiles(app.Root, "*.pdf", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_file_that_cannot_be_deleted_is_kept_in_the_queue_and_after_three_days_an_open_task()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        await app.UploadAsync(batch, TestPdf.Make(Bill, ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        var folder = Path.Combine(app.Root, "archive-scans", "2026-12");
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await AnonymiseAsync(app, anna.Id);
            Assert.Equal(1, await app.DbAsync(db => db.ArchiveFileDeletions.CountAsync()));
            Assert.Equal(0, (await app.CallAsync(HttpMethod.Get, "/archive")).GetProperty("removalsOpen").GetInt32());
            for (var day = 1; day <= 3; day++)
            {
                app.Clock.Now = app.Clock.Now.AddDays(1);
                await DailyAsync(app);
                // The same day twice counts once.
                await DailyAsync(app);
                Assert.Equal(day, await app.DbAsync(db => db.ArchiveFileDeletions.Select(f => f.FailedDays).SingleAsync()));
            }
            Assert.Equal(1, (await app.CallAsync(HttpMethod.Get, "/archive")).GetProperty("removalsOpen").GetInt32());
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        app.Clock.Now = app.Clock.Now.AddDays(1);
        await DailyAsync(app);
        Assert.Equal(0, await app.DbAsync(db => db.ArchiveFileDeletions.CountAsync()));
        Assert.Equal(0, (await app.CallAsync(HttpMethod.Get, "/archive")).GetProperty("removalsOpen").GetInt32());
        Assert.Empty(FilesWith(app, "Aufnahmeantrag"));
    }

    [Fact]
    public async Task A_page_that_comes_out_empty_although_the_text_says_otherwise_refuses_the_copy()
    {
        var options = new ArchiveOptions();
        var pdf = TestPdf.Make(Bill, "");
        var copy = await ArchiveRender.PictureCopyAsync(pdf, [new(1, true), new(2, false)], options, CancellationToken.None);
        using (var d = UglyToad.PdfPig.PdfDocument.Open(copy)) Assert.Equal(2, d.NumberOfPages);
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveRender.PictureCopyAsync(pdf, [new(2, true)], options, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveRender.PictureCopyAsync(pdf, [new(3, false)], options, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveRender.PictureCopyAsync([.. "%PDF-1.4\nbroken"u8], [new(1, false)], options, CancellationToken.None));
    }

    [Fact]
    public async Task A_hundred_pages_are_copied_page_by_page_within_the_limits()
    {
        var pdf = TestPdf.Make(Enumerable.Range(1, 100).Select(i => $"Seite {i}\n{Bill}").ToArray());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var copy = await ArchiveRender.PictureCopyAsync(pdf, Enumerable.Range(1, 100).Select(n => new RenderPage(n, true)).ToList(), new ArchiveOptions(), CancellationToken.None);
        watch.Stop();
        using var d = UglyToad.PdfPig.PdfDocument.Open(copy);
        Assert.Equal(100, d.NumberOfPages);
        Assert.True(copy.Length < ArchiveOptions.HardMaxFileBytes, $"{copy.Length} bytes");
        Assert.True(watch.Elapsed < TimeSpan.FromMinutes(4), $"{watch.Elapsed}");
    }

    [Fact]
    public async Task The_page_flag_outlives_the_text_and_refuses_a_copy_in_which_a_page_with_content_comes_out_empty()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        var scan = await app.UploadAsync(batch, TestPdf.Make(Bill, ApplicationPage));
        await app.ProcessAllAsync();
        Assert.Equal([1, 2], await app.DbAsync(db => db.ArchiveScans.AsNoTracking().Where(x => x.Id == scan).Select(x => x.ContentPages).SingleAsync()));
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        // The text is gone once everything is decided; the flag stays.
        Assert.Equal(0, await app.DbAsync(db => db.ArchivePages.CountAsync()));
        var key = (await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync(x => x.Id == scan))).StorageKey;
        // Page 1 is drawn empty now: the copy is refused and the removal stays an open task.
        var replaced = TestPdf.Make("", ApplicationPage);
        await File.WriteAllBytesAsync(PdfOf(app, key), replaced);
        // The stored hash matches the new file, so only the page itself can tell that something is wrong.
        await app.DbAsync(async db => { (await db.ArchiveScans.SingleAsync(x => x.Id == scan)).Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(replaced)).ToLowerInvariant(); await db.SaveChangesAsync(); return 0; });
        await AnonymiseAsync(app, anna.Id);
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveDocuments.CountAsync(d => d.RemovalPending)));
        Assert.Contains("Aufnahmeantrag", AllText(await File.ReadAllBytesAsync(PdfOf(app, key))));
    }

    [Fact]
    public async Task A_page_that_is_drawn_differently_than_when_it_was_read_is_not_kept()
    {
        await using var app = new App(pg);
        var anna = await LeftMemberAsync(app);
        var batch = await app.BatchAsync();
        var scan = await app.UploadAsync(batch, TestPdf.Make(Bill, ApplicationPage));
        await app.ProcessAllAsync();
        var docs = await app.DocsAsync(batch);
        await FileAsync(app, docs[0], new { type = "Contract", title = "Vertrag", date = "2020-01-01" });
        await FileAsync(app, docs[1], new { type = "Application", title = "Antrag", personIds = new[] { anna.Id } });
        var key = (await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync(x => x.Id == scan))).StorageKey;
        var other = TestPdf.Make("Etwas ganz anderes mit viel mehr Text\nZweite Zeile\nDritte Zeile\nVierte Zeile\nFuenfte Zeile\nSechste Zeile\nSiebte Zeile", ApplicationPage);
        await File.WriteAllBytesAsync(PdfOf(app, key), other);
        await app.DbAsync(async db => { (await db.ArchiveScans.SingleAsync(x => x.Id == scan)).Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(other)).ToLowerInvariant(); await db.SaveChangesAsync(); return 0; });
        await AnonymiseAsync(app, anna.Id);
        Assert.Equal(1, await app.DbAsync(db => db.ArchiveDocuments.CountAsync(d => d.RemovalPending)));
        Assert.Contains("Aufnahmeantrag", AllText(await File.ReadAllBytesAsync(PdfOf(app, key))));
    }

    [Fact]
    public async Task A_scan_whose_pages_the_two_readers_count_differently_is_read_but_never_cut()
    {
        await using var app = new App(pg);
        var batch = await app.BatchAsync();
        var scan = await app.UploadAsync(batch, Widths((500, Bill), null, (550, Resolution), (400, ApplicationPage)));
        await app.ProcessAllAsync();
        var s = await app.DbAsync(db => db.ArchiveScans.AsNoTracking().SingleAsync(x => x.Id == scan));
        Assert.True(s.Status == ScanStatus.Failed || s.PageFingerprints.Count == 0 || s.PageFingerprints.Count == s.PageCount, $"{s.Status} {s.PageCount} {s.PageFingerprints.Count}");
        if (s.Status == ScanStatus.Done) Assert.Empty(s.PageFingerprints);
    }

    [Fact]
    public async Task The_renderer_has_a_memory_limit_that_can_be_set_and_missing_programs_are_named()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveRender.PictureCopyAsync(TestPdf.Make(Bill), [new(1, true)], new ArchiveOptions { RenderMemoryMiB = 64 }, CancellationToken.None));
        Assert.Null(ArchiveRender.Problem(new ArchiveOptions()));
        Assert.Contains("pdftoppm", ArchiveRender.Problem(new ArchiveOptions { RenderCommand = "pdftoppm-gibt-es-nicht" }));
    }

    [Fact]
    public async Task Folders_of_interrupted_jobs_are_removed_and_new_ones_stay_private()
    {
        await using var app = new App(pg);
        var path = Path.Combine(app.Root, "archive-work");
        var options = new ArchiveOptions { RenderPath = path };
        Directory.CreateDirectory(Path.Combine(path, "job-old"));
        File.WriteAllText(Path.Combine(path, "job-old", "in.pdf"), "x");
        Directory.SetLastWriteTimeUtc(Path.Combine(path, "job-old"), DateTime.UtcNow.AddHours(-3));
        Directory.CreateDirectory(Path.Combine(path, "job-new"));
        ArchiveRender.CleanUp(options, TimeProvider.System);
        Assert.False(Directory.Exists(Path.Combine(path, "job-old")));
        Assert.True(Directory.Exists(Path.Combine(path, "job-new")));
        var fresh = Path.Combine(app.Root, "archive-work-2");
        await ArchiveRender.PictureCopyAsync(TestPdf.Make(Bill), [new(1, true)], new ArchiveOptions { RenderPath = fresh }, CancellationToken.None);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, new DirectoryInfo(fresh).UnixFileMode);
        Assert.Empty(Directory.GetDirectories(fresh));
    }
}
