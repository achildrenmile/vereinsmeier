using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Members;

/// <summary>History entry: fee category or proof of an active member changed by a person (UC-M-03). Claims that exist stay as they are.</summary>
public sealed class MemberFeeChange : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MemberId { get; set; }
    public string FromCategory { get; set; } = "";
    public string ToCategory { get; set; } = "";
    public DateOnly? FromProofUntil { get; set; }
    public DateOnly? ToProofUntil { get; set; }
    [AuditRedacted] public string Reason { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
    public string RecordedBy { get; set; } = "";
}

public sealed record FeeCategoryInput(string? Category, DateOnly? ProofUntil, string? Reason, bool ConfirmWarnings = false);

/// <param name="Problem">Why the member cannot get this category; null: possible.</param>
/// <param name="Warnings">What a person has to confirm first.</param>
public sealed record FeeCategoryChoice(string Key, string Label, decimal Amount, bool RequiresProof, string? Problem, List<string> Warnings);

public sealed record FeeChangeDto(DateTimeOffset At, string By, string From, string To, DateOnly? FromProofUntil, DateOnly? ToProofUntil, string Reason);

/// <param name="ChargedToday">Category a fee run due today would charge; differs from the current one after the age limit or an expired proof.</param>
/// <param name="PaidBy">The person who pays for the household; then the category is changed there.</param>
public sealed record FeeCategoryDto(string Category, string Label, DateOnly? ProofUntil, string ChargedToday, Guid? PaidById, string? PaidBy, bool CanChange,
    List<FeeCategoryChoice> Choices, List<FeeChangeDto> History);

/// <param name="Until">Null: no date is recorded at all.</param>
public sealed record ExpiringProofDto(Guid MemberId, int? Number, string Name, string Category, DateOnly? Until, bool Expired, string ChargedInstead);

/// <summary>
/// UC-M-03: the Präsidium changes the fee category or the proof of an active member. It counts from the next fee run;
/// <see cref="FeeRules"/> still decides on the due date, so age limits and expired proofs need no change here.
/// </summary>
public sealed class FeeCategoryService(VereinsDb db, ICurrentActor actor, TimeProvider clock, IOptions<ClubOptions> club)
{
    private const int MaxProofYears = 10;
    private ClubOptions Club => club.Value;
    private DateOnly Today => ClubTime.Today(clock);

    public async Task<FeeCategoryDto?> GetAsync(Guid memberId, CancellationToken ct = default)
    {
        var m = await db.Members.AsNoTracking().FirstOrDefaultAsync(x => x.Id == memberId, ct);
        if (m is null || m.AnonymisedAt is not null) return null;
        var payer = m.HouseholdHeadId is { } headId ? await db.Members.AsNoTracking().FirstOrDefaultAsync(x => x.Id == headId, ct) : null;
        var canChange = m.Status == MemberStatus.Active && m.HouseholdHeadId is null;
        var choices = new List<FeeCategoryChoice>();
        if (canChange)
        {
            var dependants = await DependantsAsync(m, ct);
            choices.AddRange(Club.FeeCategories.Select(c => new FeeCategoryChoice(c.Key, c.Label, c.Amount, c.RequiresProof, AgeProblem(m, c), Warnings(m, c, dependants))));
        }
        var history = await db.MemberFeeChanges.AsNoTracking().Where(c => c.MemberId == memberId).OrderByDescending(c => c.RecordedAt).ToListAsync(ct);
        return new(m.FeeCategory, Label(m.FeeCategory), m.ExemptionProofUntil,
            Find(m.FeeCategory) is null ? Label(m.FeeCategory) : FeeRules.EffectiveCategory(m, Today, Club).Label,
            payer?.Id, payer?.FullName, canChange, choices,
            history.Select(c => new FeeChangeDto(c.RecordedAt, c.RecordedBy, Label(c.FromCategory), Label(c.ToCategory), c.FromProofUntil, c.ToProofUntil, c.Reason)).ToList());
    }

