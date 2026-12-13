using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class ExpenseApprovalRuleTests
{
    [Theory]
    [InlineData(-100, false)] // exactly the limit
    [InlineData(-100.01, true)]
    [InlineData(500, false)]
    public void Only_expenses_above_the_limit_need_approval(double amount, bool needed) => Assert.Equal(needed, ExpenseApprovalRules.AboveLimit((decimal)amount, 100m));

    [Fact]
    public void The_higher_function_of_several_terms_counts()
    {
        Assert.Equal(Roles.Praesident, ExpenseApprovalRules.FunctionOf(new[] { Roles.Kassier, Roles.Vizepraesident, Roles.Praesident }.Contains));
        Assert.Equal(Roles.Vizepraesident, ExpenseApprovalRules.FunctionOf(new[] { Roles.Kassier, Roles.Vizepraesident }.Contains));
        Assert.Null(ExpenseApprovalRules.FunctionOf(new[] { Roles.Kassier }.Contains));
    }

    [Fact]
    public void The_required_functions_are_configurable()
    {
        Assert.Equal([Roles.Praesident, Roles.Vizepraesident], new ExpenseApprovalOptions().Required());
        Assert.Equal([Roles.Vizepraesident, Roles.Vizepraesident], new ExpenseApprovalOptions { RequiredFunctions = [Roles.Vizepraesident, Roles.Vizepraesident] }.Required());
        Assert.Throws<DomainException>(() => new ExpenseApprovalOptions { RequiredFunctions = ["obmann"] }.Required());
        // Each person covers one function only.
        Assert.Equal([Roles.Vizepraesident], ExpenseApprovalRules.Missing([Roles.Vizepraesident, Roles.Vizepraesident], [Roles.Vizepraesident, null]));
    }
}

