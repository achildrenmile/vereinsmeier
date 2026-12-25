using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class DailyRunsTests
{
    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(1));

    [Fact]
    public void A_failed_job_runs_again_the_same_day_and_the_others_do_not()
    {
        var runs = new DailyRuns();
        Assert.False(runs.IsDue(0, At(12, 7, 59)));
        Assert.True(runs.IsDue(0, At(12, 8)));
        runs.Finished(0, At(12, 8), ok: true);
        runs.Finished(1, At(12, 8), ok: false);
        Assert.False(runs.IsDue(0, At(12, 23)));
        Assert.False(runs.IsDue(1, At(12, 8, 50)));
        Assert.True(runs.IsDue(1, At(12, 9)));
        runs.Finished(1, At(12, 9), ok: true);
        Assert.False(runs.IsDue(1, At(12, 23)));
        Assert.True(runs.IsDue(0, At(13, 8)));
        Assert.True(runs.IsDue(1, At(13, 8)));
    }
}

/// <summary>UC-M-05: a voluntary exit takes effect on its date. Today is 12 December 2026, 10:00 in Vienna.</summary>
[Trait("Category", "Integration")]
public class MemberExitTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";
    private static readonly HttpMethod Get = HttpMethod.Get, Post = HttpMethod.Post;
    private static readonly DateOnly YearEnd = new(2026, 12, 31);

    private static async Task<Member> AnnaAsync(OnboardingApp app, Action<Member>? change = null)
    {
        var anna = OnboardingApp.Member(5, "Anna", "Musterfrau", "anna@example.org");
        (anna.Type, anna.EntryDate) = (MemberType.Ordinary, new(2020, 1, 1));
        change?.Invoke(anna);
        await app.InScopeAsync((_, db) => { db.Members.Add(anna); return db.SaveChangesAsync(); });
        return anna;
    }

    private static Task<HttpResponseMessage> ExitAsync(OnboardingApp app, Guid id, DateOnly date) =>
        app.SendAsync(Post, $"/api/members/{id}/exit", P, new { reason = "Voluntary", date });

    private static Task<Member> ReadAsync(OnboardingApp app, Guid id) => app.InScopeAsync((_, db) => db.Members.AsNoTracking().SingleAsync(m => m.Id == id));
    private static Task<int> CompleteAsync(OnboardingApp app) => app.InScopeAsync((sp, _) => sp.GetRequiredService<MemberService>().CompleteExitsAsync());
    private static Task<List<string>> InviteesAsync(OnboardingApp app, ResolutionBody body, DateOnly day) => app.InScopeAsync(async (sp, _) =>
        (await sp.GetRequiredService<GovernanceService>().InviteesAsync(new Meeting { Body = body, StartsAt = new(day.ToDateTime(new(18, 0)), TimeSpan.Zero) })).Select(m => m.FirstName).ToList());

    [Fact]
    public async Task The_member_stays_active_until_the_date_and_the_exit_is_completed_after_a_downtime()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await AnnaAsync(app, m => m.PraesidiumFunction = "Präsident");
        (await ExitAsync(app, anna.Id, YearEnd)).EnsureSuccessStatusCode();

        var planned = await ReadAsync(app, anna.Id);
        Assert.Equal((MemberStatus.Active, YearEnd, ExitReason.Voluntary), (planned.Status, planned.ExitDate!.Value, planned.ExitReason!.Value));
        var life = await app.JsonAsync(Get, $"/api/members/{anna.Id}/lifecycle", P);
        Assert.Equal("2026-12-31", life.GetProperty("plannedExit").GetString());
        Assert.True(life.GetProperty("canWithdrawExit").GetBoolean());
        Assert.Contains("am 31.12.2026 eingetragen", await OnboardingApp.ErrorAsync(await ExitAsync(app, anna.Id, new(2027, 3, 1))));

        // Until the day before all rights, from the date on none, whether the job ran or not.
        foreach (var body in new[] { ResolutionBody.GeneralAssembly, ResolutionBody.Praesidium })
        {
            Assert.Equal(["Anna"], await InviteesAsync(app, body, YearEnd.AddDays(-1)));
            Assert.Empty(await InviteesAsync(app, body, YearEnd));
        }
        app.Clock.Now = new(2026, 12, 30, 22, 59, 0, TimeSpan.Zero); // 23:59 in Austria
        Assert.Equal(0, await CompleteAsync(app));

        app.Clock.Now = new(2027, 1, 20, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, await CompleteAsync(app));
        Assert.Equal(0, await CompleteAsync(app));
        var left = await ReadAsync(app, anna.Id);
        Assert.Equal((MemberStatus.Left, YearEnd), (left.Status, left.ExitDate!.Value));
        // A meeting before the exit can still be recorded with her.
        Assert.Equal(["Anna"], await InviteesAsync(app, ResolutionBody.GeneralAssembly, new(2026, 12, 20)));
        Assert.Contains("noch nicht wirksam", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, $"/api/members/{anna.Id}/exit/withdraw", P)));
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.True(await db.AuditEntries.AnyAsync(a => a.EntityId == anna.Id && a.Changes.Contains("\"Left\"") || a.EntityId == anna.Id && a.Changes.Contains("\"Status\"")));
            Assert.Null(await AuditChain.FirstBrokenAsync(db));
        });
    }

    [Fact]
    public async Task An_exit_today_takes_effect_at_once()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await AnnaAsync(app);
        (await ExitAsync(app, anna.Id, new(2026, 12, 12))).EnsureSuccessStatusCode();
        Assert.Equal(MemberStatus.Left, (await ReadAsync(app, anna.Id)).Status);
    }

    [Theory]
    [InlineData(MemberStatus.Active)]
    [InlineData(MemberStatus.Left)] // entered before exits waited for their date
    public async Task A_planned_exit_can_be_withdrawn(MemberStatus status)
    {
        await using var app = new OnboardingApp(pg);
        var anna = await AnnaAsync(app, m => (m.Status, m.ExitDate, m.ExitReason) = (status, YearEnd, ExitReason.Voluntary));
        await app.InScopeAsync((_, db) =>
        {
            db.AccountLinks.Add(new() { Subject = "anna", Username = "anna", Email = anna.Email, MemberId = anna.Id, Status = LinkStatus.Confirmed, RolesRemovedOn = status == MemberStatus.Left ? new(2026, 12, 1) : null });
            return db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(Post, $"/api/members/{anna.Id}/exit/withdraw", "kassier")).StatusCode);
        Assert.Equal("Active", (await app.JsonAsync(Post, $"/api/members/{anna.Id}/exit/withdraw", P)).GetProperty("status").GetString());
        var back = await ReadAsync(app, anna.Id);
        Assert.Null(back.ExitDate);
        Assert.Null(back.ExitReason);
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Null((await db.AccountLinks.SingleAsync()).RolesRemovedOn);
            Assert.True(await db.AuditEntries.AnyAsync(a => a.EntityId == anna.Id && a.Action != "Added" && a.Changes.Contains("ExitDate")));
        });
        app.Clock.Now = new(2027, 1, 20, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal(0, await CompleteAsync(app));
        Assert.Contains("kein Austritt eingetragen", await OnboardingApp.ErrorAsync(await app.SendAsync(Post, $"/api/members/{anna.Id}/exit/withdraw", P)));
    }

    [Fact]
    public async Task The_next_fee_run_leaves_out_who_is_gone_by_then_and_warns_about_the_household()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await AnnaAsync(app, m => (m.ExitDate, m.ExitReason) = (new(2027, 1, 1), ExitReason.Voluntary));
        var late = OnboardingApp.Member(6, "Lena", "Später", "lena@example.org");
        (late.ExitDate, late.ExitReason) = (new(2027, 1, 2), ExitReason.Voluntary);
        var bert = OnboardingApp.Member(7, "Bert", "Musterfrau", "bert@example.org");
        bert.HouseholdHeadId = anna.Id;
        await app.InScopeAsync((_, db) => { db.Members.AddRange(late, bert); return db.SaveChangesAsync(); });

        async Task<List<string>> PayersAsync(int year) => await app.InScopeAsync(async (sp, _) =>
            JsonSerializer.SerializeToElement(await sp.GetRequiredService<FeeService>().PreviewAsync(year, new(2027, 1, 31)), JsonSerializerOptions.Web).EnumerateArray().Select(p => p.GetProperty("memberId").GetGuid() == late.Id ? "Lena" : "Anna").ToList());
        Assert.Equal(["Anna", "Lena"], await PayersAsync(2026));
        Assert.Equal(["Lena"], await PayersAsync(2027));
        // The due date is checked as well, in the preview and in the run.
        await app.InScopeAsync(async (sp, db) =>
        {
            var fees = sp.GetRequiredService<FeeService>();
            Assert.Contains("Vergangenheit", (await Assert.ThrowsAsync<DomainException>(() => fees.PreviewAsync(2027, new(2026, 12, 11)))).Message);
            Assert.Contains("passt nicht zum Beitragsjahr 2027", (await Assert.ThrowsAsync<DomainException>(() => fees.CreateRunAsync(2027, new(2028, 1, 31)))).Message);
            Assert.Equal(late.Id, Assert.Single(await fees.CreateRunAsync(2027, new(2027, 1, 31))).MemberId);
        });
        var warnings = (await app.JsonAsync(Get, "/api/fees/runs/notices?year=2027", "kassier")).GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
        Assert.Contains(warnings, w => w.Contains("Bert Musterfrau") && w.Contains("tritt vorher aus"));
        var life = await app.JsonAsync(Get, $"/api/members/{anna.Id}/lifecycle", P);
        Assert.Contains(life.GetProperty("afterExit").EnumerateArray(), x => x.GetString()!.Contains("Bert Musterfrau"));
    }

    [Fact]
    public async Task Nobody_is_reminded_from_the_exit_date_on()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await AnnaAsync(app, m => (m.ExitDate, m.ExitReason) = (YearEnd, ExitReason.Voluntary));
        Assert.DoesNotContain(anna.Id, await app.InScopeAsync((_, db) => Dunning.SkipAsync(db, YearEnd.AddDays(-1))));
        Assert.Contains(anna.Id, await app.InScopeAsync((_, db) => Dunning.SkipAsync(db, YearEnd)));
    }

    /// <summary>The claims exist before the exit; the job that sets the status has not run.</summary>
    [Fact]
    public async Task Fee_notices_leave_out_who_is_gone_from_the_exit_date_on()
    {
        await using var app = new OnboardingApp(pg);
        var today = new DateOnly(2026, 12, 12);
        Member Person(int number, string name, bool mail, DateOnly exit)
        {
            var m = OnboardingApp.Member(number, name, "Muster", mail ? $"{name}@example.org" : "");
            (m.ExitDate, m.ExitReason) = (exit, ExitReason.Voluntary);
            return m;
        }
        Member[] gone = [Person(5, "gone-mail", true, today), Person(6, "gone-letter", false, today)];
        Member[] stay = [Person(7, "stays-mail", true, today.AddDays(1)), Person(8, "stays-letter", false, today.AddDays(1))];
        await app.InScopeAsync((_, db) =>
        {
            foreach (var m in gone.Concat(stay))
            {
                db.Members.Add(m);
                db.FeeClaims.Add(new FeeClaim { MemberId = m.Id, Year = 2026, Amount = 30m, DueDate = new(2026, 12, 31), Reference = $"MV-2026-{m.Number:0000}", Category = "single" });
            }
            return db.SaveChangesAsync();
        });
        await app.InScopeAsync(async (sp, db) =>
        {
            var unsent = Assert.Single(await sp.GetRequiredService<FeePeopleService>().UnsentAsync());
            Assert.Equal((1, 1, 60m), (unsent.Mails, unsent.Letters, unsent.Outstanding));
            Assert.Equal(new NotifyResult(1, 0, 1), await sp.GetRequiredService<FeeNotifier>().SendNoticesAsync(2026));
            Assert.Equal("stays-mail@example.org", Assert.Single(await db.SentMails.Where(s => s.Kind == "fee-notice").ToListAsync()).To);
            Assert.NotEmpty(await sp.GetRequiredService<FeePeopleService>().LettersAsync(2026));
        });
        app.Clock.Now = app.Clock.Now.AddDays(1);
        await app.InScopeAsync(async (sp, _) =>
        {
            Assert.Empty(await sp.GetRequiredService<FeePeopleService>().UnsentAsync());
            await Assert.ThrowsAsync<DomainException>(() => sp.GetRequiredService<FeePeopleService>().LettersAsync(2026));
        });
    }

    /// <summary>L8: both requests have read the member as active before one of them writes.</summary>
    [Fact]
    public async Task Two_people_who_enter_an_exit_at_once_do_not_overwrite_each_other()
    {
        var t = await TestDatabase.CreateAsync(pg);
        var anna = OnboardingApp.Member(5, "Anna", "Musterfrau", "anna@example.org");
        anna.EntryDate = new(2020, 1, 1);
        await t.AddAsync(anna);
        Func<VereinsDb, Task> Exit(DateOnly day) => async db =>
        {
            await db.Members.SingleAsync(m => m.Id == anna.Id);
            await new MemberService(db, clock: t.Clock).ExitAsync(anna.Id, ExitReason.Voluntary, day, null);
        };
        var errors = await t.AtOnceAsync(Exit(new(2026, 12, 11)), Exit(YearEnd));
        Assert.Single(errors, e => e is null);
        Assert.Single(errors, e => e?.StartsWith(nameof(DomainException)) == true);
    }

    private sealed class FlakyJob(string name, int failures) : IDailyMemberJob
    {
        public int Runs { get; private set; }
        public string Name => name;
        public Task<int> RunAsync(CancellationToken ct = default) => ++Runs <= failures ? throw new InvalidOperationException("Mail server down") : Task.FromResult(1);
    }

    /// <summary>L10.</summary>
    [Fact]
    public async Task The_worker_repeats_only_the_failed_job_on_the_same_day()
    {
        await using var app = new OnboardingApp(pg);
        var (flaky, good) = (new FlakyJob("flaky", 1), new FlakyJob("good", 0));
        var services = new ServiceCollection().AddSingleton<IDailyMemberJob>(flaky).AddSingleton<IDailyMemberJob>(good)
            .AddScoped(_ => app.Services.CreateScope().ServiceProvider.GetRequiredService<MemberNotifier>()).BuildServiceProvider();
        var worker = new MemberDailyJobWorker(services.GetRequiredService<IServiceScopeFactory>(), app.Clock, NullLogger<MemberDailyJobWorker>.Instance);
        foreach (var expected in new[] { 1, 1, 2, 2 })
        {
            await worker.RunDueAsync(default);
            Assert.Equal((expected, 1), (flaky.Runs, good.Runs));
            app.Clock.Now = app.Clock.Now.AddMinutes(30);
        }
    }
}
