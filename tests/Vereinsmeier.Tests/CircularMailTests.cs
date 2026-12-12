using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MimeKit;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.CircularMails;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>Accepts mails, or answers as told; can do something while a mail is on its way.</summary>
internal sealed class CircularTransport : IMailTransport
{
    public List<MimeMessage> Delivered { get; } = [];
    public Func<MimeMessage, Task>? During { get; set; }

    public async Task SendAsync(MimeMessage message, CancellationToken ct = default)
    {
        if (During is not null) await During(message);
        lock (Delivered) Delivered.Add(message);
    }

    public string[] To => Delivered.Select(m => m.To.Mailboxes.Single().Address).Order().ToArray();
}

[Trait("Category", "Integration")]
public class CircularMailTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private const string Url = "/api/circular-mails";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post, Put = HttpMethod.Put, Delete = HttpMethod.Delete;
    private static readonly byte[] Pdf = [.. "%PDF-1.4\n"u8, .. new byte[100]];

    private static string S(JsonElement e, string name) => e.GetProperty(name).GetString()!;
    private static int N(JsonElement e, string name) => e.GetProperty(name).GetInt32();
    private static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();

    private OnboardingApp App(Action<MailOptions>? mail = null)
    {
        var app = new OnboardingApp(pg);
        // Once per app, read by every later request.
        var o = app.Services.GetRequiredService<IOptions<MailOptions>>().Value;
        (o.FromAddress, o.SmtpHost) = ("app@example.org", "unused");
        mail?.Invoke(o);
        return app;
    }

    private static Dictionary<string, object?> Draft(string kind = "Information", string audience = "AllActive", string subject = "Neues von {verein}", string body = "Hallo {vorname},\n\nkomm vorbei.",
        params (string Key, object? Value)[] more)
    {
        var d = new Dictionary<string, object?> { ["kind"] = kind, ["audience"] = audience, ["subject"] = subject, ["body"] = body };
        foreach (var (key, value) in more) d[key] = value;
        return d;
    }

    private static async Task AddAsync(OnboardingApp app, params Member[] members) => await app.InScopeAsync((_, db) =>
    {
        db.Members.AddRange(members);
        return db.SaveChangesAsync();
    });

    /// <summary>Paula (Präsidentin), Anna and Bert; the mails of the admission are not part of these tests.</summary>
    private static async Task<(MembershipApplication Application, Member Anna, Member? Bert)> AdmitAsync(OnboardingApp app, string? course = null, bool household = false)
    {
        var admitted = await app.AdmitAsync(course, household: household);
        await app.InScopeAsync((_, db) => db.OutboxMails.ExecuteDeleteAsync());
        return admitted;
    }

    private static Task<OutboxRunResult> DeliverAsync(OnboardingApp app, IMailTransport transport) =>
        app.InScopeAsync((sp, _) => ActivatorUtilities.CreateInstance<MailOutbox>(sp, transport).ProcessDueAsync());

    private static async Task<(Guid Id, JsonElement Preview)> PreviewAsync(OnboardingApp app, Dictionary<string, object?> draft)
    {
        var id = Id(await app.JsonAsync(Post, Url, P, draft));
        return (id, await app.JsonAsync(Get, $"{Url}/{id}/preview", P));
    }

    private static object Confirmed(JsonElement preview) => new { count = N(preview, "count"), previewHash = S(preview, "hash") };

    private static async Task<Guid> SentAsync(OnboardingApp app, Dictionary<string, object?>? draft = null)
    {
        var (id, preview) = await PreviewAsync(app, draft ?? Draft());
        Assert.Empty(preview.GetProperty("problems").EnumerateArray());
        await app.JsonAsync(Post, $"{Url}/{id}/send", P, Confirmed(preview));
        return id;
    }

    private static async Task RefusedAsync(OnboardingApp app, HttpMethod method, string url, object? body, string part) =>
        Assert.Contains(part, await OnboardingApp.ErrorAsync(await app.SendAsync(method, url, P, body)));

    private static Declaration Consent(Member m, DateTimeOffset at, DateTimeOffset? revoked = null) =>
        new() { MemberId = m.Id, Kind = DeclarationKind.Advertising, Text = "Werbung erlaubt", TextVersion = "0", GivenAt = at, RevokedAt = revoked };

    private static async Task<HttpResponseMessage> UploadAsync(OnboardingApp app, Guid id, byte[] content, string name, string? roles = P)
    {
        var r = new HttpRequestMessage(Post, $"{Url}/{id}/attachments");
        if (roles is not null) r.Headers.Add("X-Test-Roles", roles);
        var part = new ByteArrayContent(content);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        r.Content = new MultipartFormDataContent { { part, "file", name } };
        return await app.CreateClient().SendAsync(r);
    }

    private static async Task<string[]> AddressesAsync(OnboardingApp app, Dictionary<string, object?> draft) =>
        (await PreviewAsync(app, draft)).Preview.GetProperty("recipients").EnumerateArray().Select(r => S(r, "address")).Order().ToArray();

    [Fact]
    public async Task Recipients_come_from_active_members_by_type_course_function_and_single_persons()
    {
        await using var app = App();
        var (_, anna, _) = await AdmitAsync(app, course: "Grundkurs");
        var bert = OnboardingApp.Member(3, "Bert", "Beispiel", "bert@example.org");
        bert.Type = MemberType.Honorary;
        var former = OnboardingApp.Member(4, "Emil", "Beispiel", "emil@example.org", MemberStatus.Left);
        var applied = OnboardingApp.Member(5, "Fritz", "Beispiel", "fritz@example.org", MemberStatus.Applied);
        await AddAsync(app, bert, former, applied);

        Assert.Equal(["anna@example.org", "bert@example.org", "paula@example.org"], await AddressesAsync(app, Draft()));
        Assert.Equal(["bert@example.org"], await AddressesAsync(app, Draft(audience: "MemberTypes", more: ("memberTypes", new[] { "Honorary" }))));
        Assert.Equal(["anna@example.org"], await AddressesAsync(app, Draft(audience: "Course", more: ("courseName", "Grundkurs"))));
        Assert.Equal(["paula@example.org"], await AddressesAsync(app, Draft(audience: "Functions", more: ("functions", new[] { "Präsidentin" }))));
        // Persons added by hand follow the same rules: former members and applicants never receive anything.
        Assert.Equal(["anna@example.org"], await AddressesAsync(app, Draft(audience: "SinglePersons", more: ("addedMemberIds", new[] { anna.Id, former.Id, applied.Id }))));
        Assert.Equal(["anna@example.org", "paula@example.org"], await AddressesAsync(app, Draft(more: ("removedMemberIds", new[] { bert.Id }))));

        var options = await app.JsonAsync(Get, $"{Url}/options", P);
        Assert.Equal("Grundkurs", Assert.Single(options.GetProperty("courses").EnumerateArray()).GetString());
        Assert.Equal("Präsidentin", Assert.Single(options.GetProperty("functions").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Each_recipient_gets_one_mail_with_the_own_address_the_attachment_and_a_working_link()
    {
        await using var app = App();
        var (_, anna, _) = await AdmitAsync(app);
        await AddAsync(app, OnboardingApp.Member(3, "Cara", "Musterfrau", "ANNA@example.org"));
        var id = Id(await app.JsonAsync(Post, Url, P, Draft()));
        Assert.Equal(HttpStatusCode.OK, (await UploadAsync(app, id, Pdf, "Plan.pdf")).StatusCode);
        var preview = await app.JsonAsync(Get, $"{Url}/{id}/preview", P);
        Assert.Equal((2, 3), (N(preview, "count"), N(preview, "persons")));
        var sent = await app.JsonAsync(Post, $"{Url}/{id}/send", P, Confirmed(preview));
        Assert.Equal(("Sent", "tester"), (S(sent, "status"), S(sent, "sentBy")));
        Assert.Equal(2, N(sent.GetProperty("delivery"), "waiting"));

        // The attachment is stored once, not per mail.
        Assert.Equal(0, await app.InScopeAsync((_, db) => db.Set<OutboxAttachment>().CountAsync()));
        var transport = new CircularTransport();
        Assert.Equal(2, (await DeliverAsync(app, transport)).Sent);
        Assert.Equal(["anna@example.org", "paula@example.org"], transport.To);
        var mail = transport.Delivered.Single(m => m.To.Mailboxes.Single().Address == "anna@example.org");
        Assert.Equal("Neues von Musterverein", mail.Subject);
        Assert.Equal("Plan.pdf", Assert.IsType<MimePart>(Assert.Single(mail.Attachments), exactMatch: false).FileName);
        Assert.DoesNotContain("paula", mail.ToString());
        Assert.Contains("Hallo Anna und Cara,", mail.TextBody!);

        // The link works without login, only after the click, for everybody the mail addressed.
        var token = mail.TextBody!.Split("/abmelden#")[1].Split('\n')[0].Trim();
        var client = app.CreateClient();
        var shown = await (await client.PostAsJsonAsync("/api/mail-preferences/link", new { token })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(("Information", false), (S(shown, "kind"), shown.GetProperty("stopped").GetBoolean()));
        Assert.Equal(3, N((await PreviewAsync(app, Draft())).Preview, "persons"));
        for (var i = 0; i < 2; i++)
            Assert.True((await (await client.PostAsJsonAsync("/api/mail-preferences/stop", new { token })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("stopped").GetBoolean());
        var after = (await PreviewAsync(app, Draft())).Preview;
        Assert.Equal((1, 2), (N(after, "count"), N(after, "leftOut")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync("/api/mail-preferences/stop", new { token = token[..^3] })).StatusCode);
        Assert.Equal(2, N((await app.JsonAsync(Get, $"{Url}/{id}", P)).GetProperty("delivery"), "sent"));
        Assert.NotNull(anna);
    }

    [Fact]
    public async Task Repeated_and_parallel_clicks_on_send_never_send_twice()
    {
        await using var app = App();
        await AdmitAsync(app);
        var (id, preview) = await PreviewAsync(app, Draft());
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => app.SendAsync(Post, $"{Url}/{id}/send", P, Confirmed(preview))));
        Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
        Assert.Equal(2, await app.InScopeAsync((_, db) => db.OutboxMails.CountAsync(m => m.CircularMailId == id)));

        var transport = new CircularTransport { During = _ => Task.Delay(30) };
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => DeliverAsync(app, transport)));
        await DeliverAsync(app, transport);
        Assert.Equal(["anna@example.org", "paula@example.org"], transport.To);
    }

    [Fact]
    public async Task Only_what_was_shown_is_sent()
    {
        await using var app = App();
        await AdmitAsync(app);
        var (id, preview) = await PreviewAsync(app, Draft());
        await RefusedAsync(app, Post, $"{Url}/{id}/send", new { count = 1, previewHash = S(preview, "hash") }, "geändert");
        await RefusedAsync(app, Post, $"{Url}/{id}/send", new { count = 2 }, "geändert");
        await AddAsync(app, OnboardingApp.Member(3, "Bert", "Beispiel", "bert@example.org"));
        await RefusedAsync(app, Post, $"{Url}/{id}/send", Confirmed(preview), "3 E-Mails");

        // A second person works with an old state of the draft.
        var draft = await app.JsonAsync(Get, $"{Url}/{id}", P);
        var changed = Draft(subject: "Geändert", more: ("updatedAt", draft.GetProperty("updatedAt").GetDateTimeOffset()));
        await app.JsonAsync(Put, $"{Url}/{id}", P, changed);
        await RefusedAsync(app, Put, $"{Url}/{id}", changed, "inzwischen geändert");
        Assert.Equal(0, await app.InScopeAsync((_, db) => db.OutboxMails.CountAsync(m => m.CircularMailId != null)));

        preview = await app.JsonAsync(Get, $"{Url}/{id}/preview", P);
        await app.JsonAsync(Post, $"{Url}/{id}/send", P, Confirmed(preview));
        await RefusedAsync(app, Put, $"{Url}/{id}", changed, "schon verschickt");
        await RefusedAsync(app, Delete, $"{Url}/{id}", null, "schon verschickt");
        Assert.Contains("schon verschickt", await OnboardingApp.ErrorAsync(await UploadAsync(app, id, Pdf, "x.pdf")));
    }

    [Fact]
    public async Task Problems_are_named_and_block_the_sending()
    {
        await using var app = App(o => o.FromAddress = "");
        await AdmitAsync(app);
        var (id, preview) = await PreviewAsync(app, Draft(audience: "SinglePersons", subject: "Hallo {vorname}", body: ""));
        var problems = string.Join('|', preview.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
        foreach (var part in new[] { "Der Text fehlt", "Betreff: unbekannte Platzhalter {vorname}", "keine Empfänger", "keine Antwortadresse" }) Assert.Contains(part, problems);
        await RefusedAsync(app, Post, $"{Url}/{id}/send", Confirmed(preview), "keine Empfänger");
        await RefusedAsync(app, Post, $"{Url}/{id}/send", new { }, "Der Text fehlt");
    }

    [Fact]
    public async Task Advertising_goes_only_to_members_with_a_valid_consent()
    {
        await using var app = App();
        var (_, anna, bert) = await AdmitAsync(app, household: true);
        var dora = OnboardingApp.Member(5, "Dora", "Beispiel", "dora@example.org");
        await AddAsync(app, dora);
        await app.InScopeAsync((_, db) =>
        {
            db.Declarations.AddRange(Consent(anna, app.Clock.Now), Consent(bert!, app.Clock.Now.AddDays(-2), app.Clock.Now.AddDays(-1)),
                new Declaration { MemberId = dora.Id, Kind = DeclarationKind.Photo, Text = "Fotos", TextVersion = "1", GivenAt = app.Clock.Now });
            return db.SaveChangesAsync();
        });
        var id = await SentAsync(app, Draft("Advertising"));
        var dto = await app.JsonAsync(Get, $"{Url}/{id}", P);
        Assert.Equal((1, 3), (N(dto, "recipientCount"), N(dto, "leftOutCount")));
        var transport = new CircularTransport();
        await DeliverAsync(app, transport);
        Assert.Equal(["anna@example.org"], transport.To);
        Assert.StartsWith("Werbung von Musterverein", transport.Delivered[0].TextBody!);

        // The link withdraws the consent and tells nobody twice.
        var token = transport.Delivered[0].TextBody!.Split("/abmelden#")[1].Split('\n')[0].Trim();
        for (var i = 0; i < 2; i++) (await app.CreateClient().PostAsJsonAsync("/api/mail-preferences/stop", new { token })).EnsureSuccessStatusCode();
        Assert.Single(await app.MailsAsync(MemberDeclarations.AdvertisingRevokedKind));
        Assert.Equal(0, N((await PreviewAsync(app, Draft("Advertising"))).Preview, "count"));
        Assert.Null((await app.InScopeAsync((_, db) => db.Members.AsNoTracking().SingleAsync(m => m.Id == anna.Id))).InformationMailsOffAt);
    }

    [Fact]
    public async Task Who_leaves_or_withdraws_before_the_delivery_gets_nothing_and_a_corrected_address_is_used()
    {
        await using var app = App();
        var (_, anna, bert) = await AdmitAsync(app, household: true);
        var dora = OnboardingApp.Member(5, "Dora", "Beispiel", "dora@example.org");
        var emil = OnboardingApp.Member(6, "Emil", "Beispiel", "emil@example.org");
        await AddAsync(app, dora, emil);
        var id = await SentAsync(app);
        await app.InScopeAsync(async (_, db) =>
        {
            (await db.Members.SingleAsync(m => m.Id == anna.Id)).Status = MemberStatus.Left;
            (await db.Members.SingleAsync(m => m.Id == bert!.Id)).InformationMailsOffAt = app.Clock.Now;
            (await db.Members.SingleAsync(m => m.Id == dora.Id)).Email = "dora.neu@example.org";
            (await db.Members.SingleAsync(m => m.Id == emil.Id)).Email = "paula@example.org";
            await db.SaveChangesAsync();
        });
        var transport = new CircularTransport();
        await DeliverAsync(app, transport);
        Assert.Equal(["dora.neu@example.org", "paula@example.org"], transport.To);
        var stopped = (await app.JsonAsync(Get, $"{Url}/{id}/recipients", P)).EnumerateArray().Where(r => S(r, "state") == "Stopped").ToDictionary(r => S(r, "address"), r => S(r, "detail"));
        Assert.Equal(new Dictionary<string, string>
        {
            ["anna@example.org"] = CircularMailDelivery.NoMember, ["bert@example.org"] = CircularMailDelivery.NotWanted, ["emil@example.org"] = CircularMailDelivery.Changed,
        }, stopped);
        Assert.Equal(3, N((await app.JsonAsync(Get, $"{Url}/{id}", P)).GetProperty("delivery"), "stopped"));
    }

    [Fact]
    public async Task Clear_failures_are_repeated_and_unclear_ones_only_when_a_person_asks()
    {
        await using var app = App(o => (o.OutboxMaxAttempts, o.OutboxRetryBaseSeconds) = (2, 60));
        await AdmitAsync(app);
        var id = await SentAsync(app);
        var transport = new CircularTransport
        {
            During = m => throw (m.To.Mailboxes.Single().Address.StartsWith("anna") ? new DeliveryUnclearException("SMTP send: no answer", new TimeoutException()) : new IOException("refused")),
        };
        await DeliverAsync(app, transport);
        app.Clock.Now = app.Clock.Now.AddMinutes(2);
        Assert.Equal(1, (await DeliverAsync(app, transport)).Failed);
        async Task<Dictionary<string, JsonElement>> ListAsync() => (await app.JsonAsync(Get, $"{Url}/{id}/recipients", P)).EnumerateArray().ToDictionary(r => S(r, "address"));
        var list = await ListAsync();
        Assert.Equal(("Unclear", "Failed"), (S(list["anna@example.org"], "state"), S(list["paula@example.org"], "state")));

        // All at once takes only the clear failure, one of two parallel clicks finds nothing.
        transport.During = null;
        var answers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => app.SendAsync(Post, $"{Url}/{id}/resend", P, new { })));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.UnprocessableEntity], answers.Select(a => a.StatusCode).Order());
        await DeliverAsync(app, transport);
        Assert.Equal(["paula@example.org"], transport.To);

        var anna = Id(list["anna@example.org"]);
        await RefusedAsync(app, Post, $"{Url}/{id}/resend", new { recipientId = anna }, "keine fehlgeschlagene");
        await RefusedAsync(app, Post, $"{Url}/{id}/resend", new { althoughUnclear = true }, "keine fehlgeschlagene");
        // The general outbox page does not offer a way around the question.
        var outbox = await app.InScopeAsync((_, db) => db.OutboxMails.Where(m => m.To == "anna@example.org" && m.CircularMailId == id).Select(m => m.Id).SingleAsync());
        await app.InScopeAsync(async (sp, _) => Assert.Contains("unklar", (await Assert.ThrowsAsync<DomainException>(() =>
            ActivatorUtilities.CreateInstance<MailOutbox>(sp, transport).RetryAsync(outbox))).Message));
        await app.JsonAsync(Post, $"{Url}/{id}/resend", P, new { recipientId = anna, althoughUnclear = true });
        await DeliverAsync(app, transport);
        Assert.Equal(["anna@example.org", "paula@example.org"], transport.To);
        await RefusedAsync(app, Post, $"{Url}/{id}/resend", new { recipientId = anna, althoughUnclear = true }, "keine fehlgeschlagene");
    }

    [Fact]
    public async Task A_crash_during_the_delivery_never_leads_to_a_second_mail()
    {
        await using var app = App();
        await AdmitAsync(app);
        var id = await SentAsync(app, Draft(more: ("removedMemberIds", new[] { await app.InScopeAsync((_, db) => db.Members.Where(m => m.FirstName == "Paula").Select(m => m.Id).SingleAsync()) })));
        // As the process leaves it when it dies after the handover.
        await app.InScopeAsync((_, db) => db.OutboxMails.Where(m => m.CircularMailId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.DeliveryOpen, true).SetProperty(m => m.LastAttemptAt, app.Clock.Now)));
        var transport = new CircularTransport();
        await DeliverAsync(app, transport);
        Assert.Equal("Waiting", S(Assert.Single((await app.JsonAsync(Get, $"{Url}/{id}/recipients", P)).EnumerateArray()), "state"));
        app.Clock.Now = app.Clock.Now.AddMinutes(30);
        Assert.Equal(1, (await DeliverAsync(app, transport)).Failed);
        await DeliverAsync(app, transport);
        Assert.Empty(transport.Delivered);
        Assert.Equal("Unclear", S(Assert.Single((await app.JsonAsync(Get, $"{Url}/{id}/recipients", P)).EnumerateArray()), "state"));
    }

    [Fact]
    public async Task The_sending_limit_spreads_the_mails_and_never_holds_back_others()
    {
        await using var app = App(o => o.CircularMailsPerHour = 2);
        await AddAsync(app, Enumerable.Range(1, 5).Select(i => OnboardingApp.Member(i, "Person" + i, "Beispiel", $"p{i}@example.org")).ToArray());
        var (id, preview) = await PreviewAsync(app, Draft());
        Assert.Equal((5, 2), (N(preview, "count"), N(preview, "hours")));
        await app.JsonAsync(Post, $"{Url}/{id}/send", P, Confirmed(preview));
        await app.InScopeAsync(async (sp, db) =>
        {
            await sp.GetRequiredService<IMailSender>().SendAsync("eilig@example.org", "Einladung", "Text");
            await db.SaveChangesAsync();
        });
        var transport = new CircularTransport();
        Assert.Equal(3, (await DeliverAsync(app, transport)).Sent);
        Assert.Equal("eilig@example.org", transport.Delivered[0].To.Mailboxes.Single().Address);
        Assert.Equal(0, (await DeliverAsync(app, transport)).Sent);
        app.Clock.Now = app.Clock.Now.AddMinutes(61);
        Assert.Equal(2, (await DeliverAsync(app, transport)).Sent);
        app.Clock.Now = app.Clock.Now.AddMinutes(61);
        Assert.Equal(1, (await DeliverAsync(app, transport)).Sent);
        Assert.Equal(6, transport.To.Distinct().Count());
    }

    [Fact]
    public async Task Attachments_are_checked_by_content_size_and_number()
    {
        await using var app = App(o => o.CircularAttachmentsMaxMb = 1);
        var id = Id(await app.JsonAsync(Post, Url, P, Draft()));
        async Task<string> Refused(byte[] content, string name) => await OnboardingApp.ErrorAsync(await UploadAsync(app, id, content, name));
        Assert.Contains("PDF-, JPEG- oder PNG", await Refused("MZ programm"u8.ToArray(), "harmlos.pdf"));
        Assert.Contains("leer", await Refused([], "leer.pdf"));
        Assert.Contains("zu groß", await Refused([.. Pdf, .. new byte[1024 * 1024]], "gross.pdf"));
        (await UploadAsync(app, id, [.. Pdf, .. new byte[600 * 1024]], "../erste.exe")).EnsureSuccessStatusCode();
        Assert.Contains("zusammen zu groß", await Refused([.. Pdf, .. new byte[600 * 1024]], "zweite.pdf"));
        for (var i = 1; i < CircularMailService.MaxAttachments; i++) (await UploadAsync(app, id, Pdf, $"{i}.pdf")).EnsureSuccessStatusCode();
        Assert.Contains("Mehr als 10", await Refused(Pdf, "elf.pdf"));
        var first = (await app.JsonAsync(Get, $"{Url}/{id}", P)).GetProperty("attachments")[0];
        Assert.Equal("erste.pdf", S(first, "name"));
        var file = await app.SendAsync(Get, $"{Url}/{id}/attachments/{Id(first)}", P);
        Assert.Equal("application/pdf", file.Content.Headers.ContentType!.MediaType);
        Assert.Equal(9, (await app.JsonAsync(Delete, $"{Url}/{id}/attachments/{Id(first)}", P)).GetProperty("attachments").GetArrayLength());
        Assert.Equal(HttpStatusCode.Unauthorized, (await UploadAsync(app, id, Pdf, "x.pdf", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(app, id, Pdf, "x.pdf", "mitglied")).StatusCode);
    }

    [Fact]
    public async Task The_test_mail_goes_only_to_the_verified_address_of_the_account()
    {
        await using var app = App();
        await AdmitAsync(app);
        var id = Id(await app.JsonAsync(Post, Url, P, Draft()));
        (await UploadAsync(app, id, Pdf, "Plan.pdf")).EnsureSuccessStatusCode();
        async Task<HttpResponseMessage> TestAsync(string? email, string verified)
        {
            var r = new HttpRequestMessage(Post, $"{Url}/{id}/test");
            r.Headers.Add("X-Test-Roles", P);
            r.Headers.Add("X-Test-Sub", "paula");
            if (email is not null) r.Headers.Add("X-Test-Email", email);
            r.Headers.Add("X-Test-Email-Verified", verified);
            return await app.CreateClient().SendAsync(r);
        }
        Assert.Contains("bestätigte E-Mail-Adresse", await OnboardingApp.ErrorAsync(await TestAsync("paula@example.org", "false")));
        Assert.Contains("bestätigte E-Mail-Adresse", await OnboardingApp.ErrorAsync(await TestAsync(null, "true")));
        (await TestAsync("paula@example.org", "true")).EnsureSuccessStatusCode();
        var transport = new CircularTransport();
        await DeliverAsync(app, transport);
        var mail = Assert.Single(transport.Delivered);
        Assert.Equal(("[Test] Neues von Musterverein", "paula@example.org"), (mail.Subject, mail.To.Mailboxes.Single().Address));
        Assert.Single(mail.Attachments);
        Assert.Contains(CircularMailText.TestLink, mail.TextBody!);
        Assert.Equal("Draft", S(await app.JsonAsync(Get, $"{Url}/{id}", P), "status"));
        // Nothing of a deleted draft stays.
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(Delete, $"{Url}/{id}", P)).StatusCode);
        Assert.Equal((0, 0), await app.InScopeAsync(async (_, db) => (await db.OutboxMails.CountAsync(m => m.RelatedId == id), await db.SentMails.CountAsync(m => m.RelatedId == id))));
    }

    [Fact]
    public async Task Only_the_Praesidium_has_access()
    {
        await using var app = App();
        await AdmitAsync(app);
        var (id, preview) = await PreviewAsync(app, Draft());
        (HttpMethod, string, object?)[] calls =
        [
            (Get, Url, null), (Post, Url, Draft()), (Get, $"{Url}/options", null), (Get, $"{Url}/{id}", null), (Put, $"{Url}/{id}", Draft()), (Delete, $"{Url}/{id}", null),
            (Get, $"{Url}/{id}/preview", null), (Post, $"{Url}/{id}/test", null), (Post, $"{Url}/{id}/send", Confirmed(preview)), (Get, $"{Url}/{id}/recipients", null),
            (Post, $"{Url}/{id}/resend", new { }), (Get, $"{Url}/{id}/attachments/{id}", null), (Delete, $"{Url}/{id}/attachments/{id}", null),
        ];
        foreach (var (method, url, body) in calls)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(method, url, null, body)).StatusCode);
            foreach (var role in new[] { "kassier", "rechnungspruefer", "mitglied" })
                Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(method, url, role, body)).StatusCode);
        }
        foreach (var url in new[] { "", "/information", "/advertising" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(url == "" ? Get : Put, "/api/me/mail-preferences" + url, null, url == "" ? null : new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(Get, Url, "vizepraesident")).StatusCode);
    }

    [Fact]
    public async Task Members_decide_about_information_and_advertising_themselves()
    {
        await using var app = App();
        var (_, anna, bert) = await AdmitAsync(app, household: true);
        await app.InScopeAsync(async (_, db) =>
        {
            foreach (var (m, sub) in new[] { (anna, "sub-anna"), (bert!, "sub-bert") })
                db.AccountLinks.Add(new AccountLink { Subject = sub, Username = sub, MemberId = m.Id, Status = LinkStatus.Confirmed, RequestedAt = app.Clock.Now });
            (await db.Members.SingleAsync(m => m.Id == bert!.Id)).BirthDate = new DateOnly(2012, 12, 13); // 14 tomorrow
            await db.SaveChangesAsync();
        });
        const string url = "/api/me/mail-preferences";
        var start = await app.JsonAsync(Get, url, "mitglied", sub: "sub-anna");
        Assert.True(start.GetProperty("information").GetBoolean());
        Assert.Equal(JsonValueKind.Null, start.GetProperty("advertisingSince").ValueKind);
        var off = await app.JsonAsync(Put, $"{url}/information", "mitglied", new { wanted = false }, "sub-anna");
        app.Clock.Now = app.Clock.Now.AddHours(1);
        Assert.Equal(S(off, "informationOffSince"), S(await app.JsonAsync(Put, $"{url}/information", "mitglied", new { wanted = false }, "sub-anna"), "informationOffSince"));
        Assert.True((await app.JsonAsync(Put, $"{url}/information", "mitglied", new { wanted = true }, "sub-anna")).GetProperty("information").GetBoolean());

        var consent = new { consent = true, consentTextVersion = S(start, "consentTextVersion") };
        Assert.Contains("inzwischen geändert", await OnboardingApp.ErrorAsync(await app.SendAsync(Put, $"{url}/advertising", "mitglied", new { consent = true, consentTextVersion = "alt" }, "sub-anna")));
        Assert.Contains("ab 14", await OnboardingApp.ErrorAsync(await app.SendAsync(Put, $"{url}/advertising", "mitglied", consent, "sub-bert")));
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => app.JsonAsync(Put, $"{url}/advertising", "mitglied", consent, "sub-anna")));
        var stored = await app.InScopeAsync((_, db) => db.Declarations.AsNoTracking().SingleAsync(d => d.Kind == DeclarationKind.Advertising));
        Assert.Equal((anna.Id, S(start, "consentText"), S(start, "consentTextVersion")), (stored.MemberId!.Value, stored.Text, stored.TextVersion));
        Assert.Equal(1, N((await PreviewAsync(app, Draft("Advertising"))).Preview, "count"));

        // Withdrawn in the list of declarations, as for photos.
        await app.JsonAsync(Post, $"/api/me/declarations/{stored.Id}/revoke", "mitglied", sub: "sub-anna");
        Assert.Equal(JsonValueKind.Null, (await app.JsonAsync(Get, url, "mitglied", sub: "sub-anna")).GetProperty("advertisingSince").ValueKind);
        Assert.Equal("paula@example.org", Assert.Single(await app.MailsAsync(MemberDeclarations.AdvertisingRevokedKind)).To);

        var export = (await app.JsonAsync(Get, "/api/me/export", "mitglied", sub: "sub-anna")).ToString();
        Assert.Contains("informationMailsOffSince", export);
        Assert.Contains("Advertising", export);
    }

    [Fact]
    public async Task An_objection_outside_the_app_stops_the_mails_after_the_identity_check()
    {
        await using var app = App();
        var (_, anna, _) = await AdmitAsync(app);
        var id = Id(await app.JsonAsync(Post, "/api/privacy/requests", P, new { kind = "Objection", receivedOn = "2026-12-12", memberId = anna.Id }));
        await RefusedAsync(app, Post, $"/api/privacy/requests/{id}/stop-mails", null, "Identität");
        await app.JsonAsync(Post, $"/api/privacy/requests/{id}/identity", P, new { method = "Rückruf" });
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(Post, $"/api/privacy/requests/{id}/stop-mails", P)).StatusCode);
        Assert.Equal(1, N((await PreviewAsync(app, Draft())).Preview, "leftOut"));
        await RefusedAsync(app, Post, $"/api/privacy/requests/{id}/stop-mails", null, "schon jetzt nicht");
    }

    [Fact]
    public async Task The_recipient_list_is_deleted_after_the_period_and_the_text_stays()
    {
        await using var app = App();
        var (_, anna, _) = await AdmitAsync(app);
        var id = await SentAsync(app, Draft(more: ("addedMemberIds", new[] { anna.Id })));
        var draft = Id(await app.JsonAsync(Post, Url, P, Draft()));
        await DeliverAsync(app, new CircularTransport());
        Task<int> RunAsync() => app.InScopeAsync((sp, _) => sp.GetServices<IDailyMemberJob>().OfType<CircularMailDeletionJob>().Single().RunAsync());
        app.Clock.Now = new DateTimeOffset(2027, 12, 11, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, await RunAsync());
        app.Clock.Now = app.Clock.Now.AddDays(1);
        Assert.Equal(2, await RunAsync());
        Assert.Equal(0, await RunAsync());
        var dto = await app.JsonAsync(Get, $"{Url}/{id}", P);
        Assert.Equal((2, "Neues von {verein}", 0), (N(dto, "recipientCount"), S(dto, "subject"), dto.GetProperty("addedMemberIds").GetArrayLength()));
        Assert.Equal(JsonValueKind.Null, dto.GetProperty("delivery").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(Get, $"{Url}/{draft}", P)).StatusCode);
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal((0, 0, 0), (await db.CircularRecipients.CountAsync(), await db.OutboxMails.CountAsync(m => m.RelatedId == id), await db.SentMails.CountAsync(m => m.RelatedId == id)));
        });
    }

    [Fact]
    public async Task Anonymising_a_member_empties_the_lists_and_the_audit_log_names_nobody()
    {
        await using var app = App();
        var (_, anna, _) = await AdmitAsync(app);
        var child = OnboardingApp.Member(3, "Cara", "Musterfrau", "");
        child.HouseholdHeadId = anna.Id;
        await AddAsync(app, child);
        var id = await SentAsync(app, Draft(body: "Geheimer Text {vorname}", more: ("addedMemberIds", new[] { anna.Id, child.Id })));
        await DeliverAsync(app, new CircularTransport());
        var export = await app.InScopeAsync(async (_, db) => JsonSerializer.Serialize(await CircularMailPersonalData.ExportAsync(db, await db.Members.SingleAsync(m => m.Id == child.Id), default)));
        Assert.Contains("Neues von", export);
        Assert.DoesNotContain("anna@", export);

        // The child goes: the mail to Anna stays listed, without the child and its name.
        async Task AnonymiseAsync(Member m) => await app.InScopeAsync(async (_, db) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await CircularMailPersonalData.AnonymiseAsync(db, m.Id, m.Email, false, default);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        });
        await AnonymiseAsync(child);
        await app.InScopeAsync(async (_, db) =>
        {
            var r = await db.CircularRecipients.SingleAsync(x => x.Address == "anna@example.org");
            Assert.Equal([anna.Id], r.MemberIds);
            Assert.Equal(CircularMailPersonalData.RemovedText, (await db.OutboxMails.SingleAsync(m => m.Id == r.OutboxMailId)).Body);
            Assert.Equal([anna.Id], (await db.CircularMails.SingleAsync()).AddedMemberIds);
        });
        await AnonymiseAsync(anna);
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal("paula@example.org", (await db.CircularRecipients.SingleAsync()).Address);
            Assert.False(await db.OutboxMails.AnyAsync(m => m.CircularMailId == id && m.To == "anna@example.org"));
            Assert.Empty((await db.CircularMails.SingleAsync()).AddedMemberIds);
            var audit = string.Concat(await db.AuditEntries.Where(a => a.Entity.StartsWith("Circular")).Select(a => a.Changes).ToListAsync());
            Assert.Contains("ContentSha256", audit);
            foreach (var value in new[] { "anna@", "paula@", "Geheimer", "Neues von", anna.Id.ToString() }) Assert.DoesNotContain(value, audit);
        });
    }

    [Fact]
    public async Task Settings_keep_one_text_per_version_and_check_the_reply_address()
    {
        await using var app = App();
        var s = await app.JsonAsync(Get, "/api/settings", P);
        Dictionary<string, object?> With(object circular) => new(s.EnumerateObject().Where(p => p.Name is not ("overridden" or "updatedAt" or "updatedBy" or "placeholders"))
            .ToDictionary(p => p.Name, p => (object?)p.Value)) { ["circularMail"] = circular };
        var old = s.GetProperty("circularMail");
        Assert.Equal(12, N(old, "recipientRetentionMonths"));
        await RefusedAsync(app, Put, "/api/settings", With(new { replyTo = "kein", recipientRetentionMonths = 0, consentText = "x", consentTextVersion = "1" }), "Antwortadresse");
        await RefusedAsync(app, Put, "/api/settings", With(new { recipientRetentionMonths = 6, consentText = "Anderer Text", consentTextVersion = "1" }), "neue Textversion");
        var saved = await app.JsonAsync(Put, "/api/settings", P, With(new { replyTo = " Praesidium@example.org", recipientRetentionMonths = 6, consentText = "Anderer Text", consentTextVersion = "2" }));
        Assert.Equal((6, "2"), (N(saved.GetProperty("circularMail"), "recipientRetentionMonths"), S(saved.GetProperty("circularMail"), "consentTextVersion")));
        Assert.Equal("praesidium@example.org", S(await app.JsonAsync(Get, $"{Url}/options", P), "replyTo"), ignoreCase: true);
    }
}