/// <summary>UC-K-02: the Präsident and one Vizepräsident stand behind every expense above the limit.</summary>
[Trait("Category", "Integration")]
public class ExpenseApprovalTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident,kassier", V = "vizepraesident,kassier", K = "kassier";

    /// <summary>Paula is Präsident, Vera and Viktor are Vizepräsident; Karl and Karla are Kassier.</summary>
    private async Task<OnboardingApp> NewAppAsync()
    {
        var app = new OnboardingApp(pg);
        await app.InScopeAsync((_, db) => Officers.AddAsync(db, ("paula", "Präsident"), ("vera", "Vizepräsident"), ("viktor", "Vizepräsident"), ("karl", "Kassier"), ("karla", "Kassier")));
        return app;
    }

    private static Task<Guid> AccountAsync(OnboardingApp app) => app.InScopeAsync(async (_, db) =>
    {
        var a = new CashAccount { Name = "Girokonto", Kind = AccountKind.Bank, OpeningDate = new(2026, 1, 1), IsMainBank = true };
        db.CashAccounts.Add(a);
        await db.SaveChangesAsync();
        return a.Id;
    });

    private static async Task<Guid> EnterAsync(OnboardingApp app, string roles, string who, decimal amount = -100.01m)
    {
        var account = await app.InScopeAsync((_, db) => db.CashAccounts.Select(a => a.Id).FirstOrDefaultAsync());
        if (account == Guid.Empty) account = await AccountAsync(app);
        var e = await app.JsonAsync(HttpMethod.Post, "/api/cash/entries", roles, new { accountId = account, date = "2026-12-10", amount, category = "Ausrüstung", text = "Antenne" }, who);
        Assert.False(e.TryGetProperty("createdByAccount", out _)); // account ids stay in the API
        return e.GetProperty("id").GetGuid();
    }

    private static Task<HttpResponseMessage> ApproveAsync(OnboardingApp app, Guid id, string roles, string who) =>
        app.SendAsync(HttpMethod.Post, $"/api/cash/entries/{id}/approve", roles, new { }, who);

    private static async Task<string> RefusedAsync(OnboardingApp app, Guid id, string roles, string who) => await OnboardingApp.ErrorAsync(await ApproveAsync(app, id, roles, who));

    private static async Task<JsonElement> InfoAsync(OnboardingApp app, Guid id, string roles, string who) =>
        (await app.JsonAsync(HttpMethod.Get, "/api/cash/approvals?year=2026", roles, sub: who)).GetProperty("items").EnumerateArray().Single(a => a.GetProperty("entryId").GetGuid() == id);

    private static Task<EntryStatus> StatusAsync(OnboardingApp app, Guid id) => app.InScopeAsync(async (_, db) => (await db.CashEntries.SingleAsync(e => e.Id == id)).Status);

    [Fact]
    public async Task Entered_by_a_Vizepraesident_only_the_Praesident_is_missing()
    {
        await using var app = await NewAppAsync();
        var id = await EnterAsync(app, V, "vera");
        Assert.Contains("eigene Buchung", await RefusedAsync(app, id, V, "vera"));
        Assert.Contains("nicht nötig. Es fehlt noch: der Präsident", await RefusedAsync(app, id, V, "viktor"));
        var info = await InfoAsync(app, id, V, "viktor");
        Assert.Equal(("der Präsident", false, "Vizepräsident"), (info.GetProperty("missing").GetString(), info.GetProperty("canApprove").GetBoolean(), info.GetProperty("enteredAs").GetString()));
        Assert.True((await InfoAsync(app, id, P, "paula")).GetProperty("canApprove").GetBoolean());
        Assert.Equal(EntryStatus.Draft, await StatusAsync(app, id));

        (await ApproveAsync(app, id, P, "paula")).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Approved, await StatusAsync(app, id));
        Assert.Contains("bereits freigegeben", await RefusedAsync(app, id, V, "viktor"));
    }

    [Fact]
    public async Task Entered_by_the_Praesident_one_Vizepraesident_approves()
    {
        await using var app = await NewAppAsync();
        var id = await EnterAsync(app, P, "paula");
        Assert.Contains("eigene Buchung", await RefusedAsync(app, id, P, "paula"));
        // A second account of the same member is not a second person.
        await app.InScopeAsync(async (_, db) =>
        {
            (await db.AccountLinks.SingleAsync(l => l.Subject == "paula")).Subject = "paula2";
            await db.SaveChangesAsync();
        });
        Assert.Contains("eigene Buchung", await RefusedAsync(app, id, P, "paula2"));
        (await ApproveAsync(app, id, V, "vera")).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Approved, await StatusAsync(app, id));
    }

    [Fact]
    public async Task An_entry_by_an_account_without_a_link_needs_two_members_so_a_second_account_gains_nothing()
    {
        await using var app = await NewAppAsync();
        var id = await EnterAsync(app, K, "paula-other"); // Paula's second login, not linked to anybody
        await app.InScopeAsync(async (_, db) =>
        {
            var e = await db.CashEntries.SingleAsync();
            Assert.Equal(("paula-other", null, null), (e.CreatedByAccount, e.CreatedByMemberId, e.CreatedByFunction));
        });
        Assert.Contains("nicht mit einem aktiven Mitgliedseintrag verknüpft", await RefusedAsync(app, id, P, "paula-other"));
        (await ApproveAsync(app, id, P, "paula")).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Draft, await StatusAsync(app, id));
        Assert.Contains("bereits freigegeben", await RefusedAsync(app, id, P, "paula"));
        (await ApproveAsync(app, id, V, "vera")).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Approved, await StatusAsync(app, id));
    }

    [Fact]
    public async Task A_renamed_account_is_still_the_creator()
    {
        await using var app = await NewAppAsync();
        var id = await EnterAsync(app, P, "paula");
        await app.InScopeAsync((_, db) => db.CashEntries.ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedBy, "former-name")));
        Assert.Contains("eigene Buchung", await RefusedAsync(app, id, P, "paula"));
        // Without a stored member the account id decides, not the name.
        await app.InScopeAsync((_, db) => db.CashEntries.ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedByMemberId, (Guid?)null)));
        Assert.Contains("eigene Buchung", await RefusedAsync(app, id, P, "paula"));
    }

    /// <summary>A large line that both approved, and then somebody makes it a transfer.</summary>
    private static async Task<Guid> ChangedAsync(OnboardingApp app, string roles, string who)
    {
        var id = await EnterAsync(app, V, "vera");
        (await ApproveAsync(app, id, P, "paula")).EnsureSuccessStatusCode();
        (await app.SendAsync(HttpMethod.Post, $"/api/cash/entries/{id}/categorize", roles, new { category = CashCategories.Transfer }, who)).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Draft, await StatusAsync(app, id));
        return id;
    }

    [Fact]
    public async Task Who_changed_the_category_is_recognised_after_renaming_and_with_a_second_account()
    {
        await using var app = await NewAppAsync();
        var id = await ChangedAsync(app, P, "paula");
        var info = await InfoAsync(app, id, V, "viktor");
        Assert.Equal((true, "Präsident", "ein Vizepräsident"), (info.GetProperty("categoryChanged").GetBoolean(), info.GetProperty("enteredAs").GetString(), info.GetProperty("missing").GetString()));
        await app.InScopeAsync((_, db) => db.CashEntries.ExecuteUpdateAsync(s => s.SetProperty(e => e.CategoryChangedBy, "former-name")));
        Assert.Contains("eigene Änderung der Kategorie", await RefusedAsync(app, id, P, "paula"));
        await app.InScopeAsync(async (_, db) =>
        {
            (await db.AccountLinks.SingleAsync(l => l.Subject == "paula")).Subject = "paula2";
            await db.SaveChangesAsync();
        });
        Assert.Contains("eigene Änderung der Kategorie", await RefusedAsync(app, id, P, "paula2"));
        // Vera entered the expense, but the change is Paula's: Vera is the second person.
        (await ApproveAsync(app, id, V, "vera")).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Approved, await StatusAsync(app, id));
    }

    [Fact]
    public async Task A_category_changed_by_an_account_without_a_link_needs_two_members_again()
    {
        await using var app = await NewAppAsync();
        var id = await ChangedAsync(app, K, "paula-other");
        Assert.Equal("der Präsident und ein Vizepräsident", (await InfoAsync(app, id, P, "paula")).GetProperty("missing").GetString());
        (await ApproveAsync(app, id, P, "paula")).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Draft, await StatusAsync(app, id));
        (await ApproveAsync(app, id, V, "viktor")).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Approved, await StatusAsync(app, id));
    }

    [Fact]
    public async Task Who_changed_the_category_without_a_term_can_add_the_function_later()
    {
        await using var app = await NewAppAsync();
        await app.InScopeAsync((_, db) => db.OfficeTerms.Where(t => t.Function == "Präsident").ExecuteDeleteAsync());
        var id = await EnterAsync(app, V, "vera", -99m);
        await app.InScopeAsync((_, db) => db.CashEntries.ExecuteUpdateAsync(s => s.SetProperty(e => e.Amount, -500m)));
        (await app.SendAsync(HttpMethod.Post, $"/api/cash/entries/{id}/categorize", P, new { category = CashCategories.Transfer }, "paula")).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (_, db) =>
        {
            db.OfficeTerms.Add(Officers.Term((await db.AccountLinks.SingleAsync(l => l.Subject == "paula")).MemberId!.Value, "Präsident"));
            await db.SaveChangesAsync();
        });
        (await app.SendAsync(HttpMethod.Post, $"/api/cash/entries/{id}/state-function", P, new { }, "paula")).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (_, db) =>
        {
            var e = await db.CashEntries.SingleAsync();
            Assert.Equal((Roles.Vizepraesident, Roles.Praesident), (e.CreatedByFunction, e.CategoryChangedByFunction));
        });
        (await ApproveAsync(app, id, V, "vera")).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Approved, await StatusAsync(app, id));
    }

    [Fact]
    public async Task Entered_by_the_Kassier_alone_both_must_approve_and_the_data_of_that_moment_stay()
    {
        await using var app = await NewAppAsync();
        var id = await EnterAsync(app, K, "karl");
        Assert.Equal("der Präsident und ein Vizepräsident", (await InfoAsync(app, id, K, "karl")).GetProperty("missing").GetString());
        Assert.False((await InfoAsync(app, id, K, "karl")).GetProperty("canApprove").GetBoolean());
        foreach (var role in new[] { K, "rechnungspruefer", "mitglied" })
            Assert.Equal(HttpStatusCode.Forbidden, (await ApproveAsync(app, id, role, "karla")).StatusCode);
        foreach (var role in new[] { "rechnungspruefer", "mitglied" })
            Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/cash/approvals", role)).StatusCode);

        (await ApproveAsync(app, id, V, "vera")).EnsureSuccessStatusCode();
        Assert.Contains("bereits freigegeben", await RefusedAsync(app, id, V, "vera"));
        Assert.Contains("bereits freigegeben", await RefusedAsync(app, id, P, "vera")); // another login role changes nothing
        Assert.Contains("nicht nötig", await RefusedAsync(app, id, V, "viktor"));
        Assert.Equal(EntryStatus.Draft, await StatusAsync(app, id));
        app.Clock.Now = app.Clock.Now.AddHours(1);
        (await ApproveAsync(app, id, P, "paula")).EnsureSuccessStatusCode();

        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal([(Roles.Vizepraesident, "vera", 9), (Roles.Praesident, "paula", 10)],
                (await db.ExpenseApprovals.OrderBy(a => a.At).ToListAsync()).Select(a => (a.Function, a.Account, a.At.Hour)));
            Assert.Equal(2, await db.AuditEntries.CountAsync(a => a.Entity == nameof(ExpenseApproval)));
        });
        var csv = await (await app.SendAsync(HttpMethod.Get, "/api/cash/years/2026/export.csv", K)).Content.ReadAsStringAsync();
        Assert.Contains("freigegeben;karl;vera, paula", csv);
    }

    [Fact]
    public async Task Exactly_the_limit_needs_no_approval()
    {
        await using var app = await NewAppAsync();
        Assert.Equal(EntryStatus.Approved, await StatusAsync(app, await EnterAsync(app, K, "karl", -100m)));
    }

    [Fact]
    public async Task Drafts_and_approvals_from_before_the_rule_keep_working()
    {
        await using var app = await NewAppAsync();
        var account = await AccountAsync(app);
        var (draft, approved) = await app.InScopeAsync(async (_, db) =>
        {
            CashEntry Entry(EntryStatus s) => new() { AccountId = account, Date = new(2026, 12, 1), Amount = -500m, Category = "x", Text = "alt", Status = s, CreatedBy = "Paula" };
            var (a, b) = (Entry(EntryStatus.Draft), Entry(EntryStatus.Approved));
            b.ApprovedBy = "vera";
            db.CashEntries.AddRange(a, b);
            await db.SaveChangesAsync();
            return (a.Id, b.Id);
        });
        Assert.Contains("bereits freigegeben", await RefusedAsync(app, approved, P, "paula"));
        Assert.Contains("eigene Buchung", await RefusedAsync(app, draft, P, "paula")); // compared by user name
        Task<HttpResponseMessage> State(string who) => app.SendAsync(HttpMethod.Post, $"/api/cash/entries/{draft}/state-function", P, new { }, who);
        Assert.Contains("nur bei einem eigenen Entwurf", await OnboardingApp.ErrorAsync(await State("vera")));
        Assert.True((await InfoAsync(app, draft, P, "paula")).GetProperty("canState").GetBoolean());
        (await State("paula")).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Draft, await StatusAsync(app, draft)); // adding the function approves nothing
        (await ApproveAsync(app, draft, V, "vera")).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Approved, await StatusAsync(app, draft));
    }

    [Fact]
    public async Task Imported_debits_above_the_limit_are_booked_and_checked_afterwards_by_both()
    {
        await using var app = await NewAppAsync();
        var account = await AccountAsync(app);
        await app.InScopeAsync(async (sp, db) =>
        {
            db.CashEntries.Add(new CashEntry { AccountId = account, Date = new(2026, 11, 1), Amount = -900m, Category = "x", Text = "früher", Status = EntryStatus.Approved, CreatedBy = "bankimport" });
            await db.SaveChangesAsync();
            BankTransaction Line(string id, decimal amount) => new() { ExternalId = id, BookingDate = new(2026, 12, 5), Amount = amount, RemittanceInfo = id };
            await sp.GetRequiredService<FeeService>().ImportAsync([Line("limit", -100m), Line("above", -100.01m), Line("income", 900m)]);
            Assert.Equal(["above"], (await db.CashEntries.Where(e => e.ReviewPending).ToListAsync()).Select(e => e.Text));
            Assert.All(await db.CashEntries.ToListAsync(), e => Assert.Equal(EntryStatus.Approved, e.Status));
        });
        var open = Assert.Single((await app.JsonAsync(HttpMethod.Get, "/api/cash/approvals", K)).GetProperty("items").EnumerateArray());
        Assert.Equal(("Review", "der Präsident und ein Vizepräsident"), (open.GetProperty("state").GetString(), open.GetProperty("missing").GetString()));
        var id = open.GetProperty("entryId").GetGuid();
        Assert.Equal(1, (await app.JsonAsync(HttpMethod.Get, "/api/cash/years/2026/report", K)).GetProperty("toReview").GetInt32());

        (await ApproveAsync(app, id, P, "paula")).EnsureSuccessStatusCode();
        Assert.Contains("bereits freigegeben", await RefusedAsync(app, id, P, "paula"));
        Assert.True(await app.InScopeAsync((_, db) => db.CashEntries.AnyAsync(e => e.ReviewPending)));
        // Closing is possible while a check is open, and the check is possible afterwards.
        await app.InScopeAsync(async (_, db) => { db.FiscalYears.Add(new FiscalYear { Year = 2026, ClosedAt = app.Clock.Now, ClosedBy = "paula" }); await db.SaveChangesAsync(); });
        (await ApproveAsync(app, id, V, "vera")).EnsureSuccessStatusCode();
        Assert.False(await app.InScopeAsync((_, db) => db.CashEntries.AnyAsync(e => e.ReviewPending)));
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/cash/approvals", K)).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task The_login_role_alone_approves_nothing_and_the_page_says_what_is_missing()
    {
        await using var app = await NewAppAsync();
        var id = await EnterAsync(app, K, "karl");
        async Task<string?> NoticeAsync(string who) => (await app.JsonAsync(HttpMethod.Get, "/api/cash/approvals", P, sub: who)).GetProperty("notice").GetString();
        async Task RefusesAsync(string who, string why)
        {
            Assert.Contains(why, await RefusedAsync(app, id, P, who));
            Assert.Contains(why, await NoticeAsync(who));
            Assert.False((await InfoAsync(app, id, P, who)).GetProperty("canApprove").GetBoolean());
        }
        await RefusesAsync("nina", "nicht mit einem aktiven Mitgliedseintrag verknüpft");
        await RefusesAsync("karla", "nur der Präsident und die Vizepräsidenten");
        Assert.Null(await NoticeAsync("paula"));

        await app.InScopeAsync(async (_, db) =>
        {
            var nina = (await Officers.AddAsync(db, ("nina", null)))[0];
            nina.PraesidiumFunction = "Präsident"; // the free text from before there were terms
            (await db.AccountLinks.SingleAsync(l => l.Subject == "nina")).Status = LinkStatus.Pending;
            await db.SaveChangesAsync();
        });
        await RefusesAsync("nina", "noch nicht bestätigt");
        Task TermAsync(string who, DateOnly? start, DateOnly? end) => app.InScopeAsync(async (_, db) =>
        {
            var link = await db.AccountLinks.SingleAsync(l => l.Subject == who);
            link.Status = LinkStatus.Confirmed;
            var term = await db.OfficeTerms.SingleOrDefaultAsync(t => t.MemberId == link.MemberId);
            if (term is null && start is not null) db.OfficeTerms.Add(term = Officers.Term(link.MemberId!.Value, "Präsident"));
            if (term is not null) (term.StartsOn, term.EndedOn) = (start!.Value, end);
            await db.SaveChangesAsync();
        });
        await TermAsync("nina", null, null);
        await RefusesAsync("nina", "keine laufende Funktionsperiode");
        // The term of the day counts: Paula hands over to Nina on 13 December.
        await TermAsync("paula", new(2024, 1, 10), new(2026, 12, 13));
        await TermAsync("nina", new(2026, 12, 13), null);
        await RefusesAsync("nina", "keine laufende Funktionsperiode");
        Assert.Null(await NoticeAsync("paula"));
        app.Clock.Now = app.Clock.Now.AddDays(1);
        await RefusesAsync("paula", "keine laufende Funktionsperiode");
        (await ApproveAsync(app, id, V, "nina")).EnsureSuccessStatusCode();
        (await ApproveAsync(app, id, V, "vera")).EnsureSuccessStatusCode();
        Assert.Equal(EntryStatus.Approved, await StatusAsync(app, id));
    }
}
