using System.Net;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>UC-B-01: a failed invitation to a Präsidium meeting goes out again, to nobody else and never twice.</summary>
[Trait("Category", "Integration")]
public class InvitationResendTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string P = "praesident";

    [Fact]
    public async Task Only_the_failed_invitation_goes_out_again_to_the_address_of_today()
    {
        await using var app = new OnboardingApp(pg);
        var board = await app.InScopeAsync(async (_, db) =>
        {
            var b = await Officers.AddAsync(db, ("petra", "Präsident"), ("viktor", "Vizepräsident"), ("kurt", "Kassier"));
            b[2].Email = "";
            await db.SaveChangesAsync();
            return b;
        });
        var meeting = (await app.JsonAsync(HttpMethod.Post, "/api/meetings", P, new { body = "Praesidium", startsAt = "2026-12-20T18:00:00Z", location = "Vereinsheim", agenda = new[] { "Berichte" } })).GetProperty("id").GetGuid();
        (await app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/invite", P)).EnsureSuccessStatusCode();
        Task<HttpResponseMessage> AgainAsync(string roles, params Member[] who) => app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/invite-again", roles, new { memberIds = who.Select(m => m.Id) });
        async Task<List<(Guid, bool)>> MissingAsync() => (await app.JsonAsync(HttpMethod.Get, $"/api/meetings/{meeting}/detail", P)).GetProperty("notInvited").EnumerateArray()
            .Select(x => (x.GetProperty("id").GetGuid(), x.GetProperty("mailFailed").GetBoolean())).ToList();
        Task<List<OutboxMail>> MailsAsync() => app.InScopeAsync((_, db) => db.OutboxMails.AsNoTracking().Where(m => m.Kind == GovernanceService.InvitationKind).OrderBy(m => m.To).ToListAsync());

        Assert.Equal(HttpStatusCode.Forbidden, (await AgainAsync("kassier", board[1])).StatusCode);
        Assert.Contains("fehlgeschlagen", await OnboardingApp.ErrorAsync(await AgainAsync(P, board[1]))); // still on its way
        // The mail to Viktor fails finally; his address is corrected afterwards.
        await app.InScopeAsync(async (_, db) =>
        {
            var mail = await db.OutboxMails.SingleAsync(m => m.To == board[1].Email);
            (mail.Status, mail.Attempts) = (OutboxStatus.Failed, 8);
            (await db.SentMails.SingleAsync(s => s.OutboxMailId == mail.Id)).Error = "550 unknown";
            (await db.OutboxMails.SingleAsync(m => m.To == board[0].Email)).Status = OutboxStatus.Sent;
            (await db.Members.SingleAsync(m => m.Id == board[1].Id)).Email = "viktor.neu@example.org";
            await db.SaveChangesAsync();
        });
        Assert.Equivalent(new[] { (board[1].Id, true), (board[2].Id, true) }, await MissingAsync(), strict: true);
        Assert.Contains("keine gültige E-Mail-Adresse", await OnboardingApp.ErrorAsync(await AgainAsync(P, board[2])));
        Assert.Contains("fehlgeschlagen", await OnboardingApp.ErrorAsync(await AgainAsync(P, board[0], board[1]))); // all or nothing

        var results = await Task.WhenAll(AgainAsync(P, board[1]), AgainAsync(P, board[1]));
        Assert.Single(results, r => r.IsSuccessStatusCode);
        var mails = await MailsAsync();
        Assert.Equal([("petra@example.org", OutboxStatus.Sent), ("viktor.neu@example.org", OutboxStatus.Queued)], mails.Select(m => (m.To, m.Status)));
        Assert.Equal(board[2].Id, Assert.Single(await MissingAsync()).Item1);

        // Without an address nothing got as far as the outbox: with one, a first mail goes out.
        await app.InScopeAsync((_, db) => db.Members.Where(m => m.Id == board[2].Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.Email, "kurt@example.org")));
        var answer = await AgainAsync(P, board[2]);
        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
        Assert.Equal(3, (await MailsAsync()).Count);
        Assert.Empty(await MissingAsync());
        Assert.Equal(3, (await app.InScopeAsync((_, db) => db.Meetings.SingleAsync())).InvitedCount);

        app.Clock.Now = new(2026, 12, 20, 19, 0, 0, TimeSpan.Zero);
        Assert.Contains("schon begonnen", await OnboardingApp.ErrorAsync(await AgainAsync(P, board[1])));
    }

    [Fact]
    public async Task An_invitation_from_before_the_link_was_stored_is_found_by_its_address()
    {
        await using var app = new OnboardingApp(pg);
        var board = await app.InScopeAsync((_, db) => Officers.AddAsync(db, ("petra", "Präsident"), ("viktor", "Vizepräsident")));
        var meeting = (await app.JsonAsync(HttpMethod.Post, "/api/meetings", P, new { body = "Praesidium", startsAt = "2026-12-20T18:00:00Z", location = "Vereinsheim", agenda = new[] { "Berichte" } })).GetProperty("id").GetGuid();
        (await app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/invite", P)).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (_, db) =>
        {
            await db.AssemblyInvitations.ExecuteDeleteAsync();
            await db.SentMails.Where(s => s.To == board[1].Email).ExecuteUpdateAsync(s => s.SetProperty(x => x.Error, "550"));
            await db.OutboxMails.Where(s => s.To == board[1].Email).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, OutboxStatus.Failed));
        });
        (await app.SendAsync(HttpMethod.Post, $"/api/meetings/{meeting}/invite-again", P, new { memberIds = new[] { board[1].Id } })).EnsureSuccessStatusCode();
        Assert.Equal(2, await app.InScopeAsync((_, db) => db.OutboxMails.CountAsync(m => m.Kind == GovernanceService.InvitationKind)));
        Assert.Empty((await app.JsonAsync(HttpMethod.Get, $"/api/meetings/{meeting}/detail", P)).GetProperty("notInvited").EnumerateArray());
    }
}
