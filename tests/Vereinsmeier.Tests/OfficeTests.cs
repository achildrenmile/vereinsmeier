using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Tests;

public class OfficeRuleTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);

    private static OfficeTerm Term(DateOnly start, DateOnly plannedEnd, DateOnly? ended = null, DateOnly? resigned = null, Guid? member = null) => new()
    {
        MemberId = member ?? Guid.NewGuid(), Function = "Präsident", AppointedOn = start, StartsOn = start, PlannedEnd = plannedEnd, EndedOn = ended, ResignationReceivedOn = resigned,
    };

    [Fact]
    public void A_function_is_held_until_somebody_records_the_end()
    {
        var t = Term(new(2020, 3, 1), new(2025, 3, 1));
        Assert.False(OfficeRules.HoldsOn(t, new(2020, 2, 29)));
        Assert.True(OfficeRules.HoldsOn(t, new(2020, 3, 1)));
        Assert.True(OfficeRules.HoldsOn(t, Today));
        Assert.True(OfficeRules.Expired(t, Today));
        Assert.False(OfficeRules.Expired(t, new(2025, 3, 1)));
        t.EndedOn = new(2026, 5, 1);
        Assert.True(OfficeRules.HoldsOn(t, new(2026, 4, 30)));
        Assert.False(OfficeRules.HoldsOn(t, new(2026, 5, 1)));
        // At the start of the day of the handover the old holder is still in office.
        Assert.True(OfficeRules.HeldBefore(t, new(2026, 5, 1)));
        Assert.False(OfficeRules.HeldBefore(Term(new(2026, 5, 1), new(2031, 5, 1)), new(2026, 5, 1)));
    }

    [Fact]
    public void Seats_are_counted_for_every_day_of_the_term()
    {
        var expired = Term(new(2020, 3, 1), new(2025, 3, 1));
        Assert.True(OfficeRules.SeatsTaken(Term(Today, new(2031, 12, 12)), [expired], 1, Today));
        Assert.False(OfficeRules.SeatsTaken(Term(Today, new(2031, 12, 12)), [expired], 2, Today));
        Assert.False(OfficeRules.SeatsTaken(Term(Today, new(2031, 12, 12)), [Term(new(2020, 3, 1), new(2025, 3, 1), ended: Today)], 1, Today));
        // Two terms one after the other take one seat, not two.
        OfficeTerm[] chain = [Term(new(2010, 1, 1), new(2015, 1, 1), ended: new(2015, 1, 1)), Term(new(2015, 1, 1), new(2020, 1, 1), ended: new(2020, 1, 1))];
        Assert.False(OfficeRules.SeatsTaken(Term(new(2012, 1, 1), new(2018, 1, 1), ended: new(2018, 1, 1)), chain, 2, Today));
        Assert.True(OfficeRules.SeatsTaken(Term(new(2012, 1, 1), new(2018, 1, 1), ended: new(2018, 1, 1)), chain, 1, Today));
    }

    [Fact]
    public void Elections_are_needed_for_vacant_ending_and_resigned_functions()
    {
        var until = Today.AddDays(120);
        var running = Term(new(2025, 1, 1), new(2030, 1, 1));
        Assert.Equal(1, OfficeRules.ToElect([], 1, Today, until));
        Assert.Equal(0, OfficeRules.ToElect([running], 1, Today, until));
        Assert.Equal(1, OfficeRules.ToElect([Term(new(2022, 1, 1), new(2027, 1, 1))], 1, Today, until));
        Assert.Equal(1, OfficeRules.ToElect([Term(new(2025, 1, 1), new(2030, 1, 1), resigned: Today)], 1, Today, until));
        // A successor is already recorded.
        Assert.Equal(0, OfficeRules.ToElect([Term(new(2022, 1, 1), new(2027, 1, 1), ended: new(2027, 1, 1)), Term(new(2027, 1, 1), new(2032, 1, 1))], 1, Today, until));
        // Of two holders one goes; an empty second seat is no reason for an election.
        Assert.Equal(1, OfficeRules.ToElect([running, Term(new(2022, 1, 1), new(2027, 1, 1))], 2, Today, until));
        Assert.Equal(0, OfficeRules.ToElect([running], 2, Today, until));
    }

    [Theory]
    [InlineData("2027-04-10", "2027-05-08")]
    [InlineData("2027-01-31", "2027-02-28")]
    [InlineData("2028-01-31", "2028-02-28")] // leap year
    [InlineData("2028-02-01", "2028-02-29")]
    [InlineData("2027-02-28", "2027-03-28")]
    [InlineData("2027-12-31", "2028-01-28")]
    public void Four_weeks_are_28_days(string on, string due) => Assert.Equal(DateOnly.Parse(due), AuthorityDeadlines.Due(DateOnly.Parse(on)));

    [Fact]
    public void Reminders_come_after_14_days_and_7_days_before_the_deadline()
    {
        var on = new DateOnly(2027, 4, 10);
        var r = new AuthorityReport { EventOn = on, DueOn = AuthorityDeadlines.Due(on) };
        Assert.False(AuthorityDeadlines.FirstReminderDue(r, new(2027, 4, 23)));
        Assert.True(AuthorityDeadlines.FirstReminderDue(r, new(2027, 4, 24)));
        Assert.False(AuthorityDeadlines.SecondReminderDue(r, new(2027, 4, 30)));
        Assert.True(AuthorityDeadlines.SecondReminderDue(r, new(2027, 5, 1)));
        Assert.False(AuthorityDeadlines.Overdue(r, new(2027, 5, 8)));
        Assert.True(AuthorityDeadlines.Overdue(r, new(2027, 5, 9)));
        Assert.Null(AuthorityDeadlines.DueFor(AuthorityReportKind.Statutes, on));
        Assert.Null(AuthorityDeadlines.DueFor(AuthorityReportKind.Departure, on));
    }

    [Fact]
    public void Several_functions_are_found_one_by_one()
    {
        Assert.True(OfficeFunctions.Has("Präsident, Kassier", "kassier"));
        Assert.False(OfficeFunctions.Has("Vizepräsident", "Präsident"));
        Assert.False(OfficeFunctions.Has(null, "Präsident"));
        Assert.Null(OfficeFunctions.Join([]));
        Assert.Empty(OfficeFunctions.Validate(new()));
        Assert.NotEmpty(OfficeFunctions.Validate(new() { Functions = [new() { Name = "Präsident, Kassier" }] }));
        Assert.NotEmpty(OfficeFunctions.Validate(new() { AssemblyYears = 6 }));
        Assert.NotEmpty(OfficeFunctions.Validate(new() { Functions = [new() { Name = "Präsident", Role = "admin" }] }));
    }
}

