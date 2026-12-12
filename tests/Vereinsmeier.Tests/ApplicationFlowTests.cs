using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>All parts together through the HTTP API: application, confirmation, decision, payment, admission, checklist.</summary>
public partial class ApplicationIntakeTests
{
    [Fact]
    public async Task Family_with_course_from_application_to_membership()
    {
        await using var app = new App(pg, ("Club:Iban", "AT611904300234573201"), ("Club:Course:Name", "Testkurs"), ("Club:Course:Fee", "120"));
        await app.AddPraesidiumAsync();
        await app.DbAsync(db =>
        {
            db.CashAccounts.Add(new CashAccount { Name = "Bank", Kind = AccountKind.Bank, IsMainBank = true, OpeningDate = new(2026, 1, 1) });
            return db.SaveChangesAsync();
        });

        var form = ApplicationForms.Adult() with
        {
            FeeCategory = "family", Course = true,
            Household = [new("Tom", "Probemann", new(2015, 7, 8), null, null, null), new("Eva", "Probemann", new(1985, 2, 1), null, null, null)],
        };
        Assert.Equal(HttpStatusCode.Created, (await app.SubmitAsync(form)).StatusCode);
        var email = (await app.SingleAsync()).Email;
        await JsonAsync(await app.ConfirmAsync(await app.TokenAsync(email)));
        var id = (await app.SingleAsync()).Id;
        var url = $"/api/membership-applications/{id}";

        var preview = await JsonAsync(await app.AsAsync("praesident", HttpMethod.Post, url + "/acceptance-preview", new { memberType = "Supporting", courseFee = 120m }));
        Assert.Equal(160m, preview.GetProperty("total").GetDecimal());
        Assert.Equal(2027, preview.GetProperty("feeYear").GetInt32());
        var accept = await app.AsAsync("praesident", HttpMethod.Post, url + "/accept", new
        {
            memberType = "Supporting", courseFee = 120m,
            subject = preview.GetProperty("subject").GetString(), body = preview.GetProperty("body").GetString(),
        });
        Assert.True(accept.IsSuccessStatusCode, await accept.Content.ReadAsStringAsync());
        Assert.Equal(3, await app.DbAsync(db => db.Members.CountAsync()));

        var reference = (await app.SingleAsync()).Reference!;
        await using (var scope = app.Factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<FeeService>().ImportAsync(
                [new() { ExternalId = "T-1", BookingDate = new(2026, 12, 12), Amount = 160m, CounterpartyName = "Probemann", RemittanceInfo = reference }]);
        Assert.Equal(3, await app.DbAsync(db => db.Members.CountAsync()));

        var item = (await JsonAsync(await app.AsAsync("vizepraesident", HttpMethod.Get, "/api/membership-applications"))).EnumerateArray().Single();
        Assert.Equal(1, item.GetProperty("suggestedPayments").GetInt32());
        var suggestion = (await JsonAsync(await app.AsAsync("vizepraesident", HttpMethod.Get, url + "/payment-suggestions"))).EnumerateArray().Single();
        Assert.Equal(0m, suggestion.GetProperty("difference").GetDecimal());
        var confirm = await app.AsAsync("vizepraesident", HttpMethod.Post, url + "/confirm-payment", new
        {
            transactionId = suggestion.GetProperty("transactionId").GetGuid(), kind = "Bank", paidOn = "2026-12-12", membershipFee = 40m, courseFee = 120m,
        });
        Assert.True(confirm.IsSuccessStatusCode, await confirm.Content.ReadAsStringAsync());

        var (members, claims, entries, broken) = await app.DbAsync(async db => (
            await db.Members.Where(m => m.Number > 3).OrderBy(m => m.Number).ToListAsync(),
            await db.FeeClaims.ToListAsync(), await db.CashEntries.ToListAsync(), await AuditChain.FirstBrokenAsync(db)));
        Assert.Equal(3, members.Count);
        Assert.All(members, m => Assert.Equal((MemberStatus.Active, new DateOnly(2026, 12, 12)), (m.Status, m.EntryDate!.Value)));
        Assert.Equal(new Guid?[] { null, members[0].Id, members[0].Id }, members.Select(m => m.HouseholdHeadId));
        Assert.Equal((members[0].Id, 2027, 40m, ClaimStatus.Paid), (claims.Single().MemberId, claims.Single().Year, claims.Single().Amount, claims.Single().Status));
        Assert.Equal(40m, entries.Single(e => e.Category == CashCategories.Fees).Amount);
        Assert.Equal(120m, entries.Single(e => e.Category == CashCategories.Courses).Amount);
        Assert.Null(broken);

        var run = await JsonAsync(await app.AsAsync("kassier", HttpMethod.Get, "/api/fees/runs/2027/preview?dueDate=2027-01-31"));
        Assert.DoesNotContain(run.EnumerateArray(), l => members.Any(m => m.Id == l.GetProperty("memberId").GetGuid()));

        var onboarding = await JsonAsync(await app.AsAsync("praesident", HttpMethod.Get, "/api/onboarding"));
        var head = onboarding.EnumerateArray().Single(o => o.GetProperty("memberId").GetGuid() == members[0].Id);
        Assert.Equal(["CourseTelegram", "CourseWebsite", "TelegramGroup"], head.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("kind").GetString()!).Order());
        Assert.All(head.GetProperty("items").EnumerateArray(), i => Assert.False(i.GetProperty("blocked").GetBoolean()));
        Assert.Equal("Unavailable", head.GetProperty("login").GetString());
        Assert.Contains(await app.MailsAsync(email), m => m.Kind == MemberNotifier.WelcomeKind);

        var audit = await app.DbAsync(db => db.AuditEntries.Where(a => a.EntityId == id).Select(a => a.Changes).ToListAsync());
        Assert.DoesNotContain(audit, c => c.Contains(email) || c.Contains("Probemann"));
    }

    [Fact]
    public async Task Parallel_saves_keep_the_audit_chain_intact()
    {
        await using var app = new App(pg);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(n => Task.Run(async () =>
        {
            await using var scope = app.Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<VereinsDb>();
            for (var i = 0; i < 5; i++)
            {
                db.CashAccounts.Add(new CashAccount { Name = $"Konto {n}-{i}", Kind = AccountKind.Cash, OpeningDate = new(2026, 1, 1) });
                await db.SaveChangesAsync();
            }
        })));
        Assert.Equal(60, await app.DbAsync(db => db.AuditEntries.CountAsync()));
        Assert.Null(await app.DbAsync(db => AuditChain.FirstBrokenAsync(db)));
    }
}
