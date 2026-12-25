using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Handover;
using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class HandoverRuleTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);

    [Theory]
    [InlineData("Passwort: abc123", true)]
    [InlineData("PIN = 4711", true)]
    [InlineData("das Passwort lautet geheim", true)]
    [InlineData("Wiederherstellungscode: 1234-5678", true)]
    [InlineData("Passwortmanager des Vereins", false)]
    [InlineData("Tresor im Vereinsheim, Schlüssel beim Kassier", false)]
    [InlineData("Pinnwand im Clubraum", false)]
    [InlineData("Passwort geheim123", true)]
    [InlineData("PW: geheim123", true)]
    [InlineData("PIN 4711", true)]
    [InlineData("Kennwort - geheim123", true)]
    [InlineData("Passwörter: geheim123", true)]
    [InlineData("Passwort, geheim123", true)]
    [InlineData("Passwort und PIN: 4711", true)]
    [InlineData("PIN: im Tresor des Vereinsheims", false)]
    [InlineData("Passwort im Passwortmanager", false)]
    [InlineData("PIN und PUK beim Kassier", false)]
    [InlineData("Passwort-Liste im Tresor", false)]
    public void Secrets_are_recognised_as_a_safety_net(string text, bool secret) => Assert.Equal(secret, HandoverRules.LooksLikeSecret(text));

    private static readonly Guid Person = Guid.NewGuid();

    private static OfficeTerm Term(string function, DateOnly starts, DateOnly? ended = null, DateOnly? resigned = null) =>
        new() { MemberId = Person, Function = function, StartsOn = starts, AppointedOn = starts, PlannedEnd = starts.AddYears(5), EndedOn = ended, ResignationReceivedOn = resigned };

    private static HandoverChecklist ListFor(List<OfficeTerm> terms, DateOnly on) =>
        new() { MemberId = Person, OfficeTermId = terms[0].Id, Function = HandoverRules.FunctionsOf(terms), StartedOn = on, Status = HandoverStatus.Closed };

    [Fact]
    public void Functions_that_end_together_share_one_checklist_and_are_not_suggested_again()
    {
        var since = Today.AddMonths(-6);
        DateOnly start = new(2021, 12, 12), yearEnd = new(2026, 12, 31);
        // Ended already, resigned, and two that end on the same day in the future.
        foreach (var (a, b) in new[]
        {
            (Term("Kassier", start, Today.AddDays(-3)), Term("Schriftführer", start, Today)),
            (Term("Kassier", start, Today), Term("Schriftführer", start, resigned: Today.AddDays(-1))),
            (Term("Kassier", start, yearEnd), Term("Schriftführer", start, yearEnd)),
        })
        {
            var ending = HandoverRules.EndingTerms([b, a], [], since);
            var together = HandoverRules.Together(ending[0], ending, Today);
            Assert.Equal([a, b], together);
            var list = ListFor(together, Today);
            Assert.Equal("Kassier, Schriftführer", list.Function);
            Assert.Empty(HandoverRules.EndingTerms([a, b], [list], since));
        }
    }

    [Fact]
    public void A_function_that_ends_later_gets_its_own_checklist()
    {
        var since = Today.AddMonths(-6);
        var (cashier, clerk) = (Term("Kassier", new(2021, 12, 12), Today), Term("Schriftführer", new(2021, 12, 12), new(2027, 3, 1)));
        var ending = HandoverRules.EndingTerms([cashier, clerk], [], since);
        Assert.Equal([cashier], HandoverRules.Together(ending[0], ending, Today));
        Assert.Equal([clerk], HandoverRules.EndingTerms([cashier, clerk], [ListFor([cashier], Today)], since));

        // Held again after a gap and ended again: the old checklist of both functions does not cover it.
        clerk.EndedOn = Today;
        var again = Term("Schriftführer", Today.AddDays(10), new(2027, 5, 1));
        Assert.Equal([again], HandoverRules.EndingTerms([cashier, clerk, again], [ListFor([cashier, clerk], Today)], since));
        // A running function is never pulled in.
        var running = Term("Präsident", new(2024, 1, 1));
        Assert.Equal([running], HandoverRules.Together(running, [cashier, clerk], Today));
    }

    [Fact]
    public void Advisory_lock_numbers_of_the_code_are_unique()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Vereinsmeier.Api"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var found = new List<(string Number, string Use)>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"(\b\w*Lock\w*|\bKey)\s*=\s*(0x[0-9A-Fa-f_]+|\d+)\s*;|advisory(?:_xact)?_lock(?:_shared)?\((\d+)\)"))
                found.Add(m.Groups[1].Success ? (m.Groups[2].Value.Replace("_", "").ToLowerInvariant(), $"{Path.GetFileName(file)} {m.Groups[1].Value}") : (m.Groups[3].Value, Path.GetFileName(file)));
        }
        Assert.Contains(found, f => f.Use == "HandoverService.cs LockKey");
        var twice = found.GroupBy(f => f.Number).Where(g => g.Select(x => x.Use).Distinct().Count() > 1).Select(g => g.Key + " in " + string.Join(", ", g.Select(x => x.Use).Distinct())).ToList();
        Assert.True(twice.Count == 0, "Advisory lock numbers used more than once: " + string.Join("; ", twice));
    }

    [Fact]
    public void One_holder_or_none_is_a_single_holder()
    {
        Assert.True(HandoverRules.SingleHolder(new() { HolderIds = [] }));
        Assert.True(HandoverRules.SingleHolder(new() { HolderIds = [Guid.NewGuid()] }));
        var same = Guid.NewGuid();
        Assert.True(HandoverRules.SingleHolder(new() { HolderIds = [same, same] }));
        Assert.False(HandoverRules.SingleHolder(new() { HolderIds = [Guid.NewGuid(), Guid.NewGuid()] }));
    }

    [Fact]
    public void Reminders_are_weekly_after_the_real_end_and_only_while_items_are_open()
    {
        var c = new HandoverChecklist { Status = HandoverStatus.Open, Reason = HandoverReason.FunctionEnded, StartedOn = new(2026, 12, 1) };
        Assert.False(HandoverRules.ReminderDue(c, new DateOnly(2026, 12, 13), 2, Today, 7));
        Assert.True(HandoverRules.ReminderDue(c, Today, 2, Today, 7));
        Assert.False(HandoverRules.ReminderDue(c, Today, 0, Today, 7));
        c.LastReminderOn = Today;
        Assert.False(HandoverRules.ReminderDue(c, Today, 2, Today.AddDays(6), 7));
        Assert.True(HandoverRules.ReminderDue(c, Today, 2, Today.AddDays(7), 7));
        // After a long pause one reminder is due, not one per week.
        Assert.True(HandoverRules.ReminderDue(c, Today, 2, Today.AddDays(40), 7));
        c.Status = HandoverStatus.Closed;
        Assert.False(HandoverRules.ReminderDue(c, Today, 2, Today.AddDays(40), 7));
        // Without a known end nothing is reminded, except for a list started by hand: its start is the end.
        Assert.False(HandoverRules.ReminderDue(new() { Reason = HandoverReason.ResignationDeclared }, HandoverRules.EffectiveEnd(new() { Reason = HandoverReason.ResignationDeclared }, null), 1, Today, 7));
        Assert.Equal(new DateOnly(2026, 12, 1), HandoverRules.EffectiveEnd(new HandoverChecklist { Reason = HandoverReason.Manual, StartedOn = new(2026, 12, 1) }, null));
    }

    [Fact]
    public void Closed_checklists_are_deleted_after_the_configured_months()
    {
        var c = new HandoverChecklist { Status = HandoverStatus.Closed, ClosedOn = new(2023, 12, 12) };
        Assert.Equal(new DateOnly(2026, 12, 12), HandoverRetentionJob.DeleteOn(c, new()));
        Assert.Equal(new DateOnly(2028, 12, 12), HandoverRetentionJob.DeleteOn(c, new() { RetentionMonths = 60 }));
        Assert.Equal(36, new HandoverOptions().RetentionMonths);
    }

    [Fact]
    public void Settings_are_validated()
    {
        Assert.Empty(HandoverOptions.Validate(new()));
        Assert.NotEmpty(HandoverOptions.Validate(new() { RetentionMonths = 0 }));
        Assert.NotEmpty(HandoverOptions.Validate(new() { ReminderDays = 100 }));
        Assert.NotEmpty(HandoverOptions.Validate(new() { StandardItems = [new() { Text = " " }] }));
        Assert.NotEmpty(HandoverOptions.Validate(new() { StandardItems = [new() { Text = "PIN: 1234" }] }));
    }

    [Fact]
    public void Record_lists_items_successor_and_notes_and_says_it_holds_no_secrets()
    {
        var item = new ItemDto(Guid.NewGuid(), "Entry", "Konto: Girokonto", "Bei der Bank ändern", new(Guid.NewGuid(), "Bert Musterfrau", true), "Done", new(2026, 12, 12), "paula", null, false, false);
        var noted = new ItemDto(Guid.NewGuid(), "Manual", "Schlüssel Lager", null, null, "Noted", null, null, "Schlüssel ist verloren", false, false);
        var c = new ChecklistDto(Guid.NewGuid(), Guid.NewGuid(), "Anna Musterfrau", "FunctionEnded", "Kassier", new(2026, 12, 12), true, new(2026, 12, 1), "paula", "Closed", new(2026, 12, 13), "Paula Beispiel", 1, 1, 0, [item, noted]);
        var text = HandoverRecordPdf.PlainText(new ClubOptions(), c, Today);
        Assert.Contains("Anna Musterfrau", text);
        Assert.Contains("Funktion beendet (Kassier)", text);
        Assert.Contains("Bert Musterfrau", text);
        Assert.Contains("übergeben am 12.12.2026", text);
        Assert.Contains("Schlüssel ist verloren", text);
        Assert.Contains("Abgeschlossen am 13.12.2026 von Paula Beispiel", text);
        Assert.Contains("Passwörter, PINs und Wiederherstellungscodes stehen nicht", text);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(HandoverRecordPdf.Render(new ClubOptions(), c, Today)[..4]));
    }
}

