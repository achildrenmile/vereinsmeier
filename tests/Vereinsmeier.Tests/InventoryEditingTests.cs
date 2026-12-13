using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

/// <summary>UC-I-01 to UC-I-03: change items, show overdue loans and due checks, remind once.</summary>
[Trait("Category", "Integration")]
public class InventoryEditingTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static Task<(Member Anna, Member Left, InventoryItem Item)> SeedAsync(OnboardingApp app, DateOnly? check = null) => app.InScopeAsync(async (_, db) =>
    {
        var anna = OnboardingApp.Member(2, "Anna", "Musterfrau", "anna@example.org");
        var left = OnboardingApp.Member(3, "Bert", "Beispiel", "bert@example.org", MemberStatus.Left);
        var item = new InventoryItem { Number = 1, Name = "Leiter", ResponsibleMemberId = anna.Id, NextCheckDue = check };
        db.Members.AddRange(anna, left);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        return (anna, left, item);
    });

    private static Dictionary<string, object?> Body(Guid? responsible, params (string Key, object? Value)[] changes)
    {
        var body = new Dictionary<string, object?> { ["name"] = "Leiter", ["condition"] = "Good", ["responsibleMemberId"] = responsible };
        foreach (var (key, value) in changes) body[key] = value;
        return body;
    }

    private static Task<HttpResponseMessage> PutAsync(OnboardingApp app, Guid id, object body, string roles = "praesident") => app.SendAsync(HttpMethod.Put, $"/api/inventory/{id}", roles, body);

    [Fact]
    public async Task All_values_can_be_changed_and_are_checked()
    {
        await using var app = new OnboardingApp(pg);
        var (anna, left, item) = await SeedAsync(app);
        (await PutAsync(app, item.Id, Body(anna.Id, ("category", " Werkzeug "), ("purchaseDate", "2024-03-01"), ("notes", "Füße erneuert"), ("value", 120.5m), ("condition", "Retired")))).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (_, db) =>
        {
            var i = await db.InventoryItems.SingleAsync();
            Assert.Equal(("Werkzeug", new DateOnly(2024, 3, 1), "Füße erneuert", 120.5m, ItemCondition.Retired), (i.Category, i.PurchaseDate!.Value, i.Notes, i.Value!.Value, i.Condition));
            Assert.Contains(await db.AuditEntries.ToListAsync(), a => a.EntityId == item.Id && a.Action == "Modified");
        });
        Assert.Contains("Bezeichnung fehlt", await OnboardingApp.ErrorAsync(await PutAsync(app, item.Id, Body(null, ("name", " ")))));
        Assert.Contains("negativ", await OnboardingApp.ErrorAsync(await PutAsync(app, item.Id, Body(null, ("value", -1)))));
        Assert.Contains("Zukunft", await OnboardingApp.ErrorAsync(await PutAsync(app, item.Id, Body(null, ("purchaseDate", "2026-12-13")))));
        Assert.Contains("aktives Mitglied", await OnboardingApp.ErrorAsync(await PutAsync(app, item.Id, Body(left.Id))));
        Assert.Contains("aktives Mitglied", await OnboardingApp.ErrorAsync(await app.SendAsync(HttpMethod.Post, "/api/inventory", "praesident", Body(left.Id))));

        // Somebody who left later stays until a person changes it.
        await app.InScopeAsync(async (_, db) => { (await db.Members.SingleAsync(m => m.Id == anna.Id)).Status = MemberStatus.Left; await db.SaveChangesAsync(); });
        (await PutAsync(app, item.Id, Body(anna.Id, ("notes", "neu")))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task An_item_on_loan_cannot_be_retired_and_an_overdue_loan_is_listed_by_name()
    {
        await using var app = new OnboardingApp(pg);
        var (anna, _, item) = await SeedAsync(app);
        await app.InScopeAsync((_, db) =>
        {
            db.Loans.Add(new Loan { ItemId = item.Id, MemberId = anna.Id, LentOn = new(2026, 11, 1), DueOn = new(2026, 12, 11) });
            return db.SaveChangesAsync();
        });
        Assert.Contains("noch verliehen", await OnboardingApp.ErrorAsync(await PutAsync(app, item.Id, Body(anna.Id, ("condition", "Retired")))));
        var loan = Assert.Single((await app.JsonAsync(HttpMethod.Get, "/api/inventory/attention", "praesident")).GetProperty("overdueLoans").EnumerateArray());
        Assert.Equal(("Anna Musterfrau", "INV-0001"), (loan.GetProperty("member").GetString(), loan.GetProperty("label").GetString()));
    }

    [Fact]
    public async Task The_responsible_person_is_reminded_once_per_due_date()
    {
        await using var app = new OnboardingApp(pg);
        var (anna, _, item) = await SeedAsync(app, new(2026, 12, 13));
        Task<int> Run() => app.InScopeAsync((sp, _) => sp.GetServices<IDailyMemberJob>().OfType<InventoryCheckReminderJob>().Single().RunAsync());

        Assert.Equal(0, await Run());
        Assert.False(Assert.Single((await app.JsonAsync(HttpMethod.Get, "/api/inventory/attention", "praesident")).GetProperty("checks").EnumerateArray()).GetProperty("overdue").GetBoolean());
        app.Clock.Now = app.Clock.Now.AddDays(1);
        Assert.Equal((1, 0), (await Run(), await Run()));
        var sent = Assert.Single(await app.MailsAsync(InventoryCheckReminderJob.Kind));
        Assert.Equal("anna@example.org", sent.To);
        Assert.Contains("Leiter", sent.Body);

        // A new date is reminded of again; a retired item never.
        (await PutAsync(app, item.Id, Body(anna.Id, ("nextCheckDue", "2026-12-12")))).EnsureSuccessStatusCode();
        Assert.Equal(1, await Run());
        (await PutAsync(app, item.Id, Body(anna.Id, ("nextCheckDue", "2026-12-10"), ("condition", "Retired")))).EnsureSuccessStatusCode();
        Assert.Equal(0, await Run());
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/inventory/attention", "praesident")).GetProperty("checks").EnumerateArray());
    }

    [Theory]
    [InlineData("kassier")]
    [InlineData("mitglied")]
    public async Task Only_the_Praesidium_may_change_items(string role)
    {
        await using var app = new OnboardingApp(pg);
        var (anna, _, item) = await SeedAsync(app);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(app, item.Id, Body(anna.Id), role)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/inventory/attention", role)).StatusCode);
    }

    [Fact]
    public async Task Anonymisation_removes_the_responsible_person()
    {
        await using var app = new OnboardingApp(pg);
        var (anna, _, _) = await SeedAsync(app);
        await app.InScopeAsync(async (sp, db) =>
        {
            var m = await db.Members.SingleAsync(x => x.Id == anna.Id);
            (m.Status, m.ExitDate) = (MemberStatus.Left, new DateOnly(2020, 1, 1));
            await db.SaveChangesAsync();
            await sp.GetRequiredService<RetentionService>().RunAsync();
            Assert.Null((await db.InventoryItems.AsNoTracking().SingleAsync()).ResponsibleMemberId);
        });
    }
}
