using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;

namespace Vereinsmeier.Tests;

/// <summary>Reads the QR code from a PDF the way a banking app sees it: from the pixels, not from our own payload.</summary>
internal static class QrReader
{
    public static string[] Lines(IPdfImage image)
    {
        Assert.True(image.TryGetBytesAsMemory(out var memory), "The image of the QR code cannot be read.");
        var (raw, w, h) = (memory.ToArray(), image.WidthInSamples, image.HeightInSamples);
        var format = raw.Length == w * h * 3 ? RGBLuminanceSource.BitmapFormat.RGB24
            : raw.Length == w * h ? RGBLuminanceSource.BitmapFormat.Gray8
            : throw new InvalidOperationException($"Unexpected image: {w} x {h}, {raw.Length} bytes.");
        var bitmap = new BinaryBitmap(new HybridBinarizer(new RGBLuminanceSource(raw, w, h, format)));
        var result = new QRCodeReader().decode(bitmap, new Dictionary<DecodeHintType, object> { [DecodeHintType.TRY_HARDER] = true, [DecodeHintType.CHARACTER_SET] = "UTF-8" });
        Assert.NotNull(result);
        return result.Text.Split('\n');
    }

    public static string[] Lines(Page page) => Lines(Assert.Single(page.GetImages()));
}