/// <summary>UC-G-01 and UC-G-02 through the API. Today is 12 December 2026; all persons are invented.</summary>
[Trait("Category", "Integration")]
public class OfficeApiTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post, Put = HttpMethod.Put, Delete = HttpMethod.Delete;

    private static Task<Guid> ResolutionAsync(OnboardingApp app, ResolutionBody body = ResolutionBody.GeneralAssembly, DateOnly? date = null, bool adopted = true, string title = "Wahl") =>
        app.InScopeAsync(async (_, db) =>
        {
            var r = new Resolution
            {
                Body = body, Date = date ?? ClubTime.Date(app.Clock.Now), Title = title, Yes = 3, Number = await db.Resolutions.CountAsync() + 1,
                Outcome = adopted ? ResolutionOutcome.Adopted : ResolutionOutcome.Rejected,
            };
            db.Resolutions.Add(r);
            await db.SaveChangesAsync();
            return r.Id;
        });

    private static async Task<Member> MemberAsync(OnboardingApp app, int number, string first, string? function = null, string? sub = null)
    {
        var m = OnboardingApp.Member(number, first, "Musterfrau", first.ToLowerInvariant() + "@example.org");
        (m.Type, m.PraesidiumFunction, m.BirthDate, m.Street, m.PostalCode, m.City) = (MemberType.Ordinary, function, new(1980, 5, 4), "Testgasse 1", "9999", "Musterort");
        await app.InScopeAsync((_, db) =>
        {
            db.Members.Add(m);
            if (sub is not null)
                db.AccountLinks.Add(new AccountLink { Subject = sub, Username = sub, Email = m.Email, MemberId = m.Id, Status = LinkStatus.Confirmed, RequestedAt = app.Clock.Now });
            return db.SaveChangesAsync();
        });
        return m;
    }

    private static OfficeTermInput Input(Guid member, Guid? resolution, string function = "Präsident", DateOnly? start = null) =>
        new(member, function, OfficeAppointment.Elected, resolution, false, null, start ?? new(2026, 12, 12), (start ?? new(2026, 12, 12)).AddYears(5));

    private static async Task<Guid> CreateAsync(OnboardingApp app, OfficeTermInput input) => (await app.JsonAsync(Post, "/api/offices", P, input)).GetProperty("id").GetGuid();

    private static async Task RefusedAsync(OnboardingApp app, HttpMethod method, string url, object? body, string part) =>
        Assert.Contains(part, await OnboardingApp.ErrorAsync(await app.SendAsync(method, url, P, body)));

    private static async Task OkAsync(OnboardingApp app, HttpMethod method, string url, object? body = null)
    {
        var res = await app.SendAsync(method, url, P, body);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> TermAsync(OnboardingApp app, Guid id) =>
        (await app.JsonAsync(Get, "/api/offices", P)).GetProperty("terms").EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == id);

    private static async Task<List<string>> WarningsAsync(OnboardingApp app) =>
        (await app.JsonAsync(Get, "/api/offices", P)).GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();

    private static async Task<List<JsonElement>> ReportsAsync(OnboardingApp app) => (await app.JsonAsync(Get, "/api/authority-reports", P)).GetProperty("reports").EnumerateArray().ToList();

    private static Task<string?> FunctionAsync(OnboardingApp app, Guid member) =>
        app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == member).Select(m => m.PraesidiumFunction).SingleAsync());

    private static Task<int> RunAsync<T>(OnboardingApp app) where T : IDailyMemberJob =>
        app.InScopeAsync((sp, _) => sp.GetServices<IDailyMemberJob>().OfType<T>().Single().RunAsync());

    /// <summary>Stores a term without the checks, e.g. one that lies in the past.</summary>
    private static Task<OfficeTerm> StoreAsync(OnboardingApp app, Guid member, Action<OfficeTerm>? change = null) => app.InScopeAsync(async (sp, db) =>
    {
        var t = new OfficeTerm
        {
            MemberId = member, Function = "Präsident", RecordedLater = true, AppointedOn = new(2024, 1, 10), StartsOn = new(2024, 1, 10), PlannedEnd = new(2029, 1, 10), RecordedAt = app.Clock.Now,
        };
        change?.Invoke(t);
        db.OfficeTerms.Add(t);
        await db.SaveChangesAsync();
        await sp.GetRequiredService<OfficeDirectory>().SyncAsync();
        await db.SaveChangesAsync();
        return t;
    });

    [Fact]
    public async Task Election_takes_its_date_from_the_resolution_and_sets_the_function()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await MemberAsync(app, 1, "Anna");
        var election = await ResolutionAsync(app);
        await RefusedAsync(app, Post, "/api/offices", Input(anna.Id, election, start: new(2026, 12, 11)), "nicht vor der Bestellung");
        await RefusedAsync(app, Post, "/api/offices", Input(anna.Id, null), "Beschluss der Bestellung");
        await RefusedAsync(app, Post, "/api/offices", Input(anna.Id, await ResolutionAsync(app, adopted: false)), "angenommenen Beschluss");
        await RefusedAsync(app, Post, "/api/offices", Input(anna.Id, await ResolutionAsync(app, ResolutionBody.Praesidium)), "Generalversammlung");
        await RefusedAsync(app, Post, "/api/offices", Input(anna.Id, election) with { Appointment = OfficeAppointment.Coopted }, "Präsidiumsbeschluss");
        await RefusedAsync(app, Post, "/api/offices", Input(anna.Id, election, "Obfrau"), "gibt es in den Einstellungen nicht");
        await RefusedAsync(app, Post, "/api/offices", Input(anna.Id, election) with { PlannedEnd = new(2033, 1, 1) }, "länger als");

        var id = await CreateAsync(app, Input(anna.Id, election));
        var t = await TermAsync(app, id);
        Assert.Equal(("2026-12-12", "Current", "grant"), (t.GetProperty("appointedOn").GetString(), t.GetProperty("state").GetString(), t.GetProperty("roleSuggestion").GetString()));
        Assert.Equal("Präsident", await FunctionAsync(app, anna.Id));
        Assert.Contains(await WarningsAsync(app), w => w.Contains("nur eine Person") && w.Contains("§ 5 Abs. 3"));

        // A later start: in office only from that day on.
        var bert = await MemberAsync(app, 2, "Bert");
        await CreateAsync(app, Input(bert.Id, election, "Kassier", new(2027, 1, 1)));
        Assert.Null(await FunctionAsync(app, bert.Id));
        app.Clock.Now = new(2026, 12, 31, 23, 30, 0, TimeSpan.Zero); // already 1 January in Austria
        Assert.Equal(1, await RunAsync<OfficeSyncJob>(app));
        Assert.Equal("Kassier", await FunctionAsync(app, bert.Id));
        Assert.Equal(0, await RunAsync<OfficeSyncJob>(app));
        Assert.DoesNotContain(app.Errors.Entries, e => !e.Contains("connection to database"));
    }

    [Fact]
    public async Task Re_election_adds_a_term_and_keeps_the_old_one()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await MemberAsync(app, 1, "Anna");
        var old = await StoreAsync(app, anna.Id, t => (t.AppointedOn, t.StartsOn, t.PlannedEnd) = (new(2021, 12, 1), new(2021, 12, 1), new(2026, 12, 1)));
        var input = Input(anna.Id, await ResolutionAsync(app));
        await RefusedAsync(app, Post, "/api/offices", input, "in diesem Zeitraum bereits");
        var id = await CreateAsync(app, input with { EndsTermIds = [old.Id] });
        var before = await TermAsync(app, old.Id);
        Assert.Equal(("2026-12-12", "EndOfTerm", "Ended"), (before.GetProperty("endedOn").GetString(), before.GetProperty("endReason").GetString(), before.GetProperty("state").GetString()));
        Assert.Equal("Current", (await TermAsync(app, id)).GetProperty("state").GetString());
        // A re-election is reported as well.
        var report = Assert.Single(await ReportsAsync(app));
        Assert.Equal(("Representative", "2027-01-09"), (report.GetProperty("kind").GetString(), report.GetProperty("dueOn").GetString()));
    }

    [Fact]
    public async Task Taken_function_second_seat_and_auditors()
    {
        await using var app = new OnboardingApp(pg);
        var (anna, bert, cora) = (await MemberAsync(app, 1, "Anna"), await MemberAsync(app, 2, "Bert"), await MemberAsync(app, 3, "Cora"));
        var election = await ResolutionAsync(app);
        await CreateAsync(app, Input(anna.Id, election));
        await RefusedAsync(app, Post, "/api/offices", Input(bert.Id, election), "bereits besetzt");
        var check = await app.JsonAsync(Post, "/api/offices/check", P, Input(anna.Id, election, "Kassier"));
        Assert.Contains("auch die Funktion", check.GetProperty("warnings")[0].GetString());
        await CreateAsync(app, Input(anna.Id, election, "Kassier") with { ConfirmWarnings = true });
        Assert.Equal("Präsident, Kassier", await FunctionAsync(app, anna.Id));
        // The casting vote is found although the person has two functions.
        Assert.Equal(anna.Id, await app.InScopeAsync(async (sp, _) =>
        {
            var s = sp.GetRequiredService<ResolutionService>();
            return s.Chair(await s.PraesidiumAsync())!.Id;
        }));

        await app.InScopeAsync((_, db) =>
        {
            db.AuditorTerms.Add(new AuditorTerm { MemberId = cora.Id, AppointedOn = new(2026, 1, 1), StartsOn = new(2026, 1, 1), PlannedEnd = new(2031, 1, 1), FirstFiscalYear = 2026, LastFiscalYear = 2030 });
            return db.SaveChangesAsync();
        });
        await RefusedAsync(app, Post, "/api/offices", Input(cora.Id, election, "Schriftführer"), "Rechnungsprüfer/in");
        // The other way round, also before the term starts.
        await CreateAsync(app, Input(bert.Id, election, "Schriftführer", new(2027, 2, 1)));
        await RefusedAsync(app, Post, "/api/auditors", new AuditorTermInput(bert.Id, null, null, AuditorAppointment.Elected, election, false, null,
            new(2026, 12, 12), new(2031, 12, 12), 2026, 2030, ConfirmedIndependence: true), "bestellt (ab 01.02.2027)");
    }

    [Fact]
    public async Task Coopted_person_needs_the_confirmation_of_the_general_assembly()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await MemberAsync(app, 1, "Anna");
        var id = await CreateAsync(app, Input(anna.Id, await ResolutionAsync(app, ResolutionBody.Praesidium)) with { Appointment = OfficeAppointment.Coopted });
        Assert.True((await TermAsync(app, id)).GetProperty("confirmationOpen").GetBoolean());
        Assert.Contains(await WarningsAsync(app), w => w.Contains("Bestätigung durch Generalversammlung offen"));
        var agenda = await app.JsonAsync(Get, "/api/offices/agenda-suggestions?on=2027-04-10", P);
        Assert.Contains(agenda.EnumerateArray(), a => a.GetProperty("text").GetString() == "Bestätigung der Kooptierung von Anna Musterfrau als Präsident");

        await app.InScopeAsync((_, db) =>
        {
            db.Meetings.Add(new Meeting { Body = ResolutionBody.GeneralAssembly, StartsAt = app.Clock.Now.AddDays(60) });
            return db.SaveChangesAsync();
        });
        Assert.Equal(1, await RunAsync<OfficeReminderJob>(app));
        var mail = Assert.Single(await app.MailsAsync(OfficeReminderJob.TermKind));
        Assert.DoesNotContain("Anna", mail.Subject);
        Assert.Contains("Anna Musterfrau", mail.Body);
        Assert.Equal(0, await RunAsync<OfficeReminderJob>(app));

        await RefusedAsync(app, Post, $"/api/offices/{id}/confirm", new { resolutionId = await ResolutionAsync(app, ResolutionBody.Praesidium) }, "Generalversammlung");
        await RefusedAsync(app, Post, $"/api/offices/{id}/confirm", new { resolutionId = await ResolutionAsync(app, date: new(2026, 5, 1)) }, "älter als die Kooptierung");
        await OkAsync(app, Post, $"/api/offices/{id}/confirm", new { resolutionId = await ResolutionAsync(app) });
        Assert.False((await TermAsync(app, id)).GetProperty("confirmationOpen").GetBoolean());
    }

    [Fact]
    public async Task Resignation_lasts_until_there_is_a_successor()
    {
        await using var app = new OnboardingApp(pg);
        var (anna, bert) = (await MemberAsync(app, 1, "Anna"), await MemberAsync(app, 2, "Bert"));
        var term = await StoreAsync(app, anna.Id);
        await RefusedAsync(app, Post, $"/api/offices/{term.Id}/resign", new { receivedOn = "2026-12-13" }, "Zukunft");
        await RefusedAsync(app, Post, $"/api/offices/{term.Id}/resign", new { receivedOn = "2026-12-10", effectiveOn = "2026-12-31" }, "erst mit der Nachfolge");
        await OkAsync(app, Post, $"/api/offices/{term.Id}/resign", new { receivedOn = "2026-12-10", note = "Umzug" });
        Assert.Equal("Resigned", (await TermAsync(app, term.Id)).GetProperty("state").GetString());
        Assert.Equal("Präsident", await FunctionAsync(app, anna.Id));
        Assert.Contains((await app.JsonAsync(Get, "/api/offices/agenda-suggestions", P)).EnumerateArray(), a => a.GetProperty("text").GetString() == "Wahl: Präsident");

        await CreateAsync(app, Input(bert.Id, await ResolutionAsync(app)) with { EndsTermIds = [term.Id] });
        var ended = await TermAsync(app, term.Id);
        Assert.Equal(("Ended", "Resignation", "withdraw"), (ended.GetProperty("state").GetString(), ended.GetProperty("endReason").GetString(), ended.GetProperty("roleSuggestion").GetString()));
        Assert.Null(await FunctionAsync(app, anna.Id));
        // With a successor there is no departure to report, and the seat is taken again.
        Assert.Equal(JsonValueKind.Null, ended.GetProperty("canReport").ValueKind);
        await RefusedAsync(app, Post, $"/api/offices/{term.Id}/undo-end", null, "bereits besetzt");
        await OkAsync(app, Post, $"/api/offices/{term.Id}/role-withdrawn");
        Assert.Equal(JsonValueKind.Null, (await TermAsync(app, term.Id)).GetProperty("roleSuggestion").ValueKind);
    }

    [Fact]
    public async Task Resignation_with_an_effective_date_if_the_statutes_allow_it()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await MemberAsync(app, 1, "Anna");
        var term = await StoreAsync(app, anna.Id);
        await SaveOfficesAsync(app, new() { ResignationNeedsSuccessor = false });
        await RefusedAsync(app, Post, $"/api/offices/{term.Id}/resign", new { receivedOn = "2026-12-10" }, "ab wann");
        await RefusedAsync(app, Post, $"/api/offices/{term.Id}/resign", new { receivedOn = "2026-12-10", effectiveOn = "2026-12-20" }, "niemand mehr");
        await OkAsync(app, Post, $"/api/offices/{term.Id}/resign", new { receivedOn = "2026-12-10", effectiveOn = "2026-12-20", confirmWarnings = true });
        Assert.Equal("Präsident", await FunctionAsync(app, anna.Id));
        app.Clock.Now = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
        await RunAsync<OfficeSyncJob>(app);
        Assert.Null(await FunctionAsync(app, anna.Id));
    }

    [Fact]
    public async Task Nothing_ends_on_its_own_and_an_end_is_recorded_by_a_person()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await MemberAsync(app, 1, "Anna");
        var term = await StoreAsync(app, anna.Id, t => t.PlannedEnd = new(2026, 12, 31));
        Assert.Equal(1, await RunAsync<OfficeReminderJob>(app));
        app.Clock.Now = new(2027, 1, 5, 9, 0, 0, TimeSpan.Zero);
        await RunAsync<OfficeSyncJob>(app);
        var t = await TermAsync(app, term.Id);
        Assert.Equal("Expired", t.GetProperty("state").GetString());
        Assert.NotEqual("withdraw", t.GetProperty("roleSuggestion").GetString());
        Assert.Equal("Präsident", await FunctionAsync(app, anna.Id));
        var shown = await app.JsonAsync(Get, "/api/offices/warnings", P);
        Assert.Contains(shown.GetProperty("offices").EnumerateArray(), w => w.GetString()!.Contains("seit 31.12.2026 abgelaufen"));

        var url = $"/api/offices/{term.Id}/end";
        await RefusedAsync(app, Post, url, new { endedOn = "2027-01-06", reason = "EndOfTerm" }, "Zukunft");
        await RefusedAsync(app, Post, url, new { endedOn = "2027-01-05", reason = "Removal" }, "angenommenen Beschluss");
        await RefusedAsync(app, Post, url, new { endedOn = "2027-01-05", reason = "Resignation" }, "zuerst den Rücktritt");
        await RefusedAsync(app, Post, url, new { endedOn = "2027-01-05", reason = "Death" }, "mindestens zwei");
        await OkAsync(app, Post, url, new { endedOn = "2027-01-05", reason = "Death", confirmWarnings = true });
        Assert.Null(await FunctionAsync(app, anna.Id));
        Assert.Equal("Departure", (await TermAsync(app, term.Id)).GetProperty("canReport").GetString());
        await OkAsync(app, Post, "/api/authority-reports", new { kind = "Departure", officeTermId = term.Id });
        var report = Assert.Single(await ReportsAsync(app));
        Assert.True(report.GetProperty("voluntary").GetBoolean());
        Assert.Equal(JsonValueKind.Null, report.GetProperty("dueOn").ValueKind);

        await OkAsync(app, Post, $"/api/offices/{term.Id}/undo-end");
        Assert.Equal("Präsident", await FunctionAsync(app, anna.Id));
        Assert.Empty(await ReportsAsync(app));
    }

    [Fact]
    public async Task Recorded_later_keeps_the_real_dates_and_only_before_the_register()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await MemberAsync(app, 1, "Anna", "Präsident, Kassier");
        await ResolutionAsync(app, date: new(2026, 6, 1));
        Assert.Equal("Präsident, Kassier", (await app.JsonAsync(Get, "/api/offices", P)).GetProperty("unrecorded")[0].GetProperty("function").GetString());
        var input = new OfficeTermInput(anna.Id, "Präsident", OfficeAppointment.Elected, null, true, null, new(2023, 4, 1), new(2028, 4, 1));
        await RefusedAsync(app, Post, "/api/offices", input, "tatsächliche Datum");
        await RefusedAsync(app, Post, "/api/offices", input with { AppointedOn = new(2026, 6, 1), StartsOn = new(2026, 6, 1), PlannedEnd = new(2031, 6, 1) }, "Beschlussregister");
        var id = await CreateAsync(app, input with { AppointedOn = new(2023, 3, 20) });
        var t = await TermAsync(app, id);
        Assert.Equal(("2023-03-20", true, "Representative"), (t.GetProperty("appointedOn").GetString(), t.GetProperty("recordedLater").GetBoolean(), t.GetProperty("canReport").GetString()));
        Assert.Empty(await ReportsAsync(app));
        Assert.Equal("Präsident", await FunctionAsync(app, anna.Id));

        // Club history: an earlier holder who left years ago. It changes nothing today.
        var dora = await MemberAsync(app, 2, "Dora");
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == dora.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MemberStatus.Left)));
        var past = await CreateAsync(app, new(dora.Id, "Präsident", OfficeAppointment.Elected, null, true, new(2018, 3, 1), new(2018, 3, 1), new(2023, 3, 1), EndedOn: new(2023, 3, 1), EndReason: OfficeEndReason.EndOfTerm));
        Assert.Equal(JsonValueKind.Null, (await TermAsync(app, past)).GetProperty("roleSuggestion").ValueKind);
    }

    [Fact]
    public async Task General_assembly_is_due_after_the_configured_years()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await MemberAsync(app, 1, "Anna");
        await StoreAsync(app, anna.Id, t => (t.AppointedOn, t.StartsOn, t.PlannedEnd) = (new(2022, 2, 28), new(2022, 2, 28), new(2028, 2, 28)));
        Assert.Contains(await WarningsAsync(app), w => w.Contains("bis 28.02.2027 fällig"));
        Assert.Equal(1, await RunAsync<OfficeReminderJob>(app));
        Assert.Equal("Erinnerung: Generalversammlung einberufen", Assert.Single(await app.MailsAsync(OfficeReminderJob.AssemblyKind)).Subject);
        Assert.Equal(0, await RunAsync<OfficeReminderJob>(app));
        await app.InScopeAsync((_, db) =>
        {
            db.Meetings.Add(new Meeting { Body = ResolutionBody.GeneralAssembly, StartsAt = app.Clock.Now.AddDays(60) });
            return db.SaveChangesAsync();
        });
        Assert.DoesNotContain(await WarningsAsync(app), w => w.Contains("Generalversammlung war am"));
    }

    [Fact]
    public async Task Two_people_cannot_fill_the_same_seat_or_close_a_report_twice()
    {
        await using var app = new OnboardingApp(pg);
        var (anna, bert) = (await MemberAsync(app, 1, "Anna"), await MemberAsync(app, 2, "Bert"));
        var election = await ResolutionAsync(app);
        var results = await Task.WhenAll(new[] { anna, bert }.Select(m => app.SendAsync(Post, "/api/offices", P, Input(m.Id, election))));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.UnprocessableEntity], results.Select(r => r.StatusCode).Order());
        Assert.Equal(1, await app.InScopeAsync((_, db) => db.OfficeTerms.CountAsync()));
        Assert.Equal(1, await app.InScopeAsync((_, db) => db.Members.CountAsync(m => m.PraesidiumFunction != null)));

        var report = Assert.Single(await ReportsAsync(app)).GetProperty("id").GetGuid();
        var closed = await Task.WhenAll(app.SendAsync(Post, $"/api/authority-reports/{report}/done", P, new { reportedOn = "2026-12-12", channel = "Online", missingSupplied = true }),
            app.SendAsync(Post, $"/api/authority-reports/{report}/not-needed", P, new { reason = "doppelt" }));
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.UnprocessableEntity], closed.Select(r => r.StatusCode).Order());
        Assert.DoesNotContain(app.Errors.Entries, e => !e.Contains("connection to database"));
    }

    [Fact]
    public async Task Report_names_missing_details_and_forgets_them_when_done()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await MemberAsync(app, 1, "Anna");
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == anna.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.City, (string?)null)));
        await CreateAsync(app, Input(anna.Id, await ResolutionAsync(app)));
        var report = Assert.Single(await ReportsAsync(app));
        var url = $"/api/authority-reports/{report.GetProperty("id").GetGuid()}";
        Assert.Equal(["Geburtsort", "Zustellanschrift"], report.GetProperty("missing").EnumerateArray().Select(x => x.GetString()));
        Assert.StartsWith("ENTWURF – unvollständig, es fehlt: Geburtsort, Zustellanschrift", (await app.JsonAsync(Get, url + "/text", P)).GetProperty("text").GetString());
        await RefusedAsync(app, Post, url + "/done", new { reportedOn = "2026-12-12", channel = "Online" }, "Geburtsort");

        await OkAsync(app, Put, url + "/details", new { birthPlace = "Geheimstadt", address = "Verstecktweg 7\n9999 Musterort" });
        var text = (await app.JsonAsync(Get, url + "/text", P)).GetProperty("text").GetString()!;
        Assert.DoesNotContain("ENTWURF", text);
        foreach (var part in new[] { "Statutengemäße Funktion: Präsident", "Anna Musterfrau", "Geburtsdatum: 04.05.1980", "Geburtsort: Geheimstadt", "Verstecktweg 7, 9999 Musterort", "Beginn der Vertretungsbefugnis: 12.12.2026" })
            Assert.Contains(part, text);
        var pdf = await app.SendAsync(Get, url + "/report.pdf", P);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        await RefusedAsync(app, Post, url + "/done", new { reportedOn = "2026-12-11", channel = "Email" }, "nicht vor dem 12.12.2026");
        await RefusedAsync(app, Post, url + "/done", new { reportedOn = "2026-12-13", channel = "Email" }, "Zukunft");
        await RefusedAsync(app, Post, url + "/not-needed", new { reason = " " }, "Begründung");
        await OkAsync(app, Post, url + "/done", new { reportedOn = "2026-12-12", channel = "Email", confirmation = "GZ 1" });

        await app.InScopeAsync(async (_, db) =>
        {
            var r = await db.AuthorityReports.SingleAsync();
            Assert.Equal((null, null, null, "Anna Musterfrau", "Präsident"), (r.BirthPlace, r.BirthDate, r.Address, r.PersonName, r.Function));
            var audit = string.Join("\n", await db.AuditEntries.Where(a => a.Entity == nameof(AuthorityReport)).Select(a => a.Changes).ToListAsync());
            Assert.Contains("BirthPlace", audit);
            foreach (var secret in new[] { "Geheimstadt", "Verstecktweg", "Musterfrau", "GZ 1" }) Assert.DoesNotContain(secret, audit);
        });
        await RefusedAsync(app, Get, url + "/text", null, "gelöscht");
        await OkAsync(app, Post, url + "/reopen");
        Assert.Contains("Geburtsort", Assert.Single(await ReportsAsync(app)).GetProperty("missing").EnumerateArray().Select(x => x.GetString()));
        // A reported term stays in the history.
        await OkAsync(app, Post, url + "/done", new { reportedOn = "2026-12-12", channel = "Post", missingSupplied = true });
        var term = (await app.JsonAsync(Get, "/api/offices", P)).GetProperty("terms")[0].GetProperty("id").GetGuid();
        await RefusedAsync(app, Delete, $"/api/offices/{term}", null, "schon gemeldet");
    }

    [Fact]
    public async Task Appointment_on_10_April_is_due_on_8_May_with_two_reminders()
    {
        await using var app = new OnboardingApp(pg);
        app.Clock.Now = new(2027, 4, 10, 18, 0, 0, TimeSpan.Zero);
        var anna = await MemberAsync(app, 1, "Anna");
        await CreateAsync(app, Input(anna.Id, await ResolutionAsync(app), start: new(2027, 4, 10)));
        Assert.Equal("2027-05-08", Assert.Single(await ReportsAsync(app)).GetProperty("dueOn").GetString());
        foreach (var (day, sent) in new[] { (23, 0), (24, 1), (25, 0), (30, 0), (31, 1), (40, 0) })
        {
            app.Clock.Now = new DateTimeOffset(2027, 4, 1, 9, 0, 0, TimeSpan.Zero).AddDays(day - 1);
            Assert.Equal(sent, await RunAsync<AuthorityReportReminderJob>(app));
        }
        var shown = await app.JsonAsync(Get, "/api/offices/warnings", P); // 10 May
        Assert.Contains(shown.GetProperty("reports").EnumerateArray(), w => w.GetString()!.Contains("am 08.05.2027 abgelaufen"));
        Assert.All(await app.MailsAsync(AuthorityReportReminderJob.Kind), m => Assert.DoesNotContain("Anna", m.Subject + m.Body));
    }

    [Fact]
    public async Task Changed_service_address_and_statutes_open_a_report()
    {
        await using var app = new OnboardingApp(pg);
        await OkAsync(app, Put, "/api/authority-reports/service-address", new { address = "Altgasse 1\n9999 Musterort" });
        Assert.Empty(await ReportsAsync(app));
        await RefusedAsync(app, Put, "/api/authority-reports/service-address", new { address = "Neugasse 2\n9999 Musterort" }, "seit wann");
        await RefusedAsync(app, Put, "/api/authority-reports/service-address", new { address = "Neugasse 2\n9999 Musterort", validFrom = "2026-12-13" }, "Zukunft");
        await OkAsync(app, Put, "/api/authority-reports/service-address", new { address = "Neugasse 2\n9999 Musterort", validFrom = "2026-12-01" });
        var report = Assert.Single(await ReportsAsync(app));
        Assert.Equal(("ServiceAddress", "2026-12-29"), (report.GetProperty("kind").GetString(), report.GetProperty("dueOn").GetString()));
        Assert.Contains("Neugasse 2", (await app.JsonAsync(Get, $"/api/authority-reports/{report.GetProperty("id").GetGuid()}/text", P)).GetProperty("text").GetString());
        Assert.DoesNotContain("gasse", string.Join("", await app.InScopeAsync((_, db) => db.AuditEntries.Select(a => a.Changes).ToListAsync())));

        // The flag at the resolution creates the report; a title alone is only a hint.
        await RefusedAsync(app, Post, "/api/resolutions", new { body = "Praesidium", title = "Statuten", text = "x", yes = 3, no = 0, abstain = 0, changesStatutes = true }, "Generalversammlung");
        await OkAsync(app, Post, "/api/resolutions", new { body = "GeneralAssembly", title = "Statuten", text = "x", yes = 1, no = 3, abstain = 0, changesStatutes = true });
        Assert.Single(await ReportsAsync(app));
        await OkAsync(app, Post, "/api/resolutions", new { body = "GeneralAssembly", title = "Änderung der Statuten", text = "x", yes = 3, no = 0, abstain = 0, changesStatutes = true });
        var other = await ResolutionAsync(app, title: "Neue Statuten");
        var all = await app.JsonAsync(Get, "/api/authority-reports", P);
        Assert.Equal(other, Assert.Single(all.GetProperty("statutesCandidates").EnumerateArray()).GetProperty("resolutionId").GetGuid());
        var statutes = all.GetProperty("reports").EnumerateArray().Single(r => r.GetProperty("kind").GetString() == "Statutes");
        Assert.Equal(JsonValueKind.Null, statutes.GetProperty("dueOn").ValueKind);
        Assert.Contains("erst tätig werden", statutes.GetProperty("hints")[0].GetString());
        var url = $"/api/authority-reports/{statutes.GetProperty("id").GetGuid()}";
        await RefusedAsync(app, Post, url + "/statutes-usable", new { from = "2026-12-12" }, "zuerst die Meldung");
        await OkAsync(app, Post, url + "/done", new { reportedOn = "2026-12-12", channel = "Online" });
        Assert.Contains((await app.JsonAsync(Get, "/api/offices/warnings", P)).GetProperty("reports").EnumerateArray(), w => w.GetString()!.Contains("erst tätig werden"));
        await OkAsync(app, Post, url + "/statutes-usable", new { from = "2026-12-12" });
        Assert.DoesNotContain((await app.JsonAsync(Get, "/api/offices/warnings", P)).GetProperty("reports").EnumerateArray(), w => w.GetString()!.Contains("erst tätig werden"));
        await OkAsync(app, Post, "/api/authority-reports", new { kind = "Statutes", resolutionId = other });
        await RefusedAsync(app, Post, "/api/authority-reports", new { kind = "Statutes", resolutionId = other }, "schon eine Meldung");
    }

    [Fact]
    public async Task Old_minutes_keep_the_function_of_their_day()
    {
        await using var app = new OnboardingApp(pg);
        var (anna, bert) = (await MemberAsync(app, 1, "Anna"), await MemberAsync(app, 2, "Bert"));
        await StoreAsync(app, anna.Id, t => t.EndedOn = new(2026, 11, 20));
        await StoreAsync(app, bert.Id, t => (t.AppointedOn, t.StartsOn) = (new(2026, 11, 20), new(2026, 11, 20)));
        async Task<string> FunctionsAsync(ResolutionBody body, int day)
        {
            var id = await app.InScopeAsync(async (_, db) =>
            {
                var m = new Meeting { Body = body, StartsAt = new(2026, 11, day, 17, 0, 0, TimeSpan.Zero), PresentMemberIds = [anna.Id, bert.Id] };
                db.Meetings.Add(m);
                await db.SaveChangesAsync();
                return m.Id;
            });
            return string.Join("|", (await app.JsonAsync(Get, $"/api/meetings/{id}/detail", P)).GetProperty("present").EnumerateArray().Select(p => p.GetProperty("function").GetString() ?? "-"));
        }
        Assert.Equal("Präsident|-", await FunctionsAsync(ResolutionBody.Praesidium, 10));
        Assert.Equal("Präsident|-", await FunctionsAsync(ResolutionBody.GeneralAssembly, 20));
        Assert.Equal("-|Präsident", await FunctionsAsync(ResolutionBody.Praesidium, 20));
    }

    [Fact]
    public async Task Closed_minutes_keep_the_function_of_the_meeting_day_and_the_free_text_of_old_members()
    {
        await using var app = new OnboardingApp(pg);
        var (anna, bert, carla) = (await MemberAsync(app, 1, "Anna"), await MemberAsync(app, 2, "Bert"), await MemberAsync(app, 3, "Carla", function: "Schriftführer"));
        await StoreAsync(app, anna.Id, t => t.EndedOn = new(2026, 11, 20));
        await StoreAsync(app, bert.Id, t => (t.AppointedOn, t.StartsOn) = (new(2026, 11, 20), new(2026, 11, 20)));
        var id = await app.InScopeAsync(async (_, db) =>
        {
            var m = new Meeting { Body = ResolutionBody.Praesidium, StartsAt = new(2026, 11, 10, 17, 0, 0, TimeSpan.Zero), PresentMemberIds = [anna.Id, bert.Id, carla.Id] };
            db.Meetings.Add(m);
            await db.SaveChangesAsync();
            return m.Id;
        });
        async Task<string> NamedAsync() => string.Join("|", (await app.JsonAsync(Get, $"/api/meetings/{id}/detail", P)).GetProperty("present").EnumerateArray()
            .Select(p => p.GetProperty("function").GetString() ?? "-"));

        // The term of Anna ended and the one of Bert began between the meeting and the closing.
        Assert.Equal("Präsident|-|Schriftführer", await NamedAsync());
        await OkAsync(app, Post, $"/api/meetings/{id}/close", new { minutes = "Protokoll" });
        Assert.Equal("Präsident|-|Schriftführer", await NamedAsync());
        Assert.Equal("Präsident|-|Schriftführer", string.Join("|", (await app.InScopeAsync((_, db) => db.MeetingPersons.Where(p => p.MeetingId == id).ToListAsync()))
            .OrderBy(p => p.Name).Select(p => p.Function ?? "-")));

        // Later changes do not reach closed minutes.
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == carla.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.PraesidiumFunction, (string?)null)));
        Assert.Equal("Präsident|-|Schriftführer", await NamedAsync());
    }

    [Fact]
    public async Task Export_and_erasure_cover_terms_and_reports()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await MemberAsync(app, 1, "Anna", sub: "anna");
        var id = await CreateAsync(app, Input(anna.Id, await ResolutionAsync(app)));
        var report = Assert.Single(await ReportsAsync(app)).GetProperty("id").GetGuid();
        await OkAsync(app, Put, $"/api/authority-reports/{report}/details", new { birthPlace = "Geheimstadt" });
        var export = (await app.InScopeAsync(async (sp, _) => JsonSerializer.SerializeToElement(await sp.GetRequiredService<SelfService>().ExportAsync(anna)))).GetRawText();
        Assert.Contains("Geheimstadt", export);
        Assert.Contains("officeTerms", export);

        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == anna.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, MemberStatus.Left).SetProperty(m => m.ExitDate, new DateOnly(2026, 12, 12))));
        Task<string?> BlockedAsync() => app.InScopeAsync(async (sp, db) => await sp.GetRequiredService<RetentionService>().BlockedAsync(await db.Members.SingleAsync()));
        Assert.Equal("Laufende Funktionsperiode im Präsidium", await BlockedAsync());
        Assert.Contains(await WarningsAsync(app), w => w.Contains("kein aktives Mitglied mehr"));
        await OkAsync(app, Post, $"/api/offices/{id}/end", new { endedOn = "2026-12-12", reason = "Death", note = "privat" });
        Assert.Equal("Offene Meldung an die Vereinsbehörde", await BlockedAsync());
        await OkAsync(app, Post, $"/api/authority-reports/{report}/not-needed", new { reason = "Anna ist verstorben" });
        Assert.Null(await BlockedAsync());
        await app.InScopeAsync((sp, _) => sp.GetRequiredService<RetentionService>().AnonymiseNowAsync(anna.Id));
        await app.InScopeAsync(async (_, db) =>
        {
            var (t, r) = (await db.OfficeTerms.SingleAsync(), await db.AuthorityReports.SingleAsync());
            Assert.Equal((null, "Präsident", new DateOnly(2026, 12, 12)), (t.EndNote, t.Function, t.AppointedOn));
            Assert.Equal((null, null), (r.PersonName, r.NoReportReason));
        });
        var shown = (await app.JsonAsync(Get, "/api/offices", P)).GetRawText() + (await app.JsonAsync(Get, "/api/authority-reports", P)).GetRawText();
        Assert.DoesNotContain("Musterfrau", shown);
        Assert.Contains("Anonymisiert", shown);
        await RefusedAsync(app, Post, $"/api/offices/{id}/undo-end", null, "anonymisiert");
    }

    private static async Task SaveOfficesAsync(OnboardingApp app, OfficeOptions offices, string? refused = null)
    {
        var s = await app.JsonAsync(Get, "/api/settings", P);
        var body = s.EnumerateObject().Where(p => p.Name is not "offices").ToDictionary(p => p.Name, p => (object)p.Value);
        body["offices"] = offices;
        if (refused is null) await OkAsync(app, Put, "/api/settings", body);
        else await RefusedAsync(app, Put, "/api/settings", body, refused);
    }

    [Fact]
    public async Task Settings_protect_functions_in_use_and_the_casting_vote()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await MemberAsync(app, 1, "Anna");
        await StoreAsync(app, anna.Id, t => t.Function = "Kassier");
        await SaveOfficesAsync(app, new() { Functions = [new() { Name = "Präsident" }] }, "noch laufende Funktionsperioden: Kassier");
        await SaveOfficesAsync(app, new() { Functions = [new() { Name = "Kassier" }] }, "Stimmengleichheit");
        await SaveOfficesAsync(app, new() { AssemblyYears = 6 }, "§ 5 Abs. 2");
        await SaveOfficesAsync(app, new() { Functions = [new() { Name = "Präsident" }, new() { Name = "Kassier" }, new() { Name = " Beirat ", Seats = 3 }], AssemblyYears = 2, RegisterNumber = "123456789" });
        var saved = (await app.JsonAsync(Get, "/api/settings", P)).GetProperty("offices");
        Assert.Equal(("Beirat", 3, 2), (saved.GetProperty("functions")[2].GetProperty("name").GetString(), saved.GetProperty("functions")[2].GetProperty("seats").GetInt32(), saved.GetProperty("assemblyYears").GetInt32()));
    }

    [Fact]
    public async Task Only_the_Praesidium_has_access_and_members_see_functions_and_names()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await MemberAsync(app, 1, "Anna", sub: "anna");
        await StoreAsync(app, anna.Id);
        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.StartsWith("/api/offices", StringComparison.Ordinal) || e.RoutePattern.RawText!.StartsWith("/api/authority-reports", StringComparison.Ordinal)).ToList();
        Assert.Equal(24, endpoints.Count);
        foreach (var e in endpoints)
        {
            var own = e.RoutePattern.RawText == "/api/offices/current";
            Assert.Equal(own ? Policies.LinkedMember : Policies.Praesidium, e.Metadata.GetOrderedMetadata<IAuthorizeData>().Last().Policy);
            var method = new HttpMethod(e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods[0]);
            var url = e.RoutePattern.RawText!.Replace("{id:guid}", Guid.NewGuid().ToString()).Replace("{memberId:guid}", Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(method, url, null)).StatusCode);
            if (own) continue;
            foreach (var role in new[] { "mitglied", "kassier", "rechnungspruefer" })
                Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(method, url, role, method == Get ? null : new { }, sub: "anna")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Get, "/api/offices/current", "mitglied", sub: "fremd")).StatusCode);
        var entry = Assert.Single((await app.JsonAsync(Get, "/api/offices/current", "mitglied", sub: "anna")).EnumerateArray());
        Assert.Equal(["function", "name"], entry.EnumerateObject().Select(p => p.Name));
    }
}
