using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Api.Members;

/// <summary>History entry: the Präsidium corrected personal data of a member (UC-M-06). It names the fields; the values are only in the member record and its audit entry.</summary>
public sealed class MemberCorrection : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MemberId { get; set; }
    /// <summary>Names of the changed properties of <see cref="Member"/>.</summary>
    public List<string> Fields { get; set; } = [];
    [AuditRedacted] public string Reason { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
    public string RecordedBy { get; set; } = "";
}

/// <param name="Version">From <see cref="MemberDataDto.Version"/>: the data the person saw when starting the correction.</param>
public sealed record MemberDataInput(string? FirstName, string? LastName, DateOnly? BirthDate, string? CallSign, string? Street, string? PostalCode, string? City,
    string? Phone, string? Email, string? Reason, string? Version);

public sealed record CorrectionDto(DateTimeOffset At, string By, List<string> Fields, string Reason);

/// <param name="Login">Username of the linked login; its address at the login service is not changed here.</param>
/// <param name="RequestedEmail">The member asked for this address and the Präsidium has not decided yet.</param>
public sealed record MemberDataDto(string FirstName, string LastName, DateOnly? BirthDate, string? CallSign, string? Street, string? PostalCode, string? City,
    string? Phone, string Email, string Version, string? Login, string? RequestedEmail, List<CorrectionDto> History);

/// <summary>UC-M-06, UC-P-03: the Präsidium corrects the personal data of a member, with a reason.</summary>
public sealed class MemberCorrectionService(VereinsDb db, ICurrentActor actor, TimeProvider clock, IOptions<ClubOptions> club)
{
    private static readonly Dictionary<string, string> Labels = new()
    {
        [nameof(Member.FirstName)] = "Vorname", [nameof(Member.LastName)] = "Nachname", [nameof(Member.BirthDate)] = "Geburtsdatum", [nameof(Member.CallSign)] = "Rufzeichen",
        [nameof(Member.Street)] = "Straße", [nameof(Member.PostalCode)] = "PLZ", [nameof(Member.City)] = "Ort", [nameof(Member.Phone)] = "Telefon", [nameof(Member.Email)] = "E-Mail",
    };