/// <summary>UC-F-01: preview, letters for members without e-mail, and the QR code in PDF and mail.</summary>
[Trait("Category", "Integration")]
public class FeeLetterTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string Iban = "AT611904300234573201";

    private static Task SeedAsync(OnboardingApp app) => app.InScopeAsync(async (sp, db) =>
    {
        var members = new[]
        {
            OnboardingApp.Member(2, "Anna", "Musterfrau", "anna@example.org"), OnboardingApp.Member(3, "Bert", "Beispiel", ""),
            OnboardingApp.Member(4, "Cora", "Muster", " "), OnboardingApp.Member(5, "Dora", "Vorlage", "", MemberStatus.Left),
        };
        members[2].FeeCategory = "family";
        db.Members.AddRange(members);
        await db.SaveChangesAsync();
    });

    private static void AssertPayment(string[] lines, string amount, string reference)
    {
        Assert.Equal(["BCD", "002", "1", "SCT"], lines[..4]);
        Assert.Equal(Iban, lines[6]);
        Assert.Equal(amount, lines[7]);
        Assert.EndsWith(" " + reference, lines[10]);
    }

    [Fact]
    public async Task The_preview_names_category_and_members_without_email()
    {
        await using var app = new OnboardingApp(pg);
        await SeedAsync(app);
        var lines = (await app.JsonAsync(HttpMethod.Get, "/api/fees/runs/2027/preview?dueDate=2027-02-28", "kassier")).EnumerateArray().ToList();
        Assert.Equal(3, lines.Count);
        Assert.Equal(["Bert Beispiel", "Cora Muster"], lines.Where(l => l.GetProperty("withoutEmail").GetBoolean()).Select(l => l.GetProperty("name").GetString()));
        Assert.Equal(2, lines.Select(l => l.GetProperty("categoryLabel").GetString()).Distinct().Count());
    }

    [Fact]
    public async Task One_PDF_holds_a_page_with_a_readable_QR_code_for_everybody_without_email()
    {
        await using var app = new OnboardingApp(pg);
        await SeedAsync(app);
        const string url = "/api/fees/runs/2027/letters.pdf";
        Assert.Contains("keine offene Vorschreibung", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Get, url, "kassier")));
        var claims = await app.InScopeAsync((sp, _) => sp.GetRequiredService<FeeService>().CreateRunAsync(2027, new(2027, 2, 28)));

        var bytes = await (await app.SendAsync(HttpMethod.Get, url, "kassier")).EnsureSuccessStatusCode().Content.ReadAsByteArrayAsync();
        using var pdf = PdfDocument.Open(bytes);
        Assert.Equal(2, pdf.NumberOfPages);
        foreach (var (page, name, number) in new[] { (1, "Beispiel", "0003"), (2, "Muster", "0004") })
        {
            Assert.Contains(name, pdf.GetPage(page).Text);
            var claim = claims.Single(c => c.Reference.EndsWith(number));
            AssertPayment(QrReader.Lines(pdf.GetPage(page)), "EUR" + claim.Amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), claim.Reference);
        }
        foreach (var role in new[] { "rechnungspruefer", "mitglied" })
            Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, url, role)).StatusCode);
    }

    [Fact]
    public async Task Printed_letters_are_marked_as_delivered_like_a_sent_mail()
    {
        await using var app = new OnboardingApp(pg);
        await SeedAsync(app);
        var claims = await app.InScopeAsync((sp, _) => sp.GetRequiredService<FeeService>().CreateRunAsync(2027, new(2027, 2, 28)));
        Guid[] letters = claims.Where(c => !c.Reference.EndsWith("0002")).Select(c => c.Id).ToArray();
        Task<HttpResponseMessage> Mark(string date, Guid[] claimIds, string role = "kassier") =>
            app.SendAsync(HttpMethod.Post, "/api/fees/runs/2027/letters/delivered", role, new { date, claimIds });

        Assert.Contains("nicht in der Zukunft", await OnboardingApp.ErrorAsync(await Mark("2026-12-13", letters)));
        Assert.Contains("mehr als ein Jahr", await OnboardingApp.ErrorAsync(await Mark("2025-12-11", letters)));
        Assert.Contains("ohne E-Mail-Adresse", await OnboardingApp.ErrorAsync(await Mark("2026-12-11", claims.Select(c => c.Id).ToArray())));
        Assert.Contains("ohne E-Mail-Adresse", await OnboardingApp.ErrorAsync(await Mark("2026-12-11", [])));
        Assert.Equal(HttpStatusCode.Forbidden, (await Mark("2026-12-11", letters, "rechnungspruefer")).StatusCode);

        (await Mark("2026-12-11", letters[..1])).EnsureSuccessStatusCode();
        // The first one keeps its date.
        (await Mark("2026-12-12", letters)).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (_, db) =>
        {
            foreach (var (id, day) in new[] { (letters[0], 11), (letters[1], 12) })
                Assert.Equal((new DateOnly(2026, 12, day), true), await db.FeeClaims.Where(c => c.Id == id).Select(c => new ValueTuple<DateOnly, bool>(c.NotifiedOn!.Value, c.NotifiedByLetter)).SingleAsync());
            Assert.Equal(2, await db.AuditEntries.CountAsync(a => a.Entity == nameof(FeeClaim) && a.Changes.Contains("NotifiedByLetter") && a.Action != "Added"));
        });
    }

    [Fact]
    public async Task The_QR_code_in_the_mail_has_iban_open_amount_and_reference()
    {
        await using var app = new OnboardingApp(pg);
        await SeedAsync(app);
        await app.InScopeAsync(async (sp, db) =>
        {
            await sp.GetRequiredService<FeeService>().CreateRunAsync(2027, new(2027, 2, 28));
            // Partly paid before the notice goes out: the code asks for the rest only.
            (await db.FeeClaims.SingleAsync(c => c.Reference.EndsWith("0002"))).PaidAmount = 7.5m;
            await db.SaveChangesAsync();
            Assert.Equal(new NotifyResult(1, 0, 2), await sp.GetRequiredService<FeeNotifier>().SendNoticesAsync(2027));
        });
        var (claim, content) = await app.InScopeAsync(async (_, db) => (
            await db.FeeClaims.SingleAsync(c => c.Reference.EndsWith("0002")),
            (await db.OutboxMails.Include(m => m.Attachments).SingleAsync(m => m.To == "anna@example.org")).Attachments.Single().Content));
        using var pdf = PdfDocument.Open(content);
        AssertPayment(QrReader.Lines(pdf.GetPage(1)), "EUR" + claim.Outstanding.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), claim.Reference);
    }
}
