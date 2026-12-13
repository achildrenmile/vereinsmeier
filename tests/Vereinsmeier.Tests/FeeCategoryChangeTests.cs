using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

/// <summary>UC-M-03: change of the fee category and the proof of an active member.</summary>
[Trait("Category", "Integration")]
public class FeeCategoryChangeTests(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string Secret = "Inskription an der Musterschule";

    private static async Task<Member> SeedAsync(OnboardingApp app, Action<Member>? change = null)
    {
        var m = OnboardingApp.Member(2, "Anna", "Musterfrau", "anna@example.org");
        m.BirthDate = new DateOnly(2004, 5, 1);
        change?.Invoke(m);
        await app.InScopeAsync((_, db) => { db.Members.Add(m); return db.SaveChangesAsync(); });
        return m;
    }

    private static Task<HttpResponseMessage> ChangeAsync(OnboardingApp app, Guid id, string category, string? proof, string? reason = Secret, bool confirm = false, string roles = "praesident") =>
        app.SendAsync(HttpMethod.Post, $"/api/members/{id}/fee-category", roles, new { category, proofUntil = proof, reason, confirmWarnings = confirm });

    [Fact]
    public async Task The_new_category_counts_from_the_next_run_and_existing_claims_stay()
    {
        await using var app = new OnboardingApp(pg);
        var m = await SeedAsync(app);
        await app.InScopeAsync((sp, _) => sp.GetRequiredService<FeeService>().CreateRunAsync(2026, new(2026, 12, 31)));

        var proofKey = await ProofCategoryAsync(app, m.Id);
        var dto = await (await ChangeAsync(app, m.Id, proofKey, "2027-09-30")).EnsureSuccessStatusCode().Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(dto);
        var entry = Assert.Single(doc.RootElement.GetProperty("history").EnumerateArray());
        Assert.Equal(Secret, entry.GetProperty("reason").GetString());

        await app.InScopeAsync(async (sp, db) =>
        {
            var claim = await db.FeeClaims.SingleAsync();
            Assert.Equal(("single", ClaimStatus.Open), (claim.Category, claim.Status));
            var line = Assert.Single(await sp.GetRequiredService<FeeService>().PreviewAsync(2027, new(2027, 2, 28)));
            Assert.Equal(proofKey, line.Category);
            // The proof has expired on this due date: the normal fee, without any further change.
            Assert.NotEqual(proofKey, Assert.Single(await sp.GetRequiredService<FeeService>().PreviewAsync(2027, new(2027, 12, 1))).Category);
            var audit = await db.AuditEntries.Where(a => a.Entity == nameof(MemberFeeChange)).SingleAsync();
            Assert.DoesNotContain(Secret, audit.Changes);
        });
    }

    private static async Task<string> ProofCategoryAsync(OnboardingApp app, Guid id) =>
        (await app.JsonAsync(HttpMethod.Get, $"/api/members/{id}/fee-category", "praesident")).GetProperty("choices").EnumerateArray()
            .First(c => c.GetProperty("requiresProof").GetBoolean() && c.GetProperty("problem").ValueKind == JsonValueKind.Null).GetProperty("key").GetString()!;

    [Fact]
    public async Task Proof_age_reason_and_status_are_checked()
    {
        await using var app = new OnboardingApp(pg);
        var m = await SeedAsync(app);
        var proofKey = await ProofCategoryAsync(app, m.Id);

        Assert.Contains("fehlt das Datum", await OnboardingApp.ErrorAsync(await ChangeAsync(app, m.Id, proofKey, null)));
        Assert.Contains("abgelaufen", await OnboardingApp.ErrorAsync(await ChangeAsync(app, m.Id, proofKey, "2026-12-11")));
        Assert.Contains("Begründung fehlt", await OnboardingApp.ErrorAsync(await ChangeAsync(app, m.Id, proofKey, "2027-09-30", " ")));
        Assert.Contains("gibt es nicht", await OnboardingApp.ErrorAsync(await ChangeAsync(app, m.Id, "unbekannt", null)));
        Assert.Contains("nichts geändert", await OnboardingApp.ErrorAsync(await ChangeAsync(app, m.Id, "single", null)));
        var youth = (await app.JsonAsync(HttpMethod.Get, $"/api/members/{m.Id}/fee-category", "praesident")).GetProperty("choices").EnumerateArray()
            .First(c => c.GetProperty("problem").ValueKind == JsonValueKind.String);
        Assert.Contains("gilt nur bis", await OnboardingApp.ErrorAsync(await ChangeAsync(app, m.Id, youth.GetProperty("key").GetString()!, null)));

        await app.InScopeAsync(async (_, db) => { (await db.Members.SingleAsync()).Status = MemberStatus.Left; await db.SaveChangesAsync(); });
        Assert.Contains("aktiven Mitgliedern", await OnboardingApp.ErrorAsync(await ChangeAsync(app, m.Id, proofKey, "2027-09-30")));
        Assert.Equal(0, await app.InScopeAsync((_, db) => db.MemberFeeChanges.CountAsync()));
    }

    [Fact]
    public async Task In_a_household_only_the_payer_has_a_category_and_leaving_the_family_fee_needs_a_confirmation()
    {
        await using var app = new OnboardingApp(pg);
        var head = await SeedAsync(app, m => m.FeeCategory = "family");
        var bert = OnboardingApp.Member(3, "Bert", "Musterfrau", "bert@example.org");
        bert.HouseholdHeadId = head.Id;
        await app.InScopeAsync((_, db) => { db.Members.Add(bert); return db.SaveChangesAsync(); });

        Assert.Contains("Anna Musterfrau", await OnboardingApp.ErrorAsync(await ChangeAsync(app, bert.Id, "family", null)));
        Assert.Contains("Bitte zuerst bestätigen", await OnboardingApp.ErrorAsync(await ChangeAsync(app, head.Id, "single", null)));
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(app, head.Id, "single", null, confirm: true)).StatusCode);
    }

    [Fact]
    public async Task Missing_and_expiring_proofs_are_listed_until_a_new_one_is_entered()
    {
        await using var app = new OnboardingApp(pg);
        var m = await SeedAsync(app);
        var key = await ProofCategoryAsync(app, m.Id);
        await app.InScopeAsync(async (_, db) =>
        {
            var x = await db.Members.SingleAsync();
            (x.FeeCategory, x.ExemptionProofUntil) = (key, new DateOnly(2026, 12, 20));
            var missing = OnboardingApp.Member(3, "Bert", "Beispiel", "bert@example.org");
            missing.FeeCategory = key;
            var later = OnboardingApp.Member(4, "Cora", "Beispiel", "cora@example.org");
            (later.FeeCategory, later.ExemptionProofUntil) = (key, new DateOnly(2027, 9, 30));
            db.Members.AddRange(missing, later);
            await db.SaveChangesAsync();
        });
        async Task<List<string?>> NamesAsync() => (await app.JsonAsync(HttpMethod.Get, "/api/members/expiring-proofs", "praesident")).EnumerateArray().Select(p => p.GetProperty("name").GetString()).Order().ToList();

        Assert.Equal(["Anna Musterfrau", "Bert Beispiel"], await NamesAsync());
        (await ChangeAsync(app, m.Id, key, "2027-09-30")).EnsureSuccessStatusCode();
        Assert.Equal(["Bert Beispiel"], await NamesAsync());
    }

    [Theory]
    [InlineData("kassier")]
    [InlineData("rechnungspruefer")]
    [InlineData("mitglied")]
    public async Task Only_the_Praesidium_may_read_or_change_it(string role)
    {
        await using var app = new OnboardingApp(pg);
        var m = await SeedAsync(app);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeAsync(app, m.Id, "family", null, roles: role)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, $"/api/members/{m.Id}/fee-category", role)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Get, "/api/members/expiring-proofs", role)).StatusCode);
    }

    [Fact]
    public async Task The_export_has_the_history_and_the_anonymisation_removes_it()
    {
        await using var app = new OnboardingApp(pg);
        var m = await SeedAsync(app);
        (await ChangeAsync(app, m.Id, await ProofCategoryAsync(app, m.Id), "2027-09-30")).EnsureSuccessStatusCode();
        await app.InScopeAsync(async (sp, db) =>
        {
            var member = await db.Members.SingleAsync();
            Assert.Contains(Secret, JsonSerializer.Serialize(await sp.GetRequiredService<SelfService>().ExportAsync(member), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            (member.Status, member.ExitDate) = (MemberStatus.Left, new DateOnly(2020, 1, 1));
            await db.SaveChangesAsync();
            await sp.GetRequiredService<RetentionService>().RunAsync();
            Assert.NotNull((await db.Members.AsNoTracking().SingleAsync()).AnonymisedAt);
            Assert.Equal(0, await db.MemberFeeChanges.CountAsync());
        });
    }
}
