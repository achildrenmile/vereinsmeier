using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

public class MemberTypeRuleTests
{
    [Fact]
    public void Defaults_follow_typical_statutes()
    {
        var club = new ClubOptions();
        Assert.Equal([(MemberType.Supporting, false, true), (MemberType.Ordinary, true, true), (MemberType.Honorary, false, false)],
            MemberTypes.All.Select(t => (t, club.CanVote(t), club.PaysFee(t))));
        Assert.All(MemberTypes.All, t => Assert.Equal(ResolutionBody.Praesidium, club.MemberTypes.For(t).DecidedBy));
        Assert.Equal("ordentliche Mitglieder", MemberTypes.PluralLabels(club.VotingTypes()));
    }

    [Fact]
    public void Granting_and_revoking_need_the_body_of_the_type()
    {
        var club = new ClubOptions();
        club.MemberTypes.Honorary.DecidedBy = ResolutionBody.GeneralAssembly;
        Assert.Equal(ResolutionBody.GeneralAssembly, MemberTypes.DecidedBy(club, MemberType.Ordinary, MemberType.Honorary));
        Assert.Equal(ResolutionBody.GeneralAssembly, MemberTypes.DecidedBy(club, MemberType.Honorary, MemberType.Ordinary));
        Assert.Equal(ResolutionBody.Praesidium, MemberTypes.DecidedBy(club, MemberType.Supporting, MemberType.Ordinary));
    }

    [Fact]
    public void Admission_grants_no_honorary_membership_and_respects_the_general_assembly()
    {
        var club = new ClubOptions();
        MemberTypes.RequireAdmissible(club, MemberType.Supporting);
        MemberTypes.RequireAdmissible(club, MemberType.Ordinary);
        Assert.Throws<DomainException>(() => MemberTypes.RequireAdmissible(club, MemberType.Honorary));
        club.MemberTypes.Ordinary.DecidedBy = ResolutionBody.GeneralAssembly;
        Assert.Throws<DomainException>(() => MemberTypes.RequireAdmissible(club, MemberType.Ordinary));
    }

    [Fact]
    public void Minutes_use_the_type_at_the_start_of_the_meeting()
    {
        var m = new Member { Type = MemberType.Honorary };
        var start = new DateTimeOffset(2027, 3, 10, 18, 0, 0, TimeSpan.Zero);
        var day = new DateOnly(2027, 3, 10);
        MemberTypeChange To(MemberType from, MemberType to, DateTimeOffset at) =>
            new() { MemberId = m.Id, From = from, To = to, Date = DateOnly.FromDateTime(at.Date), RecordedAt = at };
        var before = To(MemberType.Supporting, MemberType.Ordinary, start.AddHours(-2));
        var after = To(MemberType.Ordinary, MemberType.Honorary, start.AddHours(1));
        Assert.Equal(MemberType.Ordinary, MemberTypes.At(m, [after, before], start, day));
        Assert.Equal(MemberType.Honorary, MemberTypes.At(m, [], start, day));
    }
}

