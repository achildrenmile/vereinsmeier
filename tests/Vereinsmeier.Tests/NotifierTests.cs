using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class FeeNoticePdfTests
{
    [Fact]
    public void Renders_a_pdf_with_embedded_fonts()
    {
        var club = new ClubOptions { Name = "Musterverein", Iban = "AT611904300234573201" };
        var m = new Member { FirstName = "Anna", LastName = "Musterfrau", Street = "Hauptplatz 1", PostalCode = "9800", City = "Spittal" };
        var c = new FeeClaim { Year = 2027, Amount = 30m, DueDate = new DateOnly(2026, 12, 11), Reference = "MV-2027-0001" };
        var pdf = FeeNoticePdf.Render(club, m, c, new DateOnly(2026, 12, 7), null);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        if (Environment.GetEnvironmentVariable("VM_DEBUG_PDF") is { } path) File.WriteAllBytes(path, pdf);
        Assert.True(pdf.Length > 10_000);
        // The QR code must be embedded as an image, not as MigraDoc's "invalid image" placeholder.
        var text = System.Text.Encoding.Latin1.GetString(pdf);
        Assert.Matches(@"/Subtype\s*/Image", text);
        Assert.DoesNotContain("no valid type", text);
        var reminder = FeeNoticePdf.Render(club, m, c, new DateOnly(2026, 12, 25), club.DunningLevels[0]);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(reminder, 0, 4));
    }

    [Fact]
    public void Iban_is_grouped() => Assert.Equal("AT61 1904 3002 3457 3201", FeeNoticePdf.FormatIban("AT611904300234573201"));
}

[Trait("Category", "Integration")]
public class NotifierTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Notices_once_then_reminders_by_level_and_loan_reminders_weekly()
    {
        var club = new ClubOptions { Name = "Musterverein", Iban = "AT611904300234573201" };
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var connection = pg.NewDatabase("n");
        var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(connection).UseSnakeCaseNamingConvention()
            .AddInterceptors(new AuditInterceptor(new SystemActor(), clock)).Options);
        var anna = new Member { Number = 1, FirstName = "Anna", LastName = "M", Email = "anna@example.org", Status = MemberStatus.Active };
        var noMail = new Member { Number = 2, FirstName = "Otto", LastName = "N", Email = "", Status = MemberStatus.Active };
        db.Members.AddRange(anna, noMail);
        db.FeeClaims.AddRange(
            new FeeClaim { MemberId = anna.Id, Year = 2027, Amount = 30m, DueDate = new DateOnly(2026, 12, 11), Reference = "MV-2027-0001", Category = "single" },
            new FeeClaim { MemberId = noMail.Id, Year = 2027, Amount = 30m, DueDate = new DateOnly(2026, 12, 11), Reference = "MV-2027-0002", Category = "single" });
        var item = new InventoryItem { Number = 1, Name = "Funkgerät" };
        db.InventoryItems.Add(item);
        db.Loans.Add(new Loan { ItemId = item.Id, MemberId = anna.Id, LentOn = new DateOnly(2026, 11, 1), DueOn = new DateOnly(2026, 11, 30) });
        await db.SaveChangesAsync();

        var mail = new FakeMail();
        var n = new FeeNotifier(db, mail, Options.Create(club), clock, NullLogger<FeeNotifier>.Instance);

        var r = await n.SendNoticesAsync(2027);
        Assert.Equal((1, 0, 1), (r.Sent, r.Failed, r.WithoutEmail));
        Assert.Equal(0, (await n.SendNoticesAsync(2027)).Sent);
        Assert.StartsWith("Mitgliedsbeitrag 2027", mail.Sent[0].Subject);
        Assert.Contains("MV-2027-0001", mail.Sent[0].Body);

        mail.Sent.Clear();
        clock.Now = new DateTimeOffset(2027, 1, 11, 9, 0, 0, TimeSpan.Zero);
        await n.DailyAsync();
        Assert.Contains(mail.Sent, m => m.Subject.StartsWith("Zahlungserinnerung"));
        Assert.Contains(mail.Sent, m => m.Subject.StartsWith("Rückgabe: Funkgerät"));
        Assert.Equal(2, mail.Sent.Count);

        mail.Sent.Clear();
        clock.Now = clock.Now.AddDays(1);
        await n.DailyAsync();
        Assert.Empty(mail.Sent); // same level, loan reminded yesterday

        clock.Now = new DateTimeOffset(2027, 1, 25, 9, 0, 0, TimeSpan.Zero);
        await n.DailyAsync();
        Assert.Contains(mail.Sent, m => m.Subject.StartsWith("Mahnung"));
        Assert.True(await db.SentMails.CountAsync() >= 5);
        Assert.Equal([(1, new DateOnly(2027, 1, 11), false), (2, new DateOnly(2027, 1, 25), false)],
            (await db.FeeReminders.OrderBy(x => x.Level).ToListAsync()).Select(x => (x.Level, x.SentOn, x.ByLetter)));
    }
}