[Trait("Category", "Integration")]
public class HandoverApiTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post, Put = HttpMethod.Put, Delete = HttpMethod.Delete;

    private static async Task<Member> MemberAsync(OnboardingApp app, int number, string first, string? function = null, string? sub = null, MemberStatus status = MemberStatus.Active, DateOnly? exit = null)
    {
        var m = OnboardingApp.Member(number, first, "Musterfrau", first.ToLowerInvariant() + "@example.org", status);
        (m.Type, m.PraesidiumFunction, m.ExitDate) = (MemberType.Ordinary, function, exit);
        await app.InScopeAsync((_, db) =>
        {
            db.Members.Add(m);
            if (sub is not null)
                db.AccountLinks.Add(new AccountLink { Subject = sub, Username = sub, Email = m.Email, MemberId = m.Id, Status = LinkStatus.Confirmed, RequestedAt = app.Clock.Now });
            return db.SaveChangesAsync();
        });
        return m;
    }

    /// <summary>Paula and Dora form the Präsidium and can close lists; Anna is the Kassier whose term ended today.</summary>
    private sealed record Club(Member Paula, Member Dora, Member Anna, Member Bert, Guid Term);

    private static async Task<Club> ClubAsync(OnboardingApp app, DateOnly? termEnded = null)
    {
        var paula = await MemberAsync(app, 1, "Paula", "Präsident", "paula");
        var dora = await MemberAsync(app, 2, "Dora", "Vizepräsident", "dora");
        var anna = await MemberAsync(app, 3, "Anna", null, "anna");
        var bert = await MemberAsync(app, 4, "Bert", null, "bert");
        var term = await app.InScopeAsync(async (_, db) =>
        {
            var t = new OfficeTerm
            {
                MemberId = anna.Id, Function = "Kassier", RecordedLater = true, AppointedOn = new(2021, 1, 10), StartsOn = new(2021, 1, 10), PlannedEnd = new(2026, 1, 10),
                EndedOn = termEnded ?? new DateOnly(2026, 12, 12), EndReason = OfficeEndReason.EndOfTerm, RecordedAt = app.Clock.Now, RoleGrantedAt = app.Clock.Now.AddDays(-400),
            };
            db.OfficeTerms.Add(t);
            await db.SaveChangesAsync();
            return t.Id;
        });
        return new(paula, dora, anna, bert, term);
    }

    private static async Task<Guid> EntryAsync(OnboardingApp app, string name, EntrustedKind kind, Member[] holders, Member? deputy = null, string keptAt = "Passwortmanager des Vereins") =>
        (await app.JsonAsync(Post, "/api/handover/entries", P, new { kind, name, holderIds = holders.Select(h => h.Id), deputyId = deputy?.Id, keptAt })).GetProperty("id").GetGuid();

    private static Task<JsonElement> StartAsync(OnboardingApp app, Club c) =>
        app.JsonAsync(Post, "/api/handover/checklists", P, new { memberId = c.Anna.Id, officeTermId = c.Term }, "paula");

    private static JsonElement Item(JsonElement checklist, string titlePart) =>
        checklist.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("title").GetString()!.Contains(titlePart));

    private static async Task<string> ErrorAsync(OnboardingApp app, HttpMethod method, string url, object? body = null, string? sub = "paula") =>
        await OnboardingApp.ErrorAsync(await app.SendAsync(method, url, P, body, sub));

    private static async Task<JsonElement> ChecklistAsync(OnboardingApp app, Guid id) => await app.JsonAsync(Get, $"/api/handover/checklists/{id}", P);

    [Fact]
    public async Task Entries_have_no_field_for_secrets_and_refuse_what_looks_like_one()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        var body = new { kind = EntrustedKind.Account, name = "Konto beim Hoster", holderIds = new[] { c.Paula.Id }, keptAt = "Passwort: geheim123" };
        Assert.Contains("Passwörter", await ErrorAsync(app, Post, "/api/handover/entries", body));
        Assert.Contains("Passwörter", await ErrorAsync(app, Post, "/api/handover/entries", body with { keptAt = "Passwortmanager des Vereins", name = "PIN: 4711" }));
        Assert.Contains("wo der Zugang verwahrt", await ErrorAsync(app, Post, "/api/handover/entries", body with { keptAt = " " }));
        Assert.Contains("Mindestens ein Halter", await ErrorAsync(app, Post, "/api/handover/entries", new { kind = EntrustedKind.Key, name = "Schlüssel", holderIds = Array.Empty<Guid>(), keptAt = "Schrank" }));
        Assert.Contains("schon Halter", await ErrorAsync(app, Post, "/api/handover/entries", new { kind = EntrustedKind.Key, name = "Schlüssel", holderIds = new[] { c.Paula.Id }, deputyId = c.Paula.Id, keptAt = "Schrank" }));
        Assert.Contains("Mitglieder", await ErrorAsync(app, Post, "/api/handover/entries", new { kind = EntrustedKind.Key, name = "Schlüssel", holderIds = new[] { Guid.NewGuid() }, keptAt = "Schrank" }));

        var id = await EntryAsync(app, "Konto beim Hoster", EntrustedKind.Account, [c.Paula]);
        var entry = (await app.JsonAsync(Get, "/api/handover/entries", P)).EnumerateArray().Single();
        Assert.Equal(id, entry.GetProperty("id").GetGuid());
        // The record has no property that could take a secret.
        Assert.DoesNotContain(entry.EnumerateObject(), p => System.Text.RegularExpressions.Regex.IsMatch(p.Name, "pass|pin|puk|code|secret|token", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        Assert.Equal(["id", "kind", "kindLabel", "name", "holders", "deputy", "keptAt", "important", "singleHolder", "holderGone", "warning", "updatedAt", "updatedBy"], entry.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Open_tasks_are_on_the_checklist_and_count_as_done_when_closed_or_given_to_somebody_else()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        Task<JsonElement> TaskAsync(Guid responsible, string title) => app.JsonAsync(Post, "/api/tasks", P, new { title, dueOn = "2027-03-31", responsibleId = responsible }, "paula");
        var (grant, flyer) = (await TaskAsync(c.Anna.Id, "Förderung abrechnen"), await TaskAsync(c.Anna.Id, "Flugblatt mit Bert Musterfrau"));
        await TaskAsync(c.Bert.Id, "Zelt holen");
        Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();

        var list = await StartAsync(app, c);
        var id = Id(list);
        Assert.DoesNotContain(list.GetProperty("items").EnumerateArray(), i => i.GetProperty("title").GetString()!.Contains("Zelt"));
        Assert.Equal(("Task", "Open", false), (Item(list, "Förderung").GetProperty("kind").GetString(), Item(list, "Förderung").GetProperty("state").GetString(), Item(list, "Förderung").GetProperty("canTick").GetBoolean()));
        Assert.Contains("bei den Aufgaben", await ErrorAsync(app, Post, $"/api/handover/checklists/{id}/items/{Id(Item(list, "Förderung"))}/tick", new { }));
        foreach (var i in list.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("kind").GetString() != "Task"))
            await app.JsonAsync(Put, $"/api/handover/checklists/{id}/items/{Id(i)}", P, new { note = "entfällt" });
        Assert.Contains("Förderung", await ErrorAsync(app, Post, $"/api/handover/checklists/{id}/close"));

        // The export of Anna names nobody else.
        var export = await app.JsonAsync(Get, "/api/me/export", "mitglied", sub: "anna");
        Assert.DoesNotContain("Bert Musterfrau", export.GetRawText());

        await app.JsonAsync(Put, $"/api/tasks/{Id(grant)}", P, new { title = "Förderung abrechnen", dueOn = "2027-03-31", responsibleId = c.Bert.Id, revision = 1 }, "paula");
        Assert.Equal("Done", Item(await ChecklistAsync(app, id), "Förderung").GetProperty("state").GetString());
        Assert.Equal("Open", Item(await ChecklistAsync(app, id), "Flugblatt").GetProperty("state").GetString());
        Task<int> RemindAsync() => app.InScopeAsync((sp, _) => sp.GetServices<IDailyMemberJob>().OfType<HandoverReminderJob>().Single().RunAsync());
        Assert.Equal(1, await RemindAsync());
        app.Clock.Now = app.Clock.Now.AddDays(8);
        await app.JsonAsync(Post, $"/api/tasks/{Id(flyer)}/drop", P, new { text = "Nicht mehr nötig", revision = 1 }, "paula");
        // Nothing is open any more, so nobody is reminded.
        Assert.Equal(0, await RemindAsync());
        var closed = await app.JsonAsync(Post, $"/api/handover/checklists/{id}/close", P, sub: "paula");
        Assert.Equal("2026-12-12", Item(closed, "Förderung").GetProperty("doneOn").GetString());
        Assert.Equal("2026-12-20", Item(closed, "Flugblatt").GetProperty("doneOn").GetString());

        // Bert is anonymised: his name goes from the list of Anna as well.
        await app.InScopeAsync(async (sp, db) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await HandoverPersonalData.AnonymiseAsync(db, c.Bert.Id);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return 0;
        });
        Assert.Equal("Aufgabe: Flugblatt mit (anonymisiert)", Item(await ChecklistAsync(app, id), "Flugblatt").GetProperty("title").GetString());
    }

    [Fact]
    public async Task An_entry_with_a_single_holder_is_marked_and_warned_about()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app, termEnded: new(2020, 1, 1));
        var id = await EntryAsync(app, "Bankkonto", EntrustedKind.BankAuthority, [c.Paula]);
        var entry = (await app.JsonAsync(Get, "/api/handover/entries", P)).EnumerateArray().Single();
        Assert.True(entry.GetProperty("singleHolder").GetBoolean());
        Assert.Equal("Nur eine Person hat diesen Zugang.", entry.GetProperty("warning").GetString());
        Assert.Contains((await app.JsonAsync(Get, "/api/handover/warnings", P)).GetProperty("warnings").EnumerateArray().Select(w => w.GetString()), w => w!.Contains("„Bankkonto“"));

        await app.JsonAsync(Put, $"/api/handover/entries/{id}", P, new { kind = EntrustedKind.BankAuthority, name = "Bankkonto", holderIds = new[] { c.Paula.Id, c.Dora.Id }, keptAt = "Tresor", important = true });
        Assert.False((await app.JsonAsync(Get, "/api/handover/entries", P)).EnumerateArray().Single().GetProperty("singleHolder").GetBoolean());
        // A holder who left is shown as well; nothing is blocked.
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == c.Dora.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MemberStatus.Left)));
        Assert.True((await app.JsonAsync(Get, "/api/handover/entries", P)).EnumerateArray().Single().GetProperty("holderGone").GetBoolean());

        (await app.SendAsync(Delete, $"/api/handover/entries/{id}", P)).EnsureSuccessStatusCode();
        Assert.Empty((await app.JsonAsync(Get, "/api/handover/entries", P)).EnumerateArray());
        Assert.Contains(await app.InScopeAsync((_, db) => db.AuditEntries.Where(a => a.Entity == nameof(EntrustedEntry)).Select(a => a.Action).ToListAsync()), a => a == "Deleted");
    }

    [Fact]
    public async Task A_function_that_ends_suggests_a_checklist_with_the_signing_authority_loans_roles_and_standard_items()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        await EntryAsync(app, "Girokonto", EntrustedKind.BankAuthority, [c.Anna, c.Paula], c.Dora);
        await EntryAsync(app, "Domain des Vereins", EntrustedKind.Domain, [c.Paula]);
        await app.InScopeAsync(async (_, db) =>
        {
            var item = new InventoryItem { Number = 1, Name = "Messgerät" };
            db.InventoryItems.Add(item);
            db.Loans.Add(new Loan { ItemId = item.Id, MemberId = c.Anna.Id, LentOn = new(2026, 11, 1), DueOn = new(2026, 12, 31) });
            await db.SaveChangesAsync();
        });

        var suggestion = (await app.JsonAsync(Get, "/api/handover/suggestions", P)).EnumerateArray().Single();
        Assert.Equal(c.Anna.Id, suggestion.GetProperty("memberId").GetGuid());
        Assert.Equal("FunctionEnded", suggestion.GetProperty("reason").GetString());
        var titles = suggestion.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()!).ToList();
        Assert.Contains("Zeichnungsberechtigung bei der Bank: Girokonto", titles);
        Assert.DoesNotContain(titles, t => t.Contains("Domain"));
        Assert.Contains("INV-0001 Messgerät", titles);
        Assert.Contains(titles, t => t.StartsWith("Rolle „Kassier“ im Zugang entziehen"));
        Assert.Equal(3, titles.Count(t => t.Contains("Unterlagen") || t.Contains("Schlüssel, Zugangskarten") || t.Contains("Chatgruppen")));

        var list = await StartAsync(app, c);
        Assert.Equal("Open", list.GetProperty("status").GetString());
        Assert.Equal("Kassier", list.GetProperty("function").GetString());
        Assert.Equal(titles.Count, list.GetProperty("items").GetArrayLength());
        Assert.Contains("Bei der Bank", Item(list, "Girokonto").GetProperty("hint").GetString());
        Assert.Contains("Passwortmanager des Vereins", Item(list, "Girokonto").GetProperty("hint").GetString());
        Assert.Contains("schon eine offene Übergabe", await ErrorAsync(app, Post, "/api/handover/checklists", new { memberId = c.Anna.Id }));
        Assert.Empty((await app.JsonAsync(Get, "/api/handover/suggestions", P)).EnumerateArray());
    }

    [Fact]
    public async Task Two_functions_that_end_together_are_on_one_checklist()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        await app.InScopeAsync((_, db) =>
        {
            db.OfficeTerms.Add(new OfficeTerm
            {
                MemberId = c.Anna.Id, Function = "Vizepräsident", RecordedLater = true, AppointedOn = new(2021, 1, 10), StartsOn = new(2021, 1, 10), PlannedEnd = new(2026, 1, 10),
                EndedOn = new(2026, 12, 12), EndReason = OfficeEndReason.EndOfTerm, RecordedAt = app.Clock.Now, RoleGrantedAt = app.Clock.Now.AddDays(-400),
            });
            return db.SaveChangesAsync();
        });
        var suggestion = (await app.JsonAsync(Get, "/api/handover/suggestions", P)).EnumerateArray().Single();
        Assert.Equal("Kassier, Vizepräsident", suggestion.GetProperty("function").GetString());
        Assert.Equal(2, suggestion.GetProperty("why").GetArrayLength());

        var list = await StartAsync(app, c);
        Assert.Equal("Kassier, Vizepräsident", list.GetProperty("function").GetString());
        Assert.Equal(suggestion.GetProperty("items").GetArrayLength(), list.GetProperty("items").GetArrayLength());
        Item(list, "Rolle „Kassier“");
        Item(list, "Rolle „Vizepräsident“");

        var id = list.GetProperty("id").GetGuid();
        foreach (var i in list.GetProperty("items").EnumerateArray())
            await app.JsonAsync(Put, $"/api/handover/checklists/{id}/items/{i.GetProperty("id").GetGuid()}", P, new { note = "entfällt" }, "paula");
        await app.JsonAsync(Post, $"/api/handover/checklists/{id}/close", P, sub: "paula");
        Assert.Empty((await app.JsonAsync(Get, "/api/handover/suggestions", P)).EnumerateArray());
    }

    [Fact]
    public async Task A_resignation_and_a_member_who_leaves_are_suggested_too_but_a_re_election_is_not()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app, termEnded: new(2020, 1, 1));
        var resigned = await app.InScopeAsync(async (_, db) =>
        {
            var t = new OfficeTerm { MemberId = c.Dora.Id, Function = "Schriftführer", RecordedLater = true, AppointedOn = new(2024, 1, 1), StartsOn = new(2024, 1, 1), PlannedEnd = new(2029, 1, 1), ResignationReceivedOn = new(2026, 12, 10), RecordedAt = app.Clock.Now };
            // A re-election: the old term ended the day the new one started.
            var old = new OfficeTerm { MemberId = c.Bert.Id, Function = "Kassier", RecordedLater = true, AppointedOn = new(2021, 12, 12), StartsOn = new(2021, 12, 12), PlannedEnd = new(2026, 12, 12), EndedOn = new(2026, 12, 12), RecordedAt = app.Clock.Now };
            var again = new OfficeTerm { MemberId = c.Bert.Id, Function = "Kassier", RecordedLater = true, AppointedOn = new(2026, 12, 12), StartsOn = new(2026, 12, 12), PlannedEnd = new(2031, 12, 12), RecordedAt = app.Clock.Now };
            db.OfficeTerms.AddRange(t, old, again);
            await db.SaveChangesAsync();
            return t.Id;
        });
        var leaver = await MemberAsync(app, 9, "Egon", null, "egon", MemberStatus.Left, new DateOnly(2026, 12, 1));
        var suggestions = (await app.JsonAsync(Get, "/api/handover/suggestions", P)).EnumerateArray().ToList();
        Assert.Equal(new[] { c.Dora.Id, leaver.Id }.Order(), suggestions.Select(s => s.GetProperty("memberId").GetGuid()).Order());
        var dora = suggestions.Single(s => s.GetProperty("memberId").GetGuid() == c.Dora.Id);
        Assert.Equal("ResignationDeclared", dora.GetProperty("reason").GetString());
        Assert.Equal(resigned, dora.GetProperty("officeTermId").GetGuid());
        var egon = suggestions.Single(s => s.GetProperty("memberId").GetGuid() == leaver.Id);
        Assert.Equal("MemberLeft", egon.GetProperty("reason").GetString());
        Assert.Contains(egon.GetProperty("items").EnumerateArray(), i => i.GetProperty("title").GetString() == "Zugang im Anmeldedienst sperren oder löschen");
    }

    [Fact]
    public async Task A_checklist_cannot_be_closed_without_a_note_per_open_item_nor_by_the_person_itself()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        await EntryAsync(app, "Girokonto", EntrustedKind.BankAuthority, [c.Anna, c.Paula]);
        var list = await StartAsync(app, c);
        var id = list.GetProperty("id").GetGuid();

        var missing = await ErrorAsync(app, Post, $"/api/handover/checklists/{id}/close");
        Assert.Contains("fehlt noch ein Vermerk", missing);
        Assert.Contains("Zeichnungsberechtigung bei der Bank: Girokonto", missing);

        // Every item gets a note or is ticked. The departing person cannot close it, a login without a member cannot either.
        var items = list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
        foreach (var item in items.Skip(1)) (await app.SendAsync(Put, $"/api/handover/checklists/{id}/items/{item}", P, new { note = "Gibt es nicht mehr" }, "paula")).EnsureSuccessStatusCode();
        Assert.Contains("fehlt noch ein Vermerk", await ErrorAsync(app, Post, $"/api/handover/checklists/{id}/close"));
        (await app.SendAsync(Post, $"/api/handover/checklists/{id}/items/{items[0]}/tick", P, new { successorId = c.Bert.Id }, "paula")).EnsureSuccessStatusCode();
        Assert.Contains("nicht selbst", await ErrorAsync(app, Post, $"/api/handover/checklists/{id}/close", sub: "anna"));
        Assert.Contains("mit keinem Mitglied verknüpft", await ErrorAsync(app, Post, $"/api/handover/checklists/{id}/close", sub: "stranger"));
        Assert.Contains("mit keinem Mitglied verknüpft", await ErrorAsync(app, Post, $"/api/handover/checklists/{id}/close", sub: null));
        Assert.Equal("Open", (await ChecklistAsync(app, id)).GetProperty("status").GetString());

        // Two people close at the same moment: one wins.
        var results = await Task.WhenAll(app.SendAsync(Post, $"/api/handover/checklists/{id}/close", P, null, "paula"), app.SendAsync(Post, $"/api/handover/checklists/{id}/close", P, null, "dora"));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.UnprocessableEntity], results.Select(r => r.StatusCode).Order());
        var closed = await ChecklistAsync(app, id);
        Assert.Equal("Closed", closed.GetProperty("status").GetString());
        Assert.Equal("2026-12-12", closed.GetProperty("closedOn").GetString());
        Assert.Contains(closed.GetProperty("closedByName").GetString(), new[] { "Paula Musterfrau", "Dora Musterfrau" });
        Assert.Contains("schon abgeschlossen", await ErrorAsync(app, Put, $"/api/handover/checklists/{id}/items/{items[1]}", new { note = "x" }));
        Assert.DoesNotContain(app.Errors.Entries, e => !e.Contains("connection to database"));
    }

    [Fact]
    public async Task Ticking_names_the_successor_sets_the_club_day_and_hands_the_entry_over()
    {
        await using var app = new OnboardingApp(pg);
        // 23:30 UTC on 12 Dec is already 13 Dec in the club's time zone.
        app.Clock.Now = new(2026, 12, 12, 23, 30, 0, TimeSpan.Zero);
        var c = await ClubAsync(app);
        var entry = await EntryAsync(app, "Girokonto", EntrustedKind.BankAuthority, [c.Anna, c.Paula], c.Dora);
        await app.InScopeAsync(async (_, db) =>
        {
            var item = new InventoryItem { Number = 1, Name = "Messgerät" };
            db.InventoryItems.Add(item);
            db.Loans.Add(new Loan { ItemId = item.Id, MemberId = c.Anna.Id, LentOn = new(2026, 11, 1), DueOn = new(2026, 12, 31) });
            await db.SaveChangesAsync();
        });
        var list = await StartAsync(app, c);
        var id = list.GetProperty("id").GetGuid();
        var bank = Item(list, "Girokonto").GetProperty("id").GetGuid();
        var url = (Guid item) => $"/api/handover/checklists/{id}/items/{item}/tick";

        Assert.Contains("nicht die Person selbst", await ErrorAsync(app, Post, url(bank), new { successorId = c.Anna.Id }));
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == c.Bert.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MemberStatus.Left)));
        Assert.Contains("aktives Mitglied", await ErrorAsync(app, Post, url(bank), new { successorId = c.Bert.Id }));
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == c.Bert.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MemberStatus.Active)));
        Assert.Contains("Inventar", await ErrorAsync(app, Post, url(Item(list, "Messgerät").GetProperty("id").GetGuid()), new { }));

        var ticked = await app.JsonAsync(Post, url(bank), P, new { successorId = c.Bert.Id }, "paula");
        var done = Item(ticked, "Girokonto");
        Assert.Equal(("Done", "2026-12-13", "Bert Musterfrau"), (done.GetProperty("state").GetString(), done.GetProperty("doneOn").GetString(), done.GetProperty("successor").GetProperty("name").GetString()));
        Assert.Contains("schon erledigt", await ErrorAsync(app, Post, url(bank), new { }));
        var holders = (await app.JsonAsync(Get, "/api/handover/entries", P)).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == entry).GetProperty("holders").EnumerateArray().Select(h => h.GetProperty("name").GetString()).Order();
        Assert.Equal(["Bert Musterfrau", "Paula Musterfrau"], holders);

        // The loan is done as soon as the item comes back in the inventory, without a tick here.
        Assert.Equal("Open", Item(await ChecklistAsync(app, id), "Messgerät").GetProperty("state").GetString());
        await app.InScopeAsync(async (sp, _) => await sp.GetRequiredService<InventoryService>().ReturnAsync(await sp.GetRequiredService<VereinsDb>().InventoryItems.Select(i => i.Id).SingleAsync(), new ReturnInput(ItemCondition.Good)));
        var loan = Item(await ChecklistAsync(app, id), "Messgerät");
        Assert.Equal(("Done", "2026-12-13", true), (loan.GetProperty("state").GetString(), loan.GetProperty("doneOn").GetString(), loan.GetProperty("derived").GetBoolean()));
    }

    [Fact]
    public async Task The_record_is_a_pdf_for_the_club_and_for_the_person_only_for_their_own_list()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        var id = (await StartAsync(app, c)).GetProperty("id").GetGuid();

        var club = await app.SendAsync(Get, $"/api/handover/checklists/{id}/record.pdf", P, null, "paula");
        Assert.Equal("application/pdf", club.Content.Headers.ContentType!.MediaType);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString((await club.Content.ReadAsByteArrayAsync())[..4]));
        var own = await app.SendAsync(Get, $"/api/me/handover/{id}/record.pdf", "mitglied", null, "anna");
        Assert.Equal("application/pdf", own.Content.Headers.ContentType!.MediaType);

        // Anna sees her own list while her login exists, and nobody else's.
        Assert.Equal(id, (await app.JsonAsync(Get, "/api/me/handover", "mitglied", null, "anna")).EnumerateArray().Single().GetProperty("id").GetGuid());
        Assert.Empty((await app.JsonAsync(Get, "/api/me/handover", "mitglied", null, "bert")).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(Get, $"/api/me/handover/{id}/record.pdf", "mitglied", null, "bert")).StatusCode);
        // She cannot work on it: the management endpoints stay with the Präsidium.
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Get, "/api/handover/checklists", "mitglied", null, "anna")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Post, $"/api/handover/checklists/{id}/close", "mitglied", null, "anna")).StatusCode);
    }

    [Fact]
    public async Task The_reminder_is_weekly_after_the_real_end_without_duplicates_and_names_nobody()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app, termEnded: new(2026, 12, 20));
        var id = (await StartAsync(app, c)).GetProperty("id").GetGuid();
        Task<int> Run() => app.InScopeAsync((sp, _) => sp.GetServices<IDailyMemberJob>().OfType<HandoverReminderJob>().Single().RunAsync());
        Task<List<SentMail>> Sent() => app.InScopeAsync((_, db) => db.SentMails.AsNoTracking().Where(m => m.Kind == HandoverReminderJob.Kind).ToListAsync());

        // The function has not ended yet.
        Assert.Equal(0, await Run());
        app.Clock.Now = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        // Two workers at the same moment: one reminder.
        Assert.Equal(1, (await Task.WhenAll(Run(), Run())).Sum());
        var first = await Sent();
        Assert.Equal(["dora@example.org", "paula@example.org"], first.Select(m => m.To).Order());
        Assert.All(first, m => Assert.Equal("Erinnerung: Übergabe offen", m.Subject));
        var mail = await app.InScopeAsync((_, db) => db.OutboxMails.AsNoTracking().Where(m => m.RelatedId == id).ToListAsync());
        Assert.All(mail, m => Assert.DoesNotContain("Anna", m.Body + m.Subject));
        Assert.All(mail, m => Assert.Contains("/uebergabe", m.Body));
        Assert.Equal(0, await Run());
        app.Clock.Now = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, await Run());
        // After a pause of three weeks one more mail, not one per week.
        app.Clock.Now = new(2027, 1, 16, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, await Run());
        Assert.Equal(4, (await Sent()).Count);

        // Everything noted: nothing is open any more.
        var items = (await ChecklistAsync(app, id)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
        foreach (var item in items) (await app.SendAsync(Put, $"/api/handover/checklists/{id}/items/{item}", P, new { note = "geht nicht" }, "paula")).EnsureSuccessStatusCode();
        app.Clock.Now = new(2027, 2, 20, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, await Run());
    }

    [Fact]
    public async Task A_closed_checklist_is_deleted_after_the_retention_period_and_the_period_is_configurable()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        Task<int> Run() => app.InScopeAsync((sp, _) => sp.GetServices<IDailyMemberJob>().OfType<HandoverRetentionJob>().Single().RunAsync());
        async Task<Guid> ClosedAsync(DateOnly on) => await app.InScopeAsync(async (_, db) =>
        {
            var l = new HandoverChecklist { MemberId = Guid.NewGuid(), Status = HandoverStatus.Closed, ClosedOn = on, StartedOn = on };
            l.Items.Add(new HandoverItem { Title = "x", DoneOn = on });
            db.HandoverChecklists.Add(l);
            await db.SaveChangesAsync();
            return l.Id;
        });
        var old = await ClosedAsync(new(2023, 12, 12));
        var young = await ClosedAsync(new(2023, 12, 13));
        var open = await app.InScopeAsync(async (_, db) =>
        {
            var l = new HandoverChecklist { MemberId = c.Bert.Id, Status = HandoverStatus.Open, StartedOn = new(2020, 1, 1) };
            db.HandoverChecklists.Add(l);
            await db.SaveChangesAsync();
            return l.Id;
        });
        Assert.Equal(1, await Run());
        Assert.Equal(new[] { young, open }.Order(), (await app.InScopeAsync((_, db) => db.HandoverChecklists.Select(l => l.Id).ToListAsync())).Order());
        Assert.Equal(1, await app.InScopeAsync((_, db) => db.HandoverItems.CountAsync()));
        Assert.DoesNotContain(old, await app.InScopeAsync((_, db) => db.HandoverChecklists.Select(l => l.Id).ToListAsync()));
        Assert.Equal(0, await Run());

        var settings = await app.JsonAsync(Get, "/api/handover/settings", P);
        Assert.Equal(36, settings.GetProperty("retentionMonths").GetInt32());
        (await app.SendAsync(Put, "/api/handover/settings", P, new { retentionMonths = 60, reminderDays = 7, suggestMonths = 6, standardItems = Array.Empty<object>() })).EnsureSuccessStatusCode();
        app.Clock.Now = new(2028, 12, 12, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, await Run());
        app.Clock.Now = new(2028, 12, 13, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, await Run());
    }

    [Fact]
    public async Task The_standard_list_is_configurable_and_can_depend_on_the_function()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        Assert.Contains("höchstens 200", await ErrorAsync(app, Put, "/api/handover/settings", new { retentionMonths = 36, reminderDays = 7, suggestMonths = 6, standardItems = new[] { new { text = new string('x', 201) } } }));
        Assert.Contains("Passwörter", await ErrorAsync(app, Put, "/api/handover/settings", new { retentionMonths = 36, reminderDays = 7, suggestMonths = 6, standardItems = new[] { new { text = "PIN: 1234" } } }));
        Assert.Contains("1 bis 120", await ErrorAsync(app, Put, "/api/handover/settings", new { retentionMonths = 0, reminderDays = 7, suggestMonths = 6, standardItems = Array.Empty<object>() }));
        (await app.SendAsync(Put, "/api/handover/settings", P, new
        {
            retentionMonths = 36, reminderDays = 7, suggestMonths = 6,
            standardItems = new[] { new { text = "Kassabuch übergeben", function = "Kassier" }, new { text = "Vereinsmappe übergeben", function = "" }, new { text = "Präsidentenkette zurückgeben", function = "Präsident" } },
        }, "paula")).EnsureSuccessStatusCode();
        var titles = (await StartAsync(app, c)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()).ToList();
        Assert.Contains("Kassabuch übergeben", titles);
        Assert.Contains("Vereinsmappe übergeben", titles);
        Assert.DoesNotContain("Präsidentenkette zurückgeben", titles);
        Assert.DoesNotContain(titles, t => t!.StartsWith("Unterlagen"));
        // The settings row carries the rest of the configuration along.
        Assert.Equal("Musterverein", await app.InScopeAsync((_, db) => db.ClubSettings.Select(s => s.Name).SingleAsync()));
    }

    [Fact]
    public async Task Items_can_be_added_removed_and_refreshed_while_the_list_is_open()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        var id = (await StartAsync(app, c)).GetProperty("id").GetGuid();
        var added = await app.JsonAsync(Post, $"/api/handover/checklists/{id}/items", P, new { title = "Schlüssel Lager", hint = "Beim Hausmeister" }, "paula");
        var manual = Item(added, "Schlüssel Lager");
        Assert.Equal("Manual", manual.GetProperty("kind").GetString());
        Assert.Contains("Passwörter", await ErrorAsync(app, Post, $"/api/handover/checklists/{id}/items", new { title = "Passwort: abc" }));
        (await app.SendAsync(Delete, $"/api/handover/checklists/{id}/items/{manual.GetProperty("id").GetGuid()}", P, null, "paula")).EnsureSuccessStatusCode();
        Assert.DoesNotContain((await ChecklistAsync(app, id)).GetProperty("items").EnumerateArray(), i => i.GetProperty("title").GetString() == "Schlüssel Lager");
        var standard = (await ChecklistAsync(app, id)).GetProperty("items")[0].GetProperty("id").GetGuid();
        Assert.Contains("selbst hinzugefügter", await ErrorAsync(app, Delete, $"/api/handover/checklists/{id}/items/{standard}"));

        // An entry that came after the start is added once.
        await EntryAsync(app, "Chatgruppe Vorstand", EntrustedKind.ChatGroup, [c.Anna, c.Paula]);
        var refreshed = await app.JsonAsync(Post, $"/api/handover/checklists/{id}/refresh", P, null, "paula");
        Assert.Equal(1, refreshed.GetProperty("added").GetInt32());
        Assert.Equal(0, (await app.JsonAsync(Post, $"/api/handover/checklists/{id}/refresh", P, null, "paula")).GetProperty("added").GetInt32());
    }

    [Fact]
    public async Task Export_and_anonymisation_cover_the_handover()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app, termEnded: new(2020, 1, 1));
        var egon = await MemberAsync(app, 9, "Egon", null, "egon", MemberStatus.Left, new DateOnly(2025, 1, 1));
        var entry = await EntryAsync(app, "Konto beim Hoster", EntrustedKind.Account, [egon, c.Paula], c.Dora);
        await EntryAsync(app, "Chatgruppe Verein", EntrustedKind.ChatGroup, [egon, c.Paula]);
        var list = await app.JsonAsync(Post, "/api/handover/checklists", P, new { memberId = egon.Id }, "paula");
        var id = list.GetProperty("id").GetGuid();
        Assert.Equal("MemberLeft", list.GetProperty("reason").GetString());
        var items = list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
        (await app.SendAsync(Post, $"/api/handover/checklists/{id}/items/{Item(list, "Konto beim Hoster").GetProperty("id").GetGuid()}/tick", P, new { successorId = c.Bert.Id }, "paula")).EnsureSuccessStatusCode();
        foreach (var item in items.Where(i => i != Item(list, "Konto beim Hoster").GetProperty("id").GetGuid()))
            (await app.SendAsync(Put, $"/api/handover/checklists/{id}/items/{item}", P, new { note = "Vertraulicher Vermerk über Frau Meier", successorId = c.Bert.Id }, "paula")).EnsureSuccessStatusCode();

        // The export holds the entries and lists of the member, but not the notes and not the names of others.
        var export = await app.JsonAsync(Get, "/api/me/export", "mitglied", null, "egon");
        var handover = export.GetProperty("handover");
        Assert.Equal("Chatgruppe Verein", handover.GetProperty("entrusted")[0].GetProperty("name").GetString());
        var exported = handover.GetProperty("checklists")[0];
        Assert.Equal("MemberLeft", exported.GetProperty("reason").GetString());
        Assert.Contains(exported.GetProperty("items").EnumerateArray(), i => i.GetProperty("noteOnRequest").GetBoolean());
        Assert.DoesNotContain("Meier", handover.GetRawText());
        Assert.DoesNotContain("Bert", handover.GetRawText());

        // An open list blocks the anonymisation; a closed one does not.
        var retention = (Func<Task<RetentionRunResult>>)(() => app.InScopeAsync((sp, _) => sp.GetRequiredService<RetentionService>().RunAsync()));
        Assert.Equal(1, (await retention()).Blocked);
        Assert.Null((await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == egon.Id).Select(m => m.AnonymisedAt).SingleAsync())));
        (await app.SendAsync(Post, $"/api/handover/checklists/{id}/close", P, null, "paula")).EnsureSuccessStatusCode();
        Assert.Equal(1, (await retention()).MembersAnonymised);

        await app.InScopeAsync(async (_, db) =>
        {
            var l = await db.HandoverChecklists.Include(x => x.Items).SingleAsync(x => x.Id == id);
            Assert.Null(l.MemberId);
            Assert.All(l.Items, i => Assert.Null(i.Note));
            Assert.Equal(HandoverStatus.Closed, l.Status);
            var e = await db.EntrustedEntries.SingleAsync(x => x.Id == entry);
            Assert.DoesNotContain(egon.Id, e.HolderIds);
            Assert.Contains(c.Bert.Id, e.HolderIds);
            // The text of the notes never reached the audit log.
            Assert.DoesNotContain(await db.AuditEntries.Where(a => a.Entity == nameof(HandoverItem)).Select(a => a.Changes).ToListAsync(), t => t!.Contains("Meier"));
        });
        var shown = (await app.JsonAsync(Get, "/api/handover/checklists", P)).EnumerateArray().Single();
        Assert.Equal("Anonymisiert", shown.GetProperty("name").GetString());
    }

    [Fact]
    public async Task The_template_and_the_retention_text_exist()
    {
        await using var app = new OnboardingApp(pg);
        Assert.Contains(Vereinsmeier.Api.Privacy.ProcessingTemplates.All, t => t.Key == Vereinsmeier.Api.Privacy.ProcessingTemplates.Handover);
        var text = Vereinsmeier.Api.Privacy.RetentionPeriods.For(Vereinsmeier.Api.Privacy.ProcessingTemplates.Handover, new ClubOptions(), new());
        Assert.Contains("36 Monate", text);
        await Task.CompletedTask;
    }

    // --- Secrets, anonymised lists, entries added after the start, access of the departing person ---

    [Theory]
    [InlineData("Passwort geheim123")]
    [InlineData("PW: geheim123")]
    [InlineData("PIN 4711")]
    [InlineData("Passwörter: geheim123")]
    [InlineData("Kennwort - geheim123")]
    public async Task Common_ways_to_write_a_secret_are_refused_and_never_reach_the_audit_log(string keptAt)
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        var body = new { kind = EntrustedKind.Account, name = "Hoster", holderIds = new[] { c.Anna.Id }, keptAt };
        var r = await app.SendAsync(Post, "/api/handover/entries", P, body);
        if (r.IsSuccessStatusCode)
        {
            // The person notices the slip and corrects it.
            var id = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            await StartAsync(app, c);
            await app.JsonAsync(Put, $"/api/handover/entries/{id}", P, body with { keptAt = "Passwortmanager" });
        }
        var audit = await app.InScopeAsync((_, db) => db.AuditEntries.Where(a => a.Changes.Contains(keptAt)).Select(a => a.Entity + " " + a.Action).ToListAsync());
        Assert.True(!r.IsSuccessStatusCode && audit.Count == 0, $"{r.StatusCode}; still in the audit log: {string.Join(", ", audit)}");
    }

    [Theory]
    [InlineData("PIN: im Tresor des Vereinsheims")]
    [InlineData("Wiederherstellungscodes: im Tresor des Vereinsheims")]
    public async Task The_place_where_a_code_is_kept_can_be_entered(string keptAt)
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        var r = await app.SendAsync(Post, "/api/handover/entries", P, new { kind = EntrustedKind.Account, name = "Hoster", holderIds = new[] { c.Anna.Id }, keptAt });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_closed_list_names_nobody_after_the_anonymisation()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        var id = (await StartAsync(app, c)).GetProperty("id").GetGuid();
        await app.JsonAsync(Post, $"/api/handover/checklists/{id}/items", P, new { title = "Schlüssel von Anna Musterfrau abholen" }, "paula");
        // Anna still has her role and ticks her own items; Paula closes.
        foreach (var i in (await ChecklistAsync(app, id)).GetProperty("items").EnumerateArray().ToList())
            (await app.SendAsync(Post, $"/api/handover/checklists/{id}/items/{i.GetProperty("id").GetGuid()}/tick", P, new { }, "anna")).EnsureSuccessStatusCode();
        await app.JsonAsync(Post, $"/api/handover/checklists/{id}/close", P, null, "paula");
        await app.InScopeAsync(async (_, db) => { await HandoverPersonalData.AnonymiseAsync(db, c.Anna.Id); await db.SaveChangesAsync(); });
        var raw = (await ChecklistAsync(app, id)).GetRawText();
        Assert.False(raw.Contains("anna", StringComparison.OrdinalIgnoreCase), raw[..Math.Min(raw.Length, 1500)]);
    }

    [Fact]
    public async Task Closing_tells_about_access_that_was_added_after_the_start()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        var id = (await StartAsync(app, c)).GetProperty("id").GetGuid();
        await EntryAsync(app, "Girokonto", EntrustedKind.BankAuthority, [c.Anna]);
        foreach (var i in (await ChecklistAsync(app, id)).GetProperty("items").EnumerateArray().ToList())
            (await app.SendAsync(Post, $"/api/handover/checklists/{id}/items/{i.GetProperty("id").GetGuid()}/tick", P, new { }, "paula")).EnsureSuccessStatusCode();
        var r = await app.SendAsync(Post, $"/api/handover/checklists/{id}/close", P, null, "paula");
        Assert.True(r.StatusCode == HttpStatusCode.UnprocessableEntity, $"closed: {r.StatusCode}, Anna still holds the bank account");
    }

    [Fact]
    public async Task Ok_the_departing_person_cannot_close_reopen_or_reach_another_list()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        var id = (await StartAsync(app, c)).GetProperty("id").GetGuid();
        foreach (var i in (await ChecklistAsync(app, id)).GetProperty("items").EnumerateArray().ToList())
            (await app.SendAsync(Post, $"/api/handover/checklists/{id}/items/{i.GetProperty("id").GetGuid()}/tick", P, new { }, "anna")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.SendAsync(Post, $"/api/handover/checklists/{id}/close", P, null, "anna")).StatusCode);
        // Somebody else's list and record through the own view.
        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(Get, $"/api/me/handover/{id}/record.pdf", "mitglied", null, "bert")).StatusCode);
        Assert.Empty((await app.JsonAsync(Get, "/api/me/handover", "mitglied", null, "bert")).EnumerateArray());
        foreach (var role in new[] { "kassier", "rechnungspruefer", "mitglied" })
            Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Get, $"/api/handover/checklists/{id}/record.pdf", role, null, "anna")).StatusCode);
        await app.JsonAsync(Post, $"/api/handover/checklists/{id}/close", P, null, "paula");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.SendAsync(Post, $"/api/handover/checklists/{id}/items", P, new { title = "x" }, "anna")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await app.SendAsync(Post, $"/api/handover/checklists/{id}/refresh", P, null, "anna")).StatusCode);
    }

    // --- Anonymisation of logins, unknown secret wordings, closing after a refresh ---

    [Fact]
    public async Task The_real_anonymisation_leaves_no_login_in_lists_and_entries()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        // Anna edits an entry of somebody else and starts and ticks a list about somebody else.
        await app.JsonAsync(Post, "/api/handover/entries", P, new { kind = EntrustedKind.Account, name = "Hoster", holderIds = new[] { c.Bert.Id }, keptAt = "Passwortmanager" }, "anna");
        var other = (await app.JsonAsync(Post, "/api/handover/checklists", P, new { memberId = c.Bert.Id }, "anna")).GetProperty("id").GetGuid();
        foreach (var i in (await ChecklistAsync(app, other)).GetProperty("items").EnumerateArray().ToList())
            (await app.SendAsync(Post, $"/api/handover/checklists/{other}/items/{i.GetProperty("id").GetGuid()}/tick", P, new { }, "anna")).EnsureSuccessStatusCode();
        await app.JsonAsync(Post, $"/api/handover/checklists/{other}/close", P, null, "anna");
        await app.InScopeAsync(async (_, db) =>
        {
            var anna = await db.Members.SingleAsync(m => m.Id == c.Anna.Id);
            (anna.Status, anna.ExitDate) = (MemberStatus.Left, new DateOnly(2026, 12, 12));
            await db.SaveChangesAsync();
        });
        await app.InScopeAsync((sp, _) => sp.GetRequiredService<RetentionService>().AnonymiseNowAsync(c.Anna.Id));
        var list = (await ChecklistAsync(app, other)).GetRawText();
        var entries = (await app.SendAsync(Get, "/api/handover/entries", P, null, "paula"));
        var by = await app.InScopeAsync((_, db) => db.EntrustedEntries.Select(e => e.UpdatedBy).ToListAsync());
        Assert.True(!list.Contains("\"anna\"") && !by.Contains("anna"), $"list clean: {!list.Contains("\"anna\"")}; entries updated by: {string.Join(",", by)}");
    }

    [Theory]
    [InlineData("Masterpasswort: geheim123")]
    [InlineData("Passwort im Klartext: geheim123")]
    [InlineData("Zugang geheim123")]
    public async Task A_secret_the_check_does_not_know_stays_out_of_the_audit_log(string keptAt)
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        var body = new { kind = EntrustedKind.Account, name = "Hoster", holderIds = new[] { c.Anna.Id }, keptAt };
        var r = await app.SendAsync(Post, "/api/handover/entries", P, body);
        if (!r.IsSuccessStatusCode) return;
        var id = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        await StartAsync(app, c);
        await app.JsonAsync(Put, $"/api/handover/entries/{id}", P, body with { keptAt = "Passwortmanager" });
        Assert.Equal(0, await app.InScopeAsync((_, db) => db.AuditEntries.CountAsync(a => a.Changes.Contains("geheim123"))));
    }

    [Fact]
    public async Task After_a_refresh_the_list_can_be_closed()
    {
        await using var app = new OnboardingApp(pg);
        var c = await ClubAsync(app);
        var id = (await StartAsync(app, c)).GetProperty("id").GetGuid();
        await EntryAsync(app, "Girokonto", EntrustedKind.BankAuthority, [c.Anna]);
        await app.JsonAsync(Post, $"/api/handover/checklists/{id}/refresh", P, null, "paula");
        foreach (var i in (await ChecklistAsync(app, id)).GetProperty("items").EnumerateArray().ToList())
            (await app.SendAsync(Post, $"/api/handover/checklists/{id}/items/{i.GetProperty("id").GetGuid()}/tick", P, new { }, "paula")).EnsureSuccessStatusCode();
        var r = await app.SendAsync(Post, $"/api/handover/checklists/{id}/close", P, null, "paula");
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
    }
}