    /// <summary>Changes with every value that can be corrected here, so nobody overwrites a change they have not seen.</summary>
    private static string Version(Member m) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
        new object?[] { m.Id, m.FirstName, m.LastName, m.BirthDate, m.CallSign, m.Street, m.PostalCode, m.City, m.Phone, m.Email }))))[..32];

    public async Task<MemberDataDto?> GetAsync(Guid memberId, CancellationToken ct = default)
    {
        var m = await db.Members.AsNoTracking().FirstOrDefaultAsync(x => x.Id == memberId, ct);
        if (m is null || m.AnonymisedAt is not null) return null;
        var link = await db.AccountLinks.AsNoTracking().FirstOrDefaultAsync(l => l.MemberId == memberId && l.Status == LinkStatus.Confirmed, ct);
        var history = await db.MemberCorrections.AsNoTracking().Where(c => c.MemberId == memberId).OrderByDescending(c => c.RecordedAt).ToListAsync(ct);
        return new(m.FirstName, m.LastName, m.BirthDate, m.CallSign, m.Street, m.PostalCode, m.City, m.Phone, m.Email, Version(m), link?.Username, link?.RequestedEmail,
            history.Select(c => new CorrectionDto(c.RecordedAt, c.RecordedBy, c.Fields.Select(f => Labels.GetValueOrDefault(f, f)).ToList(), c.Reason)).ToList());
    }

    public async Task CorrectAsync(Guid memberId, MemberDataInput input, CancellationToken ct = default)
    {
        var reason = Input.Required(input.Reason, "Begründung", 500);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await TakeoverModel.LockAsync(db, ct);
        // Two people may correct the same member at once: the second one waits here and is told about the first change.
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM members WHERE id = {memberId} FOR UPDATE", ct);
        var m = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        await db.Entry(m).ReloadAsync(ct);
        if (m.AnonymisedAt is not null) throw new DomainException("Das Mitglied ist schon anonymisiert.");
        if (input.Version != Version(m)) throw new DbUpdateConcurrencyException("The member was changed since it was read.");

        // Only what changes is checked: an old value that would not pass today must not block another correction.
        var errors = new List<string>();
        var fields = new List<string>();
        var oldName = m.FullName;
        void Set<T>(string field, T now, T old, Func<T> check, Action<T> apply)
        {
            if (EqualityComparer<T>.Default.Equals(now, old)) return;
            var known = errors.Count;
            var value = check();
            if (errors.Count > known || EqualityComparer<T>.Default.Equals(value, old)) return;
            apply(value);
            fields.Add(field);
        }
        static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        Set<string?>(nameof(Member.FirstName), Clean(input.FirstName), m.FirstName, () => ApplicationRules.Name(input.FirstName, "Vorname", errors), v => m.FirstName = v!);
        Set<string?>(nameof(Member.LastName), Clean(input.LastName), m.LastName, () => ApplicationRules.Name(input.LastName, "Nachname", errors), v => m.LastName = v!);
        Set(nameof(Member.BirthDate), input.BirthDate, m.BirthDate, () => BirthDate(input.BirthDate, m, errors), v => m.BirthDate = v);
        Set(nameof(Member.CallSign), Clean(input.CallSign), m.CallSign, () => ApplicationRules.CallSign(input.CallSign, errors), v => m.CallSign = v);
        Set(nameof(Member.Street), Clean(input.Street), m.Street, () => Input.Optional(input.Street, "Straße", 200), v => m.Street = v);
        Set(nameof(Member.PostalCode), Clean(input.PostalCode), m.PostalCode, () => Input.Optional(input.PostalCode, "PLZ", 10), v => m.PostalCode = v);
        Set(nameof(Member.City), Clean(input.City), m.City, () => Input.Optional(input.City, "Ort", 100), v => m.City = v);
        Set(nameof(Member.Phone), Clean(input.Phone), m.Phone, () => ApplicationRules.Phone(input.Phone, "Telefon", errors), v => m.Phone = v);
        var oldEmail = m.Email;
        Set<string?>(nameof(Member.Email), Clean(input.Email) ?? "", m.Email, () => ApplicationRules.Email(input.Email, "E-Mail", errors) ?? "", v => m.Email = v!);
        if (errors.Count > 0) throw new DomainException(string.Join(" ", errors));
        if (fields.Count == 0) throw new DomainException("Es hat sich nichts geändert.");
        if (m.Email != oldEmail) await RequireEmailAsync(m, ct);
        if (m.FullName != oldName) await MinutesPeople.KeepNameAsync(db, m, oldName, club.Value.Offices, ct);

        db.MemberCorrections.Add(new MemberCorrection { MemberId = m.Id, Fields = fields, Reason = reason, RecordedAt = clock.GetUtcNow(), RecordedBy = actor.Name });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private DateOnly? BirthDate(DateOnly? value, Member m, List<string> errors)
    {
        if (value is null) return null;
        var birth = ApplicationRules.BirthDate(value, "Geburtsdatum", ClubTime.Today(clock), errors);
        if (birth > m.EntryDate) errors.Add("Das Geburtsdatum liegt nach dem Eintritt.");
        return birth;
    }

    /// <summary>
    /// The rules of a change the member asks for (<see cref="AccountLinkService.ConfirmEmailChangeAsync"/>) apply here too: nobody else uses the
    /// address, and an open request is decided first. The link itself follows the account id, so it stays.
    /// </summary>
    private async Task RequireEmailAsync(Member m, CancellationToken ct)
    {
        var link = await db.AccountLinks.FirstOrDefaultAsync(l => l.MemberId == m.Id && l.Status == LinkStatus.Confirmed, ct);
        if (link?.RequestedEmail is not null)
            throw new DomainException("Das Mitglied hat selbst eine neue E-Mail-Adresse beantragt. Bitte zuerst unter „Zugänge & DSGVO“ darüber entscheiden.");
        if (m.Email == "")
        {
            if (link is not null) throw new DomainException("Das Mitglied hat einen Login. Die E-Mail-Adresse kann geändert, aber nicht gelöscht werden.");
            return;
        }
        await AccountLinkService.RequireFreeAddressAsync(db, m.Id, m.Email, ct);
    }
}

public static class MemberCorrectionEndpoints
{
    public static RouteGroupBuilder MapMemberCorrections(this RouteGroupBuilder api)
    {
        var members = api.MapGroup("/members").RequireAuthorization(Policies.Praesidium);
        members.MapGet("/{id:guid}/data", async (Guid id, MemberCorrectionService s, CancellationToken ct) =>
            await s.GetAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());
        members.MapPost("/{id:guid}/data", async (Guid id, MemberDataInput input, MemberCorrectionService s, CancellationToken ct) =>
        {
            await s.CorrectAsync(id, input, ct);
            return Results.Ok(await s.GetAsync(id, ct));
        });
        return api;
    }
}
