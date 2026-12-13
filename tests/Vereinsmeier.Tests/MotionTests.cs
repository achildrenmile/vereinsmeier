using System.Net;
using Vereinsmeier.Api.Governance;

namespace Vereinsmeier.Tests;

/// <summary>UC-B-04: the Präsidium enters motions to a general assembly until the deadline.</summary>
[Trait("Category", "Integration")]
public class MotionTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private static Task<HttpResponseMessage> SubmitAsync(OnboardingApp app, Guid meeting, string title = "Neue Antenne", string roles = "praesident", Guid? member = null) =>
        app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/motions", roles, new { memberId = member, title, text = "Bitte abstimmen." });

    [Fact]
    public async Task A_motion_is_accepted_until_the_end_of_the_deadline_day()
    {
        await using var app = new OnboardingApp(pg);
        // The deadline is three days before: the end of 2026-12-12 in Vienna.
        var (ga, board, member) = await app.InScopeAsync(async (_, db) =>
        {
            var m = OnboardingApp.Member(2, "Anna", "Musterfrau", "anna@example.org");
            Meeting Meeting(ResolutionBody body) => new() { Body = body, StartsAt = new(2026, 12, 15, 17, 0, 0, TimeSpan.Zero), Agenda = ["Anträge"] };
            var (a, b) = (Meeting(ResolutionBody.GeneralAssembly), Meeting(ResolutionBody.Praesidium));
            db.Members.Add(m);
            db.Meetings.AddRange(a, b);
            await db.SaveChangesAsync();
            return (a.Id, b.Id, m.Id);
        });
        app.Clock.Now = new(2026, 12, 12, 22, 59, 0, TimeSpan.Zero);
        (await SubmitAsync(app, ga, member: member)).EnsureSuccessStatusCode();
        Assert.Contains("Titel", await OnboardingApp.ErrorAsync(await SubmitAsync(app, ga, " ")));
        Assert.Contains("nur zur Generalversammlung", await OnboardingApp.ErrorAsync(await SubmitAsync(app, board)));
        Assert.Equal(HttpStatusCode.Forbidden, (await SubmitAsync(app, ga, roles: "kassier")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SubmitAsync(app, ga, roles: "mitglied")).StatusCode);

        app.Clock.Now = new(2026, 12, 12, 23, 0, 0, TimeSpan.Zero);
        Assert.Contains("Antragsfrist ist abgelaufen", await OnboardingApp.ErrorAsync(await SubmitAsync(app, ga)));
        var motion = Assert.Single((await app.JsonAsync(HttpMethod.Get, $"/api/meetings/{ga}/detail", "praesident")).GetProperty("motions").EnumerateArray());
        Assert.Equal(member, motion.GetProperty("memberId").GetGuid());
    }
}