/// <summary>UC-M-11 through the API.</summary>
[Trait("Category", "Integration")]
public class MemberTypeApiTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static Task<Guid> ResolutionAsync(OnboardingApp app, ResolutionBody body, bool adopted = true) => app.InScopeAsync(async (_, db) =>
    {
        var r = new Resolution
        {
            Body = body, Date = new DateOnly(2026, 12, 12), Title = "Änderung der Mitgliedsart", Yes = 3, Outcome = adopted ? ResolutionOutcome.Adopted : ResolutionOutcome.Rejected,
            Number = await db.Resolutions.CountAsync() + 1,
        };
        db.Resolutions.Add(r);
        await db.SaveChangesAsync();
        return r.Id;
    });

    private static async Task<Member> AddAsync(OnboardingApp app, int number, string first, MemberType type, Action<Member>? more = null)
    {
        var m = OnboardingApp.Member(number, first, "Musterfrau", first.ToLowerInvariant() + "@example.org");
        m.Type = type;
        more?.Invoke(m);
        await app.InScopeAsync((_, db) => { db.Members.Add(m); return db.SaveChangesAsync(); });
        return m;
    }

    private static Task<HttpResponseMessage> ChangeAsync(OnboardingApp app, Guid id, string type, Guid resolution, bool confirm = false) =>
        app.SendAsync(HttpMethod.Post, $"/api/members/{id}/type", "praesident", new { type, resolutionId = resolution, confirmWarnings = confirm });

    [Fact]
    public async Task Change_to_honorary_needs_the_configured_body_and_a_confirmed_warning()
    {
        await using var app = new OnboardingApp(pg);
        var plain = await AddAsync(app, 2, "Anna", MemberType.Ordinary);
        var kassier = await AddAsync(app, 3, "Karl", MemberType.Ordinary, m => m.PraesidiumFunction = "Kassier");
        var praesidium = await ResolutionAsync(app, ResolutionBody.Praesidium);
        var assembly = await ResolutionAsync(app, ResolutionBody.GeneralAssembly);

        // Default: the Präsidium decides. A resolution of the other body, a rejected one or none does not count.
        Assert.Contains("Präsidiumsbeschluss", await OnboardingApp.ErrorAsync(await ChangeAsync(app, plain.Id, "Honorary", assembly, true)));
        Assert.Contains("Präsidiumsbeschluss", await OnboardingApp.ErrorAsync(await ChangeAsync(app, plain.Id, "Honorary", await ResolutionAsync(app, ResolutionBody.Praesidium, false), true)));
        Assert.Contains("nicht gefunden", await OnboardingApp.ErrorAsync(await ChangeAsync(app, plain.Id, "Honorary", Guid.NewGuid(), true)));

        // The warning is returned until it is confirmed; with a function it is stronger.
        Assert.Contains("kein Stimmrecht", await OnboardingApp.ErrorAsync(await ChangeAsync(app, plain.Id, "Honorary", praesidium)));
        var life = await app.JsonAsync(HttpMethod.Get, $"/api/members/{kassier.Id}/lifecycle", "praesident");
        var target = life.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("type").GetString() == "Honorary");
        Assert.Equal("Praesidium", target.GetProperty("decidedBy").GetString());
        Assert.Contains("Achtung", target.GetProperty("warnings")[0].GetString());
        Assert.Contains("Kassier", target.GetProperty("warnings")[0].GetString());

        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(app, plain.Id, "Honorary", praesidium, true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(app, kassier.Id, "Honorary", praesidium, true)).StatusCode);
        Assert.Equal("Kassier", await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == kassier.Id).Select(m => m.PraesidiumFunction).SingleAsync()));

        // With the general assembly in the settings, the Präsidium can neither grant nor revoke.
        await app.InScopeAsync((sp, _) => SaveTypesAsync(sp, t => t.Honorary.DecidedBy = ResolutionBody.GeneralAssembly));
        var second = await ResolutionAsync(app, ResolutionBody.Praesidium);
        Assert.Contains("Generalversammlung", await OnboardingApp.ErrorAsync(await ChangeAsync(app, plain.Id, "Ordinary", second, true)));
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(app, plain.Id, "Ordinary", assembly, true)).StatusCode);
    }

    [Fact]
    public async Task Change_to_supporting_warns_about_a_Praesidium_function()
    {
        await using var app = new OnboardingApp(pg);
        var plain = await AddAsync(app, 2, "Anna", MemberType.Ordinary);
        var kassier = await AddAsync(app, 3, "Karl", MemberType.Ordinary, m => m.PraesidiumFunction = "Kassier");
        var resolution = await ResolutionAsync(app, ResolutionBody.Praesidium);

        var error = await OnboardingApp.ErrorAsync(await ChangeAsync(app, kassier.Id, "Supporting", resolution));
        Assert.Contains("„Kassier“ im Präsidium", error);
        Assert.DoesNotContain("Ehrenmitglieder", error);
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(app, kassier.Id, "Supporting", resolution, true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(app, plain.Id, "Supporting", resolution)).StatusCode);
    }

    private static async Task SaveTypesAsync(IServiceProvider sp, Action<MemberTypeOptions> change)
    {
        var s = sp.GetRequiredService<SettingsService>();
        var now = await s.GetAsync();
        change(now.MemberTypes);
        await s.SaveAsync(new(now.Name, now.Iban, now.Bic, now.ApprovalThreshold, now.FeeCategories, now.DunningLevels, now.MailTemplates, MemberTypes: now.MemberTypes));
    }

    [Fact]
    public async Task Settings_are_validated_kept_when_omitted_and_audited()
    {
        await using var app = new OnboardingApp(pg);
        await app.InScopeAsync((sp, _) => SaveTypesAsync(sp, t => t.Honorary.CanVote = true));
        await app.InScopeAsync(async (sp, db) =>
        {
            var s = sp.GetRequiredService<SettingsService>();
            var now = await s.GetAsync();
            Assert.True(now.MemberTypes.Honorary.CanVote);
            ClubSettingsInput Input(MemberTypeOptions? types = null, AuditorOptions? auditors = null) =>
                new(now.Name + " neu", now.Iban, now.Bic, now.ApprovalThreshold, now.FeeCategories, now.DunningLevels, now.MailTemplates, MemberTypes: types, Auditors: auditors);
            Assert.True((await s.SaveAsync(Input())).MemberTypes.Honorary.CanVote);
            await Assert.ThrowsAsync<DomainException>(() => s.SaveAsync(Input(new() { Ordinary = new() })));
            await Assert.ThrowsAsync<DomainException>(() => s.SaveAsync(Input(new() { Ordinary = null! })));
            await Assert.ThrowsAsync<DomainException>(() => s.SaveAsync(Input(auditors: new() { TermYears = 0 })));
            Assert.Equal(3, (await s.SaveAsync(Input(auditors: new() { TermYears = 3 }))).Auditors.TermYears);
            Assert.True(await db.AuditEntries.AnyAsync(a => a.Entity == nameof(ClubSettings) && a.Changes.Contains("\"MemberTypes\"")));
        });
    }

    [Fact]
    public async Task Fee_run_skips_honorary_members_keeps_claims_and_warns_about_the_household()
    {
        await using var app = new OnboardingApp(pg);
        var head = await AddAsync(app, 2, "Anna", MemberType.Ordinary);
        var dependant = await AddAsync(app, 3, "Bert", MemberType.Supporting, m => m.HouseholdHeadId = head.Id);
        var single = await AddAsync(app, 4, "Clara", MemberType.Honorary);

        Assert.Equal(1, (await app.JsonAsync(HttpMethod.Post, "/api/fees/runs/2026", "kassier", new { dueDate = "2026-12-31" })).GetProperty("created").GetInt32());
        var praesidium = await ResolutionAsync(app, ResolutionBody.Praesidium);
        Assert.Contains("Haushalt", await OnboardingApp.ErrorAsync(await ChangeAsync(app, head.Id, "Honorary", praesidium)));
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(app, head.Id, "Honorary", praesidium, true)).StatusCode);

        // The existing claim stays open and visible; the next run creates none for the household, but says so.
        var life = await app.JsonAsync(HttpMethod.Get, $"/api/members/{head.Id}/lifecycle", "praesident");
        Assert.Equal(2026, Assert.Single(life.GetProperty("openClaims").EnumerateArray()).GetProperty("year").GetInt32());
        Assert.Contains("Bert Musterfrau", life.GetProperty("householdWarning").GetString());
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, "/api/fees/runs/2027/preview?dueDate=2027-02-15", "kassier")).EnumerateArray());
        var run = await app.JsonAsync(HttpMethod.Post, "/api/fees/runs/2027", "kassier", new { dueDate = "2027-02-15" });
        Assert.Equal(0, run.GetProperty("created").GetInt32());
        Assert.Contains("Bert Musterfrau", Assert.Single(run.GetProperty("warnings").EnumerateArray()).GetString());
        var notices = await app.JsonAsync(HttpMethod.Get, "/api/fees/runs/notices", "kassier");
        Assert.Equal(["Anna Musterfrau (Ehrenmitglied)", "Clara Musterfrau (Ehrenmitglied)"], notices.GetProperty("exempt").EnumerateArray().Select(x => x.GetString()));

        // Another person pays from now on.
        Assert.Contains("keinen Beitrag", await OnboardingApp.ErrorAsync(await MakeHeadDependantAndPayAsync(app, single, dependant)));
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Post, $"/api/members/{dependant.Id}/household-payer", "praesident")).StatusCode);
        Assert.Equal(1, (await app.JsonAsync(HttpMethod.Post, "/api/fees/runs/2027", "kassier", new { dueDate = "2027-02-15" })).GetProperty("created").GetInt32());
        await app.InScopeAsync(async (_, db) =>
        {
            Assert.Equal(dependant.Id, (await db.Members.SingleAsync(m => m.Id == head.Id)).HouseholdHeadId);
            Assert.Equal([(head.Id, 2026), (dependant.Id, 2027)], (await db.FeeClaims.OrderBy(c => c.Year).ToListAsync()).Select(c => (c.MemberId, c.Year)));
            Assert.All(await db.FeeClaims.ToListAsync(), c => Assert.Equal(ClaimStatus.Open, c.Status));
        });
    }

    /// <summary>An honorary member of a household cannot become its payer.</summary>
    private static async Task<HttpResponseMessage> MakeHeadDependantAndPayAsync(OnboardingApp app, Member honorary, Member other)
    {
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == honorary.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.HouseholdHeadId, other.HouseholdHeadId)));
        var res = await app.SendAsync(HttpMethod.Post, $"/api/members/{honorary.Id}/household-payer", "praesident");
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == honorary.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.HouseholdHeadId, (Guid?)null)));
        return res;
    }

    [Fact]
    public async Task Honorary_members_attend_the_assembly_without_a_vote()
    {
        await using var app = new OnboardingApp(pg);
        var ordinary = await AddAsync(app, 2, "Anna", MemberType.Ordinary);
        var honorary = await AddAsync(app, 3, "Clara", MemberType.Honorary);
        var meeting = new Meeting { Body = ResolutionBody.GeneralAssembly, StartsAt = app.Clock.Now.AddMinutes(-30), Location = "Vereinsheim", PresentMemberIds = [ordinary.Id, honorary.Id] };
        await app.InScopeAsync((_, db) => { db.Meetings.Add(meeting); return db.SaveChangesAsync(); });

        var detail = await app.JsonAsync(HttpMethod.Get, $"/api/meetings/{meeting.Id}/detail", "praesident");
        var present = detail.GetProperty("present").EnumerateArray().ToDictionary(p => p.GetProperty("type").GetString()!, p => p.GetProperty("canVote").GetBoolean());
        Assert.Equal(new Dictionary<string, bool> { ["Ordinary"] = true, ["Honorary"] = false }, present);
        var pdf = await app.SendAsync(HttpMethod.Get, $"/api/meetings/{meeting.Id}/minutes.pdf", "praesident");
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);

        await app.InScopeAsync(async (sp, db) =>
        {
            var gov = sp.GetRequiredService<GovernanceService>();
            var resolutions = sp.GetRequiredService<ResolutionService>();
            var ex = await Assert.ThrowsAsync<DomainException>(() => gov.ResolveAsync(meeting.Id, new("Test", "", 2, 0, 0, null, false), resolutions));
            Assert.Contains("ordentliche Mitglieder", ex.Message);
            Assert.Equal(ResolutionOutcome.Adopted, (await gov.ResolveAsync(meeting.Id, new("Test", "", 1, 0, 0, null, false), resolutions)).Outcome);
        });
    }

    [Fact]
    public async Task Votes_and_minutes_use_the_type_and_the_rule_of_the_meeting()
    {
        await using var app = new OnboardingApp(pg);
        var anna = await AddAsync(app, 2, "Anna", MemberType.Ordinary);
        var bert = await AddAsync(app, 3, "Bert", MemberType.Supporting);
        var start = app.Clock.Now;
        var meeting = new Meeting { Body = ResolutionBody.GeneralAssembly, StartsAt = start, Location = "Vereinsheim", PresentMemberIds = [anna.Id, bert.Id] };
        await app.InScopeAsync((_, db) => { db.Meetings.Add(meeting); return db.SaveChangesAsync(); });

        // Both change after the start: Anna keeps her vote for this meeting, Bert does not get one.
        app.Clock.Now = start.AddMinutes(20);
        var resolution = await ResolutionAsync(app, ResolutionBody.Praesidium);
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(app, anna.Id, "Honorary", resolution, true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(app, bert.Id, "Ordinary", resolution, true)).StatusCode);

        Task<Resolution> VoteAsync(int yes) => app.InScopeAsync((sp, _) =>
            sp.GetRequiredService<GovernanceService>().ResolveAsync(meeting.Id, new("Test", "", yes, 0, 0, null, false), sp.GetRequiredService<ResolutionService>()));
        async Task AssertVotersAsync(params string[] names)
        {
            var detail = await app.JsonAsync(HttpMethod.Get, $"/api/meetings/{meeting.Id}/detail", "praesident");
            Assert.Equal(names, detail.GetProperty("present").EnumerateArray().Where(p => p.GetProperty("canVote").GetBoolean()).Select(p => p.GetProperty("name").GetString()!.Split(' ')[0]));
        }
        Assert.Contains("(1; stimmberechtigt: ordentliche Mitglieder)", (await Assert.ThrowsAsync<DomainException>(() => VoteAsync(2))).Message);
        await AssertVotersAsync("Anna");
        // A refused vote fixes nothing, so wrong settings can still be corrected.
        Assert.Null(await app.InScopeAsync((_, db) => db.Meetings.Select(m => m.VotingTypes).SingleAsync()));
        await VoteAsync(1);

        // From the first vote on, new settings do not matter for this meeting, neither for votes nor for the minutes.
        await app.InScopeAsync((sp, _) => SaveTypesAsync(sp, t => t.Supporting.CanVote = true));
        await Assert.ThrowsAsync<DomainException>(() => VoteAsync(2));
        await app.InScopeAsync((sp, _) => sp.GetRequiredService<GovernanceService>().CloseAsync(meeting.Id, "Protokoll"));
        await AssertVotersAsync("Anna");
        Assert.Equal([MemberType.Ordinary], await app.InScopeAsync((_, db) => db.Meetings.Select(m => m.VotingTypes).SingleAsync()));
        Assert.Null(await app.InScopeAsync((_, db) => AuditChain.FirstBrokenAsync(db)));
    }

    [Fact]
    public async Task Closing_an_assembly_without_votes_fixes_the_voting_right()
    {
        await using var app = new OnboardingApp(pg);
        var meeting = new Meeting { Body = ResolutionBody.GeneralAssembly, StartsAt = app.Clock.Now, Location = "Vereinsheim" };
        await app.InScopeAsync((_, db) => { db.Meetings.Add(meeting); return db.SaveChangesAsync(); });
        await app.InScopeAsync((sp, _) => sp.GetRequiredService<GovernanceService>().CloseAsync(meeting.Id, "Protokoll"));
        Assert.Equal([MemberType.Ordinary], await app.InScopeAsync((_, db) => db.Meetings.Select(m => m.VotingTypes).SingleAsync()));
    }

    [Fact]
    public async Task Csv_follows_the_status_the_type_and_the_search()
    {
        await using var app = new OnboardingApp(pg);
        await AddAsync(app, 2, "Örjan", MemberType.Ordinary, m => m.CallSign = "OE9XYZ");
        await AddAsync(app, 3, "Bert", MemberType.Ordinary);
        await AddAsync(app, 4, "Clara", MemberType.Honorary);
        await AddAsync(app, 5, "Dora", MemberType.Honorary, m => (m.Status, m.ExitDate) = (MemberStatus.Left, new(2026, 12, 1)));
        async Task AssertAsync(string query, params string[] names)
        {
            var csv = await (await app.SendAsync(HttpMethod.Get, "/api/members/export.csv" + query, "praesident")).Content.ReadAsStringAsync();
            Assert.Equal(names, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(l => l.Split(';')[1]));
        }
        await AssertAsync("", "Örjan", "Bert", "Clara", "Dora");
        await AssertAsync("?status=Active&type=Honorary", "Clara");
        await AssertAsync("?type=Honorary", "Clara", "Dora");
        await AssertAsync("?q=" + Uri.EscapeDataString("örjan m"), "Örjan");
        await AssertAsync("?q=oe9x", "Örjan");
        await AssertAsync("?status=Active&type=Ordinary&q=musterfrau", "Örjan", "Bert");
        await AssertAsync("?status=Active&type=Honorary&q=bert");
        await AssertAsync("?q=%25"); // no wildcards
    }

    [Fact]
    public async Task Type_is_in_the_exports()
    {
        await using var app = new OnboardingApp(pg);
        var m = await AddAsync(app, 2, "Clara", MemberType.Honorary);
        var csv = await (await app.SendAsync(HttpMethod.Get, "/api/members/export.csv", "praesident")).Content.ReadAsStringAsync();
        Assert.Contains("2;Clara;Musterfrau;Ehrenmitglied;aktiv", csv);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/members/export.csv", "kassier")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/member-types", "mitglied")).StatusCode);
        Assert.Equal(3, (await app.JsonAsync(HttpMethod.Get, "/api/member-types", "praesident")).GetArrayLength());
        var export = JsonSerializer.Serialize(await app.InScopeAsync((sp, _) => sp.GetRequiredService<SelfService>().ExportAsync(m)));
        Assert.Contains("Ehrenmitglied", export);
    }

    [Fact]
    public async Task A_new_payer_is_not_charged_for_a_year_the_household_was_already_charged_for()
    {
        await using var app = new OnboardingApp(pg);
        var head = await AddAsync(app, 2, "Anna", MemberType.Ordinary);
        var other = await AddAsync(app, 3, "Bert", MemberType.Supporting, m => m.HouseholdHeadId = head.Id);
        async Task<int> RunAsync(int year) =>
            (await app.JsonAsync(HttpMethod.Post, $"/api/fees/runs/{year}", "kassier", new { dueDate = $"{year}-12-31" })).GetProperty("created").GetInt32();

        Assert.Equal(1, await RunAsync(2026));
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Post, $"/api/members/{other.Id}/household-payer", "praesident")).StatusCode);
        Assert.Equal(0, await RunAsync(2026)); // a second run for members who joined later
        Assert.Equal(1, await RunAsync(2027));
        Assert.Equal([(head.Id, 2026), (other.Id, 2027)], await app.InScopeAsync(async (_, db) =>
            (await db.FeeClaims.OrderBy(c => c.Year).ToListAsync()).Select(c => (c.MemberId, c.Year)).ToList()));
    }

    [Fact]
    public async Task Household_of_a_payer_who_left_is_reported_and_can_get_a_new_payer()
    {
        await using var app = new OnboardingApp(pg);
        var head = await AddAsync(app, 2, "Anna", MemberType.Ordinary, m => (m.Status, m.ExitDate) = (MemberStatus.Left, new(2026, 12, 1)));
        var other = await AddAsync(app, 3, "Bert", MemberType.Supporting, m => m.HouseholdHeadId = head.Id);
        foreach (var anonymised in new[] { false, true })
        {
            if (anonymised)
                await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == head.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.AnonymisedAt, app.Clock.Now)));
            var run = await app.JsonAsync(HttpMethod.Post, "/api/fees/runs/2027", "kassier", new { dueDate = "2027-02-15" });
            Assert.Equal(0, run.GetProperty("created").GetInt32());
            Assert.Contains("Bert Musterfrau", Assert.Single(run.GetProperty("warnings").EnumerateArray()).GetString());
            var life = await app.JsonAsync(HttpMethod.Get, $"/api/members/{other.Id}/lifecycle", "praesident");
            Assert.Contains("Bert Musterfrau", life.GetProperty("householdWarning").GetString());
            Assert.True(life.GetProperty("household").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == other.Id).GetProperty("canPay").GetBoolean());
        }
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Post, $"/api/members/{other.Id}/household-payer", "praesident")).StatusCode);
        Assert.Equal(1, (await app.JsonAsync(HttpMethod.Post, "/api/fees/runs/2027", "kassier", new { dueDate = "2027-02-15" })).GetProperty("created").GetInt32());
    }

    [Fact]
    public async Task Two_simultaneous_type_changes_do_not_both_count()
    {
        await using var app = new OnboardingApp(pg);
        var m = await AddAsync(app, 2, "Anna", MemberType.Supporting);
        var resolution = await ResolutionAsync(app, ResolutionBody.Praesidium);
        Task<HttpResponseMessage>[] both = [];
        await app.InScopeAsync(async (_, db) =>
        {
            // Holds back every audited save, so both requests have done their checks before one of them can write.
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(7300802)");
            both = [ChangeAsync(app, m.Id, "Ordinary", resolution), ChangeAsync(app, m.Id, "Ordinary", resolution)];
            await Task.Delay(2000);
            await tx.CommitAsync();
        });
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.UnprocessableEntity], (await Task.WhenAll(both)).Select(r => r.StatusCode).Order());
        Assert.Equal(1, await app.InScopeAsync((_, db) => db.MemberTypeChanges.CountAsync()));
    }
}