    public async Task ChangeAsync(Guid memberId, FeeCategoryInput input, CancellationToken ct = default)
    {
        var reason = Input.Required(input.Reason, "Begründung", 500);
        var category = Find(input.Category) ?? throw new DomainException("Diese Beitragskategorie gibt es nicht.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Two people may change the same member at once: the second one waits here and sees the new values.
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM members WHERE id = {memberId} FOR UPDATE", ct);
        var m = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        await db.Entry(m).ReloadAsync(ct);
        if (m.Status != MemberStatus.Active) throw new DomainException("Nur bei aktiven Mitgliedern kann die Beitragskategorie geändert werden.");
        if (m.HouseholdHeadId is { } headId)
            throw new DomainException($"Den Beitrag für diesen Haushalt zahlt {await db.Members.Where(x => x.Id == headId).Select(x => x.FirstName + " " + x.LastName).FirstOrDefaultAsync(ct) ?? "eine andere Person"}. "
                + "Bitte die Kategorie dort ändern.");
        if (AgeProblem(m, category) is { } problem) throw new DomainException(problem);

        DateOnly? proof = null;
        if (category.RequiresProof)
        {
            proof = input.ProofUntil ?? throw new DomainException($"Für die Kategorie „{category.Label}“ fehlt das Datum, bis zu dem der Nachweis gilt.");
            if (proof < Today) throw new DomainException("Der Nachweis ist bereits abgelaufen.");
            if (proof > Today.AddYears(MaxProofYears)) throw new DomainException("Das Datum des Nachweises liegt zu weit in der Zukunft.");
        }
        if (category.Key == m.FeeCategory && proof == m.ExemptionProofUntil) throw new DomainException("Es hat sich nichts geändert.");
        if (category.Key != m.FeeCategory && !input.ConfirmWarnings && Warnings(m, category, await DependantsAsync(m, ct)) is { Count: > 0 } warnings)
            throw new DomainException("Bitte zuerst bestätigen: " + string.Join(" ", warnings));

        db.MemberFeeChanges.Add(new MemberFeeChange
        {
            MemberId = m.Id, FromCategory = m.FeeCategory, ToCategory = category.Key, FromProofUntil = m.ExemptionProofUntil, ToProofUntil = proof,
            Reason = reason, RecordedAt = clock.GetUtcNow(), RecordedBy = actor.Name,
        });
        m.FeeCategory = category.Key;
        m.ExemptionProofUntil = proof;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Paying members whose proof is missing, has expired or expires within the warning period.</summary>
    public async Task<List<ExpiringProofDto>> ExpiringAsync(CancellationToken ct = default)
    {
        var keys = Club.FeeCategories.Where(c => c.RequiresProof).Select(c => c.Key).ToList();
        var limit = Today.AddDays(Club.ExemptionProofWarningDays);
        var members = await db.Members.AsNoTracking()
            .Where(m => m.Status == MemberStatus.Active && m.HouseholdHeadId == null && keys.Contains(m.FeeCategory) && (m.ExemptionProofUntil == null || m.ExemptionProofUntil <= limit))
            .OrderBy(m => m.ExemptionProofUntil).ThenBy(m => m.Number).ToListAsync(ct);
        return members.Where(m => Club.PaysFee(m.Type)).Select(m => new ExpiringProofDto(m.Id, m.Number, m.FullName, Label(m.FeeCategory), m.ExemptionProofUntil,
            m.ExemptionProofUntil < Today, FeeRules.EffectiveCategory(m.FeeCategory, m.BirthDate, null, Today, Club).Label)).ToList();
    }

    private FeeCategoryOption? Find(string? key) => Club.FeeCategories.FirstOrDefault(c => c.Key == key);
    private string Label(string key) => Find(key)?.Label ?? key;

    private string? AgeProblem(Member m, FeeCategoryOption c)
    {
        if (c.MaxAge is not { } max) return null;
        if (m.BirthDate is not { } birth) return $"Für die Kategorie „{c.Label}“ fehlt das Geburtsdatum des Mitglieds.";
        return FeeRules.Age(birth, Today) > max ? $"Die Kategorie „{c.Label}“ gilt nur bis {max} Jahre." : null;
    }

    private Task<List<Member>> DependantsAsync(Member m, CancellationToken ct) =>
        db.Members.AsNoTracking().Where(x => x.HouseholdHeadId == m.Id && x.Status == MemberStatus.Active).OrderBy(x => x.Number).ToListAsync(ct);

    private List<string> Warnings(Member m, FeeCategoryOption to, List<Member> dependants)
    {
        var warnings = new List<string>();
        var paying = dependants.Where(d => Club.PaysFee(d.Type)).ToList();
        if (to.Key != ApplicationRules.FamilyCategory && paying.Count > 0)
            warnings.Add($"{m.FullName} zahlt auch für {string.Join(", ", paying.Select(d => d.FullName))}. Mit der Kategorie „{to.Label}“ wird für den ganzen Haushalt nur dieser Beitrag vorgeschrieben.");
        if (to.Key == ApplicationRules.FamilyCategory && dependants.Count == 0)
            warnings.Add($"Zu {m.FullName} ist keine weitere Person im Haushalt eingetragen.");
        if (!Club.PaysFee(m.Type))
            warnings.Add($"{MemberTypes.PluralLabel(m.Type)} zahlen derzeit keinen Beitrag. Die Kategorie wirkt erst, wenn sich die Mitgliedsart ändert.");
        return warnings;
    }
}

public static class FeeCategoryEndpoints
{
    public static RouteGroupBuilder MapFeeCategories(this RouteGroupBuilder api)
    {
        var members = api.MapGroup("/members").RequireAuthorization(Policies.Praesidium);
        members.MapGet("/expiring-proofs", (FeeCategoryService s, CancellationToken ct) => s.ExpiringAsync(ct));
        members.MapGet("/{id:guid}/fee-category", async (Guid id, FeeCategoryService s, CancellationToken ct) =>
            await s.GetAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());
        members.MapPost("/{id:guid}/fee-category", async (Guid id, FeeCategoryInput input, FeeCategoryService s, CancellationToken ct) =>
        {
            await s.ChangeAsync(id, input, ct);
            return Results.Ok(await s.GetAsync(id, ct));
        });
        return api;
    }
}
