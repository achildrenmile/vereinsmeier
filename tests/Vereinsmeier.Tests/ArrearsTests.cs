using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>UC-F-03: printed reminders, the report to the Präsidium and the agenda item. Today is 2026-12-12.</summary>
[Trait("Category", "Integration")]
public class ArrearsTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly DateOnly Today = new(2026, 12, 12);

    private static FeeClaim Claim(Member m, DateOnly due, DateOnly? notified, int level = 0, DateOnly? last = null) => new()
    {
        MemberId = m.Id, Year = 2026, Category = "single", Amount = 30m, DueDate = due, NotifiedOn = notified, DunningLevel = level, LastDunningOn = last, Reference = $"MV-2026-{m.Number:0000}",
    };

    private static Task<int> ReportAsync(OnboardingApp app) => app.InScopeAsync(async (sp, _) =>
        await sp.GetServices<IDailyMemberJob>().OfType<ArrearsReportJob>().Single().RunAsync());

    private static Task<List<OutboxMail>> MailsAsync(OnboardingApp app, string kind) => app.InScopeAsync((_, db) => db.OutboxMails.Where(m => m.Kind == kind).OrderBy(m => m.To).ToListAsync());

    [Fact]
    public async Task The_whole_Praesidium_gets_one_mail_once_and_the_agenda_shows_the_payment()
    {
        await using var app = new OnboardingApp(pg);
        var (anna, bert, carl, dora) = (OnboardingApp.Member(11, "Anna", "Musterfrau", "anna@example.org"), OnboardingApp.Member(12, "Bert", "Beispiel", "bert@example.org"),
            OnboardingApp.Member(13, "Carl", "Pausiert", "carl@example.org"), OnboardingApp.Member(14, "Dora", "Später", "dora@example.org"));
        var claims = new[] { anna, bert, carl, dora }.Select(m => Claim(m, new(2026, 9, 30), new(2026, 9, 1), 2, m == dora ? Today.AddDays(-13) : Today.AddDays(-14))).ToList();
        claims[1].PaidAmount = 10m;
        await app.InScopeAsync(async (_, db) =>
        {
            await Officers.AddAsync(db, ("petra", "Präsident"), ("viktor", "Vizepräsident"), ("kurt", "Kassier"), ("otto", null));
            db.Members.AddRange(anna, bert, carl, dora);
            db.FeeClaims.AddRange(claims);
            db.DunningPauses.Add(new DunningPause { MemberId = carl.Id, StartsOn = Today, Reason = "vereinbart" });
            await db.SaveChangesAsync();
        });

        Assert.Equal(2, await ReportAsync(app));
        Assert.Equal(0, await ReportAsync(app));
        var mails = await MailsAsync(app, ArrearsReportJob.Kind);
        Assert.Equal(["kurt@example.org", "petra@example.org", "viktor@example.org"], mails.Select(m => m.To));
        Assert.Contains("Anna Musterfrau: 30,00 € offen. Eine Beendigung ist laut Statuten seit 01.12.2026 möglich.", mails[0].Body);
        Assert.Contains("Bert Beispiel: 20,00 € offen", mails[0].Body);
        Assert.Contains("https://app.example.org/", mails[0].Body);
        Assert.DoesNotContain("Pausiert", mails[0].Body);
        Assert.DoesNotContain("Später", mails[0].Body);

        async Task<List<string>> DashboardAsync() => (await app.JsonAsync(HttpMethod.Get, "/api/members/endings/attention", P)).GetProperty("arrears").EnumerateArray().Select(a => a.GetProperty("name").GetString()!).ToList();
        Assert.Equal(["Anna Musterfrau", "Bert Beispiel"], await DashboardAsync());

        var suggestion = (await app.JsonAsync(HttpMethod.Get, "/api/meetings/arrears-suggestions", P)).EnumerateArray().First();
        var text = suggestion.GetProperty("text").GetString()!;
        object New(int item, string body = "Praesidium") => new { body, startsAt = "2026-12-14T18:00:00Z", location = "Vereinsheim", agenda = new[] { "Begrüßung", text }, agendaClaims = new[] { new { item, claimId = claims[0].Id } } };
        Assert.Contains("ungültig", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, "/api/meetings", P, New(2))));
        Assert.Contains("ungültig", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, "/api/meetings", P, New(1, "GeneralAssembly"))));
        var meeting = (await app.JsonAsync(HttpMethod.Post, "/api/meetings", P, New(1))).GetProperty("id").GetGuid();
        Assert.Single((await app.JsonAsync(HttpMethod.Get, "/api/meetings/arrears-suggestions", P)).EnumerateArray());

        async Task<List<string>> AgendaAsync() => (await app.JsonAsync(HttpMethod.Get, $"/api/meetings/{meeting}/detail", P)).GetProperty("agenda").EnumerateArray().Select(a => a.GetString()!).ToList();
        Assert.Equal(["Begrüßung", "Beitragsrückstand Anna Musterfrau (2026)"], await AgendaAsync());
        async Task PayAsync(DateOnly on) => await app.InScopeAsync(async (_, db) =>
        {
            var c = await db.FeeClaims.SingleAsync(x => x.Id == claims[0].Id);
            (c.PaidAmount, c.Status) = (30m, ClaimStatus.Paid);
            await db.FeePayments.ExecuteDeleteAsync();
            db.FeePayments.Add(new FeePayment { ClaimId = c.Id, PaymentDate = on, Amount = 30m });
            await db.SaveChangesAsync();
        });
        await PayAsync(new(2026, 12, 15)); // after the meeting: its agenda stays
        Assert.DoesNotContain("bezahlt", (await AgendaAsync())[1]);
        await PayAsync(new(2026, 12, 13));
        Assert.Equal("Beitragsrückstand Anna Musterfrau (2026) – bezahlt", (await AgendaAsync())[1]);
        Assert.Contains("– bezahlt", (await app.JsonAsync(HttpMethod.Get, $"/api/meetings/{meeting}/invitation-preview", P)).GetProperty("text").GetString());
        Assert.Equal(["Bert Beispiel"], await DashboardAsync());
    }

    [Fact]
    public async Task Members_who_were_not_reached_are_named_with_the_reason()
    {
        await using var app = new OnboardingApp(pg);
        var (otto, erna, fritz) = (OnboardingApp.Member(11, "Otto", "Ohne", ""), OnboardingApp.Member(12, "Erna", "Brief", ""), OnboardingApp.Member(13, "Fritz", "Falsch", "fritz@example.org"));
        var failed = Claim(fritz, new(2026, 9, 30), new(2026, 9, 1), 2, Today.AddDays(-20));
        await app.InScopeAsync(async (_, db) =>
        {
            await Officers.AddAsync(db, ("petra", "Präsident"));
            db.Members.AddRange(otto, erna, fritz);
            var letter = Claim(erna, new(2026, 9, 30), new(2026, 10, 1));
            letter.NotifiedByLetter = true;
            db.FeeClaims.AddRange(Claim(otto, new(2026, 9, 30), null), letter, failed);
            db.SentMails.Add(new SentMail { At = app.Clock.Now, To = fritz.Email, Subject = "Mahnung", Kind = "dunning-2", RelatedId = failed.Id, Error = "550" });
            await db.SaveChangesAsync();
        });
        Assert.Equal(3, await ReportAsync(app));
        var body = Assert.Single(await MailsAsync(app, ArrearsReportJob.Kind)).Body;
        Assert.Contains("Nicht erreicht", body);
        Assert.Contains("Vorschreibung nicht versendet", body);
        Assert.Contains("- Otto Ohne: 30,00 € für 2026", body);
        Assert.Contains("Erna Brief: 30,00 € offen. Eine Beendigung ist laut Statuten seit 02.12.2026 möglich. Keine E-Mail-Adresse, und für den Erinnerungsbrief", body);
        Assert.Contains("Die letzte E-Mail konnte nicht zugestellt werden.", body);
        Assert.Equal(0, await ReportAsync(app));
    }

    [Fact]
    public async Task Without_a_notice_no_period_runs_for_anybody_and_the_claim_stays_visible()
    {
        await using var app = new OnboardingApp(pg);
        const string K = "kassier";
        var (anna, otto) = (OnboardingApp.Member(11, "Anna", "Musterfrau", "anna@example.org"), OnboardingApp.Member(12, "Otto", "Ohne", ""));
        var claims = new[] { Claim(anna, new(2026, 3, 31), null), Claim(otto, new(2026, 3, 31), null) };
        await app.InScopeAsync(async (_, db) =>
        {
            await Officers.AddAsync(db, ("petra", "Präsident"));
            db.Members.AddRange(anna, otto);
            db.FeeClaims.AddRange(claims);
            await db.SaveChangesAsync();
        });

        // Eight months after the due date: no reminder, no suggestion, no agenda item, but a point for the Kassier and the Präsidium.
        Assert.Equal(0, await app.InScopeAsync(async (sp, _) => (await sp.GetRequiredService<FeeNotifier>().DailyAsync()).Sent));
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/fees/termination-suggestions", K)).EnumerateArray());
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/meetings/arrears-suggestions", P)).EnumerateArray());
        var unsent = Assert.Single((await app.JsonAsync(HttpMethod.Get, "/api/fees/unsent-notices", K)).EnumerateArray());
        Assert.Equal((2026, 1, 1, 60m), (unsent.GetProperty("year").GetInt32(), unsent.GetProperty("mails").GetInt32(), unsent.GetProperty("letters").GetInt32(), unsent.GetProperty("outstanding").GetDecimal()));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/fees/unsent-notices", "mitglied")).StatusCode);
        async Task<List<(string?, bool, string?)>> AttentionAsync() => (await app.JsonAsync(HttpMethod.Get, "/api/members/endings/attention", P)).GetProperty("arrears").EnumerateArray()
            .Select(a => (a.GetProperty("name").GetString(), a.GetProperty("notSent").GetBoolean(), a.GetProperty("endingFrom").GetString())).ToList();
        Assert.Equal([("Anna Musterfrau", true, null), ("Otto Ohne", true, null)], await AttentionAsync());

        Assert.Equal(2, await ReportAsync(app));
        Assert.Equal(0, await ReportAsync(app));
        var mail = Assert.Single(await MailsAsync(app, ArrearsReportJob.Kind));
        Assert.Equal("Vorschreibungen nicht versendet", mail.Subject);
        Assert.Contains("- Anna Musterfrau: 30,00 € für 2026", mail.Body);
        Assert.Contains("/beitraege?jahr=2026", mail.Body);
        Assert.DoesNotContain("Tagesordnung", mail.Body);

        // Sent today: the periods run from today, not from the due date in March.
        Assert.Equal(1, (await app.JsonAsync(HttpMethod.Post, "/api/fees/runs/2026/notify", K)).GetProperty("sent").GetInt32());
        Assert.Equal([("Otto Ohne", true, null)], await AttentionAsync());
        Assert.Equal(0, await app.InScopeAsync(async (sp, _) => (await sp.GetRequiredService<FeeNotifier>().DailyAsync()).Sent));
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/fees/termination-suggestions", K)).EnumerateArray());
        await app.InScopeAsync(async (_, db) =>
        {
            var c = await db.FeeClaims.SingleAsync(x => x.MemberId == anna.Id);
            Assert.Equal((Today, null), (c.NotifiedOn!.Value, c.UnreachedReportedAt));
            Assert.Equal(new DateOnly(2027, 2, 13), Dunning.EndingFrom(c, new ClubOptions()));
        });
    }

    [Fact]
    public async Task Reminder_letters_count_from_the_recorded_day()
    {
        await using var app = new OnboardingApp(pg);
        var (otto, early) = (OnboardingApp.Member(11, "Otto", "Ohne", ""), OnboardingApp.Member(12, "Erna", "Unvermerkt", ""));
        // Notice delivered on 20 October, after the due date: the first reminder is due on 20 November.
        var claim = Claim(otto, new(2026, 10, 1), new(2026, 10, 20));
        claim.NotifiedByLetter = true;
        await app.InScopeAsync(async (_, db) =>
        {
            db.Members.AddRange(otto, early);
            db.FeeClaims.AddRange(claim, Claim(early, new(2026, 10, 1), null));
            await db.SaveChangesAsync();
            app.Clock.Now = new(2026, 11, 25, 9, 0, 0, TimeSpan.Zero);
        });
        await app.InScopeAsync(async (sp, _) => Assert.Equal(0, (await sp.GetRequiredService<FeeNotifier>().DailyAsync()).Sent));

        const string K = "kassier";
        var letter = Assert.Single((await app.JsonAsync(HttpMethod.Get, "/api/fees/reminder-letters", K)).EnumerateArray());
        Assert.Equal(("Otto Ohne", 1, "2026-11-20"), (letter.GetProperty("name").GetString(), letter.GetProperty("level").GetInt32(), letter.GetProperty("dueSince").GetString()));
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(await (await app.SendAsync(HttpMethod.Get, "/api/fees/reminder-letters.pdf", K)).Content.ReadAsByteArrayAsync()))
            Assert.Contains("Zahlungserinnerung", string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)));

        Task<HttpResponseMessage> Deliver(string date, int level = 1) => app.SendAsync(HttpMethod.Post, "/api/fees/reminder-letters/delivered", K, new { date, letters = new[] { new { claimId = claim.Id, level } } });
        Assert.Contains("Zukunft", await OnboardingApp.ErrorAsync(await Deliver("2026-11-26")));
        Assert.Contains("noch nicht fällig", await OnboardingApp.ErrorAsync(await Deliver("2026-11-19")));
        Assert.Contains("noch nicht fällig", await OnboardingApp.ErrorAsync(await Deliver("2026-11-25", 2)));
        (await Deliver("2026-11-24")).EnsureSuccessStatusCode();
        Assert.Contains("nicht mehr fällig", await OnboardingApp.ErrorAsync(await Deliver("2026-11-24")));

        // Planned for 4 December, but never less than two weeks after the real delivery.
        foreach (var (day, count) in new[] { (7, 0), (8, 1) })
        {
            app.Clock.Now = new(2026, 12, day, 9, 0, 0, TimeSpan.Zero);
            Assert.Equal(count, (await app.JsonAsync(HttpMethod.Get, "/api/fees/reminder-letters", K)).GetArrayLength());
        }
        await app.InScopeAsync(async (_, db) =>
        {
            var r = await db.FeeReminders.SingleAsync();
            Assert.Equal((1, new DateOnly(2026, 11, 24), true), (r.Level, r.SentOn, r.ByLetter));
            Assert.True(await db.AuditEntries.AnyAsync(a => a.Entity == nameof(FeeReminder)));
        });
    }
}
