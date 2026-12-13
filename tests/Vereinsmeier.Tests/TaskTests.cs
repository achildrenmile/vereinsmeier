using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Tasks;

namespace Vereinsmeier.Tests;

/// <summary>UC-B-05 through the API, the daily jobs and the data protection module.</summary>
[Trait("Category", "Integration")]
public class TaskTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post, Put = HttpMethod.Put;

    private static string? S(JsonElement e, string name) => e.GetProperty(name).GetString();
    private static bool B(JsonElement e, string name) => e.GetProperty(name).GetBoolean();
    private static Guid Id(JsonElement e) => e.GetProperty("id").GetGuid();
    private static List<string?> All(JsonElement list, string name) => list.EnumerateArray().Select(x => S(x, name)).ToList();

    private sealed record People(Member Paula, Member Vera, Member Max, Member Otto);

    /// <summary>Paula and Vera are in the Präsidium with a login, Max is a member with a login, Otto is in the Präsidium without one.</summary>
    private static async Task<People> SeedAsync(OnboardingApp app)
    {
        var p = new People(OnboardingApp.Member(1, "Paula", "Beispiel", "paula@example.org"), OnboardingApp.Member(2, "Vera", "Vorlage", "vera@example.org"),
            OnboardingApp.Member(3, "Max", "Muster", "max@example.org"), OnboardingApp.Member(4, "Otto", "Offline", "otto@example.org"));
        (p.Paula.PraesidiumFunction, p.Vera.PraesidiumFunction, p.Otto.PraesidiumFunction) = ("Präsidentin", "Schriftführerin", "Beirat");
        await app.InScopeAsync((_, db) =>
        {
            db.Members.AddRange(p.Paula, p.Vera, p.Max, p.Otto);
            foreach (var (m, sub) in new[] { (p.Paula, "paula"), (p.Vera, "vera"), (p.Max, "max") })
                db.AccountLinks.Add(new AccountLink { Subject = sub, Username = sub, Email = m.Email, MemberId = m.Id, Status = LinkStatus.Confirmed, RequestedAt = app.Clock.Now });
            return db.SaveChangesAsync();
        });
        return p;
    }

    private static Task<JsonElement> CreateAsync(OnboardingApp app, Guid responsible, string due = "2027-03-31", string title = "Halle mieten", string? note = null,
        Guid? resolutionId = null, Guid? meetingId = null, string? agendaItem = null) =>
        app.JsonAsync(Post, "/api/tasks", P, new { title, note, dueOn = due, responsibleId = responsible, resolutionId, meetingId, agendaItem }, "paula");

    private static async Task<Guid> ResolveAsync(OnboardingApp app, string title, bool adopted = true) =>
        Id(await app.JsonAsync(Post, "/api/resolutions", P, new { body = "Praesidium", title, text = "Wortlaut", yes = adopted ? 3 : 0, no = adopted ? 0 : 3, abstain = 0, reason = "keine Sitzung nötig" }));

    private static void On(OnboardingApp app, int year, int month, int day) => app.Clock.Now = new DateTimeOffset(year, month, day, 7, 30, 0, TimeSpan.Zero);

    private static Task<int> RunAsync<TJob>(OnboardingApp app) where TJob : IDailyMemberJob =>
        app.InScopeAsync((sp, _) => sp.GetServices<IDailyMemberJob>().OfType<TJob>().Single().RunAsync());

    [Fact]
    public async Task An_adopted_resolution_leads_to_a_task_that_is_reminded_and_done_without_touching_the_resolution()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        On(app, 2027, 1, 10);
        var resolution = await ResolveAsync(app, "Miete einer Halle");
        async Task<string> RowAsync() => await app.InScopeAsync(async (_, db) => JsonSerializer.Serialize(await db.Resolutions.AsNoTracking().SingleAsync(r => r.Id == resolution)));
        var before = await RowAsync();

        Assert.Equal(["Miete einer Halle"], All(await app.JsonAsync(Get, "/api/tasks/questions", P), "title"));
        var t = await CreateAsync(app, p.Max.Id, note: "Angebote einholen", resolutionId: resolution);
        Assert.Equal(("Open", "Max Muster", false, null), (S(t, "status"), S(t, "responsible"), B(t, "overdue"), S(t, "reassign")));
        Assert.Empty(All(await app.JsonAsync(Get, "/api/tasks/questions", P), "title"));
        Assert.Equal(["Halle mieten"], All(await app.JsonAsync(Get, $"/api/tasks?resolutionId={resolution}", P), "title"));

        var assigned = Assert.Single(await app.MailsAsync(TaskMails.AssignedKind));
        Assert.Equal("max@example.org", assigned.To);
        Assert.Contains("Angebote einholen", assigned.Body);
        Assert.Contains("P-2027-001", assigned.Body);
        Assert.Contains("https://app.example.org/aufgaben", assigned.Body);
        Assert.DoesNotContain("Halle", assigned.Subject);

        // The acceptance criterion: 2027-03-28 and 2027-03-31, then weekly.
        var days = new List<DateOnly>();
        for (var day = new DateTime(2027, 3, 25); day <= new DateTime(2027, 4, 8); day = day.AddDays(1))
        {
            On(app, day.Year, day.Month, day.Day);
            var sent = await RunAsync<TaskReminderJob>(app);
            Assert.Equal(0, await RunAsync<TaskReminderJob>(app)); // a restart on the same day
            if (sent == 1) days.Add(DateOnly.FromDateTime(day));
        }
        Assert.Equal([new(2027, 3, 28), new(2027, 3, 31), new(2027, 4, 7)], days);
        Assert.Equal(3, (await app.MailsAsync(TaskMails.ReminderKind)).Count(m => m.To == "max@example.org"));

        var mine = Assert.Single((await app.JsonAsync(Get, "/api/me/tasks", "mitglied", sub: "max")).EnumerateArray());
        Assert.True(B(mine, "overdue"));
        Assert.True((await app.SendAsync(Post, $"/api/me/tasks/{Id(mine)}/done", "mitglied", new { text = "Gemietet", revision = 1 }, "max")).IsSuccessStatusCode);
        var closed = Assert.Single((await app.JsonAsync(Get, "/api/tasks?closed=true", P)).EnumerateArray());
        Assert.Equal(("Done", "2027-04-08", "Max Muster", "Gemietet", null), (S(closed, "status"), S(closed, "closedOn"), S(closed, "closedBy"), S(closed, "closingText"), S(closed, "deletedFrom")));
        On(app, 2027, 4, 14);
        Assert.Equal(0, await RunAsync<TaskReminderJob>(app));
        Assert.Equal(before, await RowAsync());
        Assert.DoesNotContain(app.Errors.Entries, e => e.Contains("reminder failed"));
    }

    [Fact]
    public async Task The_app_asks_once_per_adopted_resolution_and_never_for_a_rejected_one()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        var adopted = await ResolveAsync(app, "Angenommen");
        var rejected = await ResolveAsync(app, "Abgelehnt", adopted: false);
        Assert.Equal(["Angenommen"], All(await app.JsonAsync(Get, "/api/tasks/questions", P), "title"));

        var none = $"/api/tasks/questions/{adopted}/no-task";
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(Post, none, P)).StatusCode);
        Assert.Empty(All(await app.JsonAsync(Get, "/api/tasks/questions", P), "title"));
        Assert.Contains("keine offene Frage", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, $"/api/tasks/questions/{rejected}/no-task", P)));

        Assert.Contains("abgelehnten", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, "/api/tasks", P,
            new { title = "X", dueOn = "2027-01-01", responsibleId = p.Max.Id, resolutionId = rejected })));
        // A later task is still possible and keeps the first answer.
        await CreateAsync(app, p.Max.Id, resolutionId: adopted);
        await app.InScopeAsync(async (_, db) => Assert.Equal(TaskAnswer.NoTask, (await db.TaskQuestions.SingleAsync()).Answer));
    }

    [Fact]
    public async Task Resolutions_that_only_admit_members_are_not_asked_about()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        var (nina, lena) = (OnboardingApp.Member(0, "Nina", "Neu", "nina@example.org", MemberStatus.Applied), OnboardingApp.Member(0, "Lena", "Neu", "lena@example.org", MemberStatus.Applied));
        (nina.Number, nina.EntryDate, lena.Number, lena.EntryDate) = (null, null, null, null);
        await app.InScopeAsync((_, db) =>
        {
            db.Members.AddRange(nina, lena);
            return db.SaveChangesAsync();
        });
        async Task<Guid> Linked(string title, params Guid[] members) =>
            Id(await app.JsonAsync(Post, "/api/resolutions", P, new { body = "Praesidium", title, text = "", yes = 3, no = 0, abstain = 0, reason = "keine Sitzung nötig", memberIds = members }));
        async Task<List<string?>> AskedAsync() => All(await app.JsonAsync(Get, "/api/tasks/questions", P), "title");

        var linked = await Linked("Aufnahme Nina", nina.Id);
        await Linked("Aufnahme und Ehrung", lena.Id, p.Max.Id);
        var unlinked = await Linked("Aufnahme ohne Verknüpfung");
        Assert.Equal(["Aufnahme und Ehrung", "Aufnahme ohne Verknüpfung"], await AskedAsync());

        foreach (var (member, resolution) in new[] { (nina, linked), (lena, unlinked) })
            await app.JsonAsync(Post, $"/api/members/{member.Id}/admit", P, new { resolutionId = resolution, type = "Supporting" });
        Assert.Equal(["Aufnahme und Ehrung"], await AskedAsync());
    }

    [Fact]
    public async Task Open_and_overdue_tasks_are_suggested_for_the_agenda_of_the_next_meeting()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        await CreateAsync(app, p.Max.Id, "2027-02-01", "Später");
        await CreateAsync(app, p.Max.Id, "2026-12-20", "Zuerst");
        var done = await CreateAsync(app, p.Max.Id, "2026-12-15", "Fertig");
        await app.JsonAsync(Post, $"/api/tasks/{Id(done)}/done", P, new { text = (string?)null, revision = 1 }, "paula");
        On(app, 2026, 12, 21);
        var list = await app.JsonAsync(Get, "/api/tasks/agenda-suggestions", P);
        Assert.Equal(["Aufgabe: Zuerst (überfällig seit 20.12.2026)", "Aufgabe: Später (fällig am 01.02.2027)"], All(list, "text"));
        Assert.Equal([true, false], list.EnumerateArray().Select(x => B(x, "overdue")));

        var item = All(list, "text")[0]!;
        var meeting = Id(await app.JsonAsync(Post, "/api/meetings", P, new { body = "Praesidium", startsAt = "2027-01-15T18:00:00Z", location = "Vereinsheim", agenda = new[] { item, "Allfälliges" } }));
        var task = await CreateAsync(app, p.Vera.Id, "2027-02-10", "Nachfassen", meetingId: meeting, agendaItem: "Allfälliges");
        Assert.Equal("Allfälliges", S(task, "agendaItem"));
        Assert.Equal(["Nachfassen"], All(await app.JsonAsync(Get, $"/api/tasks?meetingId={meeting}", P), "title"));
        Assert.Contains("Tagesordnung", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, "/api/tasks", P,
            new { title = "X", dueOn = "2027-01-01", responsibleId = p.Max.Id, meetingId = meeting, agendaItem = "Gibt es nicht" })));
    }

    [Fact]
    public async Task Somebody_who_left_is_listed_for_reassignment_and_gets_no_reminder()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        var vera = await CreateAsync(app, p.Vera.Id, "2027-01-20", "Protokoll ablegen");
        var max = await CreateAsync(app, p.Max.Id, "2027-01-20", "Zelt holen");
        await app.InScopeAsync(async (_, db) =>
        {
            (await db.Members.SingleAsync(m => m.Id == p.Vera.Id)).PraesidiumFunction = null;
            var m = await db.Members.SingleAsync(x => x.Id == p.Max.Id);
            (m.Status, m.ExitDate) = (MemberStatus.Left, new DateOnly(2026, 12, 12));
            await db.SaveChangesAsync();
        });
        On(app, 2027, 1, 17);
        Assert.Equal(0, await RunAsync<TaskReminderJob>(app));
        var list = await app.JsonAsync(Get, "/api/tasks", P);
        Assert.Equal(["Die verantwortliche Person ist nicht mehr im Präsidium.", "Die verantwortliche Person ist nicht mehr im Verein."], All(list, "reassign"));
        Assert.Empty((await app.JsonAsync(Get, "/api/me/tasks", "mitglied", sub: "vera")).EnumerateArray());
        Assert.Contains("nicht gefunden", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, $"/api/me/tasks/{Id(vera)}/done", "mitglied", new { revision = 1 }, "vera")));

        object Edit(Guid to, int revision) => new { title = "Zelt holen", dueOn = "2027-01-20", responsibleId = to, revision };
        Assert.Contains("aktives Mitglied", await OnboardingApp.ErrorAsync(await app.SendAsync(Put, $"/api/tasks/{Id(max)}", P, Edit(p.Max.Id, 1))));
        var after = await app.JsonAsync(Put, $"/api/tasks/{Id(max)}", P, Edit(p.Paula.Id, 1));
        Assert.Equal((null, "Paula Beispiel", "2027-01-17"), (S(after, "reassign"), S(after, "responsible"), S(after, "assignedOn")));
        Assert.Contains(await app.MailsAsync(TaskMails.AssignedKind), m => m.To == "paula@example.org");
        // The mail about the assignment covers the reminder of the same day.
        Assert.Equal(0, await RunAsync<TaskReminderJob>(app));
        On(app, 2027, 1, 20);
        Assert.Equal(1, await RunAsync<TaskReminderJob>(app));
        Assert.Equal("paula@example.org", Assert.Single(await app.MailsAsync(TaskMails.ReminderKind)).To);

        // Vera keeps the task without her function: the Präsidium confirms it by choosing her again.
        var kept = await app.JsonAsync(Put, $"/api/tasks/{Id(vera)}", P, new { title = "Protokoll ablegen", dueOn = "2027-01-20", responsibleId = p.Vera.Id, revision = 1 });
        Assert.Null(S(kept, "reassign"));
    }

    [Fact]
    public async Task Who_belongs_to_the_Praesidium_comes_from_the_terms_of_office()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        // Vera's function ends on 20 January. Her member record still names it, because the daily job has not run.
        await app.InScopeAsync((_, db) =>
        {
            db.OfficeTerms.Add(new()
            {
                MemberId = p.Vera.Id, Function = "Schriftführer", RecordedLater = true, AppointedOn = new(2024, 1, 10), StartsOn = new(2024, 1, 10),
                PlannedEnd = new(2029, 1, 10), EndedOn = new(2027, 1, 20), RecordedAt = app.Clock.Now,
            });
            return db.SaveChangesAsync();
        });
        On(app, 2027, 1, 19);
        await CreateAsync(app, p.Vera.Id, "2027-02-10", "Protokoll ablegen");
        Assert.Equal([null], All(await app.JsonAsync(Get, "/api/tasks", P), "reassign"));
        On(app, 2027, 1, 20);
        Assert.Equal(["Die verantwortliche Person ist nicht mehr im Präsidium."], All(await app.JsonAsync(Get, "/api/tasks", P), "reassign"));
        var people = (await app.JsonAsync(Get, "/api/tasks/people", P)).GetProperty("people").EnumerateArray().ToList();
        Assert.Null(S(people.Single(x => S(x, "name") == "Vera Vorlage"), "function"));
        Assert.Equal("Präsidentin", S(people.Single(x => S(x, "name") == "Paula Beispiel"), "function"));
    }

    [Fact]
    public async Task Only_people_with_a_linked_login_can_be_responsible()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        var people = await app.JsonAsync(Get, "/api/tasks/people", P);
        Assert.Equal(["Paula Beispiel", "Vera Vorlage", "Max Muster"], All(people.GetProperty("people"), "name"));
        Assert.Equal(["Otto Offline"], people.GetProperty("withoutLogin").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("Zugang", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, "/api/tasks", P, new { title = "X", dueOn = "2027-01-01", responsibleId = p.Otto.Id })));
    }

    [Fact]
    public async Task Wrong_input_gives_422_and_nothing_is_backdated()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        async Task<string> Refused(object body, string url = "/api/tasks", HttpMethod? method = null) => await OnboardingApp.ErrorAsync(await app.SendAsync(method ?? Post, url, P, body, "paula"));
        Assert.Contains("Aufgabe", await Refused(new { title = " ", dueOn = "2027-01-01", responsibleId = p.Max.Id }));
        Assert.Contains("fällig", await Refused(new { title = "X", responsibleId = p.Max.Id }));
        Assert.Contains("Vergangenheit", await Refused(new { title = "X", dueOn = "2026-12-11", responsibleId = p.Max.Id }));
        Assert.Contains("verantwortlich", await Refused(new { title = "X", dueOn = "2027-01-01" }));
        Assert.Contains("Beschluss nicht gefunden", await Refused(new { title = "X", dueOn = "2027-01-01", responsibleId = p.Max.Id, resolutionId = Guid.NewGuid() }));
        Assert.Contains("nicht gefunden", await Refused(new { text = "x", revision = 1 }, $"/api/tasks/{Guid.NewGuid()}/done"));
        Assert.Empty(await app.MailsAsync(TaskMails.AssignedKind));

        var url = $"/api/tasks/{Id(await CreateAsync(app, p.Max.Id))}";
        Assert.Contains("Grund", await Refused(new { text = " ", revision = 1 }, url + "/drop"));
        var dropped = await app.JsonAsync(Post, url + "/drop", P, new { text = "Nicht mehr nötig", revision = 1 }, "paula");
        Assert.Equal(("Dropped", "2026-12-12", "Paula Beispiel", "2028-12-12"), (S(dropped, "status"), S(dropped, "closedOn"), S(dropped, "closedBy"), S(dropped, "deletedFrom")));
        Assert.Contains("schon abgeschlossen", await Refused(new { text = "x", revision = 2 }, url + "/done"));
        // Of a closed task only the texts can be corrected.
        Assert.Contains("abgeschlossen", await Refused(new { title = "Halle", dueOn = "2027-05-01", closingText = "x", revision = 2 }, url, Put));
        Assert.Contains("abgeschlossen", await Refused(new { title = "Halle", responsibleId = p.Vera.Id, closingText = "x", revision = 2 }, url, Put));
        var corrected = await app.JsonAsync(Put, url, P, new { title = "Halle", closingText = "Entfällt", revision = 2 });
        Assert.Equal(("Halle", "Entfällt", "2026-12-12", "2027-03-31"), (S(corrected, "title"), S(corrected, "closingText"), S(corrected, "closedOn"), S(corrected, "dueOn")));
    }

    [Fact]
    public async Task Every_endpoint_checks_the_role()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        var id = Id(await CreateAsync(app, p.Vera.Id));
        var resolution = await ResolveAsync(app, "Frage");
        var body = new { title = "X", dueOn = "2027-01-01", responsibleId = p.Max.Id, revision = 1, text = "x" };
        (HttpMethod, string)[] praesidium =
        [
            (Get, "/api/tasks"), (Post, "/api/tasks"), (Put, $"/api/tasks/{id}"), (Post, $"/api/tasks/{id}/done"), (Post, $"/api/tasks/{id}/drop"),
            (Get, "/api/tasks/people"), (Get, "/api/tasks/agenda-suggestions"), (Get, "/api/tasks/questions"), (Post, $"/api/tasks/questions/{resolution}/no-task"),
        ];
        foreach (var (method, url) in praesidium)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(method, url, null, method == Get ? null : body)).StatusCode);
            // Vera is responsible for the task, but the Präsidium pages need the role.
            foreach (var role in new[] { "kassier", "rechnungspruefer", "mitglied", "admin" })
                Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(method, url, role, method == Get ? null : body, "vera")).StatusCode);
        }
        foreach (var role in new[] { P, "vizepraesident" })
            Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(Get, "/api/tasks", role)).StatusCode);

        var done = $"/api/me/tasks/{id}/done";
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(Get, "/api/me/tasks", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(Post, done, null, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Post, done, "mitglied", body, "unbekannt")).StatusCode);
        Assert.Empty((await app.JsonAsync(Get, "/api/me/tasks", "mitglied", sub: "unbekannt")).EnumerateArray());
        // Another member sees and closes nothing.
        Assert.Empty((await app.JsonAsync(Get, "/api/me/tasks", "mitglied", sub: "max")).EnumerateArray());
        Assert.Contains("nicht gefunden", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, done, "mitglied", body, "max")));
        Assert.Single((await app.JsonAsync(Get, "/api/me/tasks", "kassier", sub: "vera")).EnumerateArray());
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal((ClubTaskStatus.Open, 1), await db.Tasks.Select(t => new ValueTuple<ClubTaskStatus, int>(t.Status, t.Revision)).SingleAsync());
            Assert.Null((await db.TaskQuestions.SingleAsync()).Answer);
        });
    }

    [Fact]
    public async Task Parallel_workers_send_a_reminder_once_and_parallel_closing_counts_once()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        var ids = new List<Guid>();
        for (var i = 0; i < 4; i++) ids.Add(Id(await CreateAsync(app, p.Max.Id, "2027-01-20", $"Aufgabe {i}")));
        On(app, 2027, 1, 17);
        var sent = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => RunAsync<TaskReminderJob>(app))));
        Assert.Equal(4, sent.Sum());
        Assert.Equal(ids.Order(), (await app.MailsAsync(TaskMails.ReminderKind)).Select(m => m.RelatedId!.Value).Order());

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() =>
            app.SendAsync(Post, $"/api/tasks/{ids[0]}/{(i % 2 == 0 ? "done" : "drop")}", P, new { text = $"Antwort {i}", revision = 1 }))));
        Assert.Single(results, r => r.IsSuccessStatusCode);
        Assert.Equal(3, results.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity));

        // A change on top of a state somebody has not seen is refused.
        var url = $"/api/tasks/{ids[1]}";
        await app.JsonAsync(Put, url, P, new { title = "Neu", dueOn = "2027-01-25", revision = 1 });
        Assert.Contains("inzwischen geändert", await OnboardingApp.ErrorAsync(await app.SendAsync(Put, url, P, new { title = "Alt", dueOn = "2027-01-25", revision = 1 })));
        await app.InScopeAsync(async (_, db) => Assert.Null(await AuditChain.FirstBrokenAsync(db)));
    }

    [Fact]
    public async Task One_failing_reminder_does_not_stop_the_others()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        await CreateAsync(app, p.Vera.Id, "2027-01-20", "Ohne Adresse");
        await CreateAsync(app, p.Max.Id, "2027-01-20", "Mit Adresse");
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == p.Vera.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Email, "keine Adresse")));
        On(app, 2027, 1, 17);
        Assert.Equal(1, await RunAsync<TaskReminderJob>(app));
        // With a valid address the next run still sends it.
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == p.Vera.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Email, "vera@example.org")));
        On(app, 2027, 1, 18);
        Assert.Equal(1, await RunAsync<TaskReminderJob>(app));
    }

    [Fact]
    public async Task Closed_tasks_without_a_resolution_are_deleted_after_the_configured_period()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        await app.JsonAsync(Post, $"/api/tasks/{Id(await CreateAsync(app, p.Max.Id, title: "Einzeln"))}/done", P, new { revision = 1 });
        await app.JsonAsync(Post, $"/api/tasks/{Id(await CreateAsync(app, p.Max.Id, title: "Beschluss", resolutionId: await ResolveAsync(app, "Beschluss")))}/done", P, new { revision = 1 });
        await CreateAsync(app, p.Max.Id, title: "Offen");
        On(app, 2028, 12, 11);
        Assert.Equal(0, await RunAsync<TaskDeletionJob>(app));
        On(app, 2028, 12, 12);
        Assert.Equal(1, await RunAsync<TaskDeletionJob>(app));
        Assert.Equal(0, await RunAsync<TaskDeletionJob>(app));
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(["Beschluss", "Offen"], await db.Tasks.Select(t => t.Title).Order().ToListAsync());
            Assert.Equal(2, await db.OutboxMails.CountAsync());
            Assert.Equal(2, await db.SentMails.CountAsync());
            Assert.DoesNotContain("Einzeln", string.Concat(await db.AuditEntries.Select(a => a.Changes).ToListAsync()));
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }

    [Fact]
    public async Task The_period_is_a_setting()
    {
        await using var app = new OnboardingApp(pg);
        var s = await app.JsonAsync(Get, "/api/settings", P);
        Assert.Equal(24, s.GetProperty("tasks").GetProperty("retentionMonths").GetInt32());
        object With(int months) => new
        {
            name = "Testverein", iban = "AT611904300234573201", approvalThreshold = 100, feeCategories = s.GetProperty("feeCategories"), dunningLevels = s.GetProperty("dunningLevels"),
            mailTemplates = s.GetProperty("mailTemplates"), tasks = new { retentionMonths = months },
        };
        Assert.Contains("Aufgaben", await OnboardingApp.ErrorAsync(await app.SendAsync(Put, "/api/settings", P, With(0))));
        Assert.Equal(6, (await app.JsonAsync(Put, "/api/settings", P, With(6))).GetProperty("tasks").GetProperty("retentionMonths").GetInt32());
    }

    [Fact]
    public async Task A_person_gets_the_own_tasks_in_the_export_and_is_removed_from_them_by_the_erasure()
    {
        await using var app = new OnboardingApp(pg);
        var p = await SeedAsync(app);
        // Vera shares her address with Max.
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == p.Vera.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.Email, "max@example.org")));
        var open = Id(await CreateAsync(app, p.Max.Id, title: "Kassa übergeben"));
        var done = Id(await CreateAsync(app, p.Max.Id, title: "Zelt mit Otto Offline holen", note: "Schlüssel bei Paula Beispiel, Muster-Anhänger"));
        Assert.True((await app.SendAsync(Post, $"/api/me/tasks/{done}/done", "mitglied", new { text = "Mit Otto Offline geholt", revision = 1 }, "max")).IsSuccessStatusCode);
        var named = Id(await CreateAsync(app, p.Vera.Id, title: "Nachfolge suchen", note: "Nachfolge für Max Muster, nicht Max Musterlich"));
        // The self-service export goes out unread: no free texts, but a hint where to get them.
        var own = (await app.JsonAsync(Get, "/api/me/export", "mitglied", sub: "max")).GetProperty("further").GetProperty("tasks");
        Assert.Equal(["Kassa übergeben", "Zelt mit [andere Person] holen"], All(own, "title").Order());
        var ownDone = own.EnumerateArray().Single(t => S(t, "status") == "Done");
        Assert.Equal(("2027-03-31", "2026-12-12", TaskPersonalData.TextsOnRequest), (S(ownDone, "dueOn"), S(ownDone, "closedOn"), S(ownDone, "furtherTexts")));
        Assert.Null(S(own.EnumerateArray().Single(t => S(t, "status") == "Open"), "furtherTexts"));
        foreach (var t in own.EnumerateArray())
            Assert.DoesNotContain(t.EnumerateObject(), x => x.Name is "note" or "closingText" or "agendaItem");
        Assert.DoesNotContain(own.EnumerateArray().SelectMany(t => t.EnumerateObject()), x => x.Value.ToString() is var v && (v.Contains("geholt") || v.Contains("Anhänger") || v.Contains("Otto")));

        await app.InScopeAsync(async (_, db) =>
        {
            var m = await db.Members.SingleAsync(x => x.Id == p.Max.Id);
            (m.Status, m.ExitDate) = (MemberStatus.Left, new DateOnly(2026, 12, 12));
            await db.SaveChangesAsync();
        });

        async Task<string> RequestAsync(string kind)
        {
            var id = Id(await app.JsonAsync(Post, "/api/privacy/requests", P, new { kind, receivedOn = "2026-12-12", memberId = p.Max.Id }));
            await app.JsonAsync(Post, $"/api/privacy/requests/{id}/identity", P, new { method = "Rückfrage" });
            return $"/api/privacy/requests/{id}";
        }
        var access = await RequestAsync("Access");
        var tasks = (await app.JsonAsync(Get, access + "/export", P)).GetProperty("data").GetProperty("further").GetProperty("tasks");
        Assert.Equal(["Kassa übergeben", "Zelt mit [andere Person] holen"], All(tasks, "title").Order());
        var zelt = tasks.EnumerateArray().Single(t => S(t, "title") == "Zelt mit [andere Person] holen");
        Assert.Equal(("Mit [andere Person] geholt", "Schlüssel bei [andere Person], Muster-Anhänger"), (S(zelt, "closingText"), S(zelt, "note")));
        var hints = await app.JsonAsync(Get, access + "/hints", P);
        Assert.Contains("Nachfolge suchen", hints.GetProperty("unclear").ToString());
        Assert.True(B(hints, "taskTexts"));

        // An open request would block the erasure.
        Assert.True((await app.SendAsync(Post, access + "/answer", P, new { answeredOn = "2026-12-12", outcome = "Fulfilled", answer = "Beantwortet" })).IsSuccessStatusCode);

        var erasure = await RequestAsync("Erasure") + "/erasure";
        var preview = await app.JsonAsync(Get, erasure, P);
        Assert.Contains("Nachfolge suchen", preview.GetProperty("unclear").ToString());
        Assert.Contains("Aufgaben", S(preview, "answerText"));
        await app.JsonAsync(Post, erasure, P, new { member = true });

        await app.InScopeAsync(async (_, db) =>
        {
            var all = await db.Tasks.AsNoTracking().ToDictionaryAsync(t => t.Id);
            Assert.Null(all[open].ResponsibleId);
            Assert.Equal((null, null, "Anonymisiert"), (all[done].ResponsibleId, all[done].ClosedByMemberId, all[done].ClosedBy));
            Assert.Equal("Nachfolge für Anonymisiert, nicht Max Musterlich", all[named].Note);
            Assert.Equal(p.Vera.Id, all[named].ResponsibleId);
            // Only the mail that names the person or went to them is gone, not Vera's other mails.
            Assert.Empty(await db.OutboxMails.Where(o => o.Kind == TaskMails.AssignedKind).ToListAsync());
            Assert.DoesNotContain("max@example.org", await db.SentMails.Where(s => s.RelatedId == open || s.RelatedId == done).Select(s => s.To).ToListAsync());
            var audit = await db.AuditEntries.Where(a => a.Entity == nameof(ClubTask)).Select(a => a.Changes).ToListAsync();
            Assert.DoesNotContain(audit, c => c.Contains("Max") || c.Contains("Otto") || c.Contains("Kassa"));
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
        Assert.Equal("Es ist niemand verantwortlich.", S((await app.JsonAsync(Get, "/api/tasks?closed=false", P)).EnumerateArray().Single(t => Id(t) == open), "reassign"));
        On(app, 2027, 3, 31);
        Assert.Equal(1, await RunAsync<TaskReminderJob>(app)); // only Vera's
        Assert.DoesNotContain(app.Errors.Entries, e => e.Contains("reminder failed"));
    }

    [Fact]
    public async Task The_migration_adds_tasks_to_existing_data_without_asking_about_old_resolutions()
    {
        var csb = new Npgsql.NpgsqlConnectionStringBuilder(pg.Container.GetConnectionString()) { Database = "mt" + Guid.NewGuid().ToString("N") };
        await using var db = new VereinsDb(new DbContextOptionsBuilder<VereinsDb>().UseNpgsql(csb.ConnectionString).UseSnakeCaseNamingConvention().Options);
        await db.GetService<IMigrator>().MigrateAsync("20261212131435_DataProtection");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO club_settings (id, name, iban, approval_threshold, fee_categories, dunning_levels, mail_templates, updated_at, updated_by)
            VALUES ({ClubSettings.SingletonId}, 'Testverein', 'AT611904300234573201', 100, '[]', '[]', {"{}"}, now(), 'tester');
            """);
        await db.Database.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await db.TaskQuestions.CountAsync());
        Assert.Equal(0, await db.Tasks.CountAsync());
        var row = await db.ClubSettings.SingleAsync();
        Assert.Equal("", row.Tasks);
        var club = new ClubOptions { Tasks = new() { RetentionMonths = 12 } };
        row.ApplyTo(club);
        Assert.Equal(12, club.Tasks.RetentionMonths);
    }
}
