using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public sealed record DeclarationDto(Guid Id, DeclarationKind Kind, string Text, string TextVersion, int? PrivacyInformationNumber, DateTimeOffset GivenAt, DateTimeOffset? RevokedAt)
{
    public static DeclarationDto From(Declaration d) => new(d.Id, d.Kind, d.Text, d.TextVersion, d.PrivacyInformationNumber, d.GivenAt, d.RevokedAt);
}

/// <summary>A member's own declarations; only the consents to photos and to advertising can be revoked.</summary>
public sealed class MemberDeclarations(VereinsDb db, PraesidiumMail mail, Privacy.PrivacySettingsService privacy, TimeProvider clock)
{
    public const string RevokedKind = "photo-consent-revoked";
    public const string AdvertisingRevokedKind = "advertising-consent-revoked";

    public async Task<List<DeclarationDto>> ListAsync(Member member, CancellationToken ct = default) =>
        (await db.Declarations.AsNoTracking().Where(d => d.MemberId == member.Id).OrderBy(d => d.GivenAt).ThenBy(d => d.Kind).ToListAsync(ct))
        .Select(DeclarationDto.From).ToList();

    /// <summary>Null if the member has no such declaration. A repeated revocation keeps the first date and sends no second mail.</summary>
    public async Task<DeclarationDto?> RevokeAsync(Member member, Guid id, CancellationToken ct = default)
    {
        var d = await db.Declarations.FirstOrDefaultAsync(x => x.Id == id && x.MemberId == member.Id, ct);
        if (d is null) return null;
        if (d.Kind == DeclarationKind.Advertising)
        {
            await RevokeAdvertisingAsync(member, ct);
            return DeclarationDto.From(d);
        }
        if (d.Kind != DeclarationKind.Photo) throw new DomainException("Nur die Einwilligungen zu Fotos und zu Werbung können widerrufen werden.");
        if (d.RevokedAt is not null) return DeclarationDto.From(d);
        d.RevokedAt = clock.GetUtcNow();
        var body = $"Hallo,\n\n{member.FullName}{(member.Number is null ? "" : $" (Mitgliedsnummer {member.Number})")} hat die Einwilligung zur Veröffentlichung von Fotos widerrufen.\n\n"
            + "Bitte entfernt Fotos, auf denen das Mitglied zu sehen ist, von Website und sozialen Medien und veröffentlicht keine neuen.\n\nvereinsmeier";
        foreach (var to in await privacy.RecipientsAsync(ct))
            await mail.QueueAsync(to, "Foto-Einwilligung widerrufen", body, RevokedKind, d.Id, ct: ct);
        await db.SaveChangesAsync(ct);
        return DeclarationDto.From(d);
    }

    /// <summary>
    /// Withdraws every open advertising consent of the member; the next advertising mail leaves the member out (UC-N-01).
    /// Returns how many there were; a repeated call finds none and sends no second mail to the contact person.
    /// </summary>
    public async Task<int> RevokeAdvertisingAsync(Member member, CancellationToken ct = default)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await CircularMails.CircularMailMapping.LockAsync(db, ct);
        var ids = await db.Declarations.Where(x => x.MemberId == member.Id && x.Kind == DeclarationKind.Advertising && x.RevokedAt == null).Select(x => x.Id).ToListAsync(ct);
        foreach (var id in ids) (await db.Declarations.FindAsync([id], ct))!.RevokedAt = clock.GetUtcNow();
        if (ids.Count > 0)
        {
            var body = $"Hallo,\n\n{member.FullName}{(member.Number is null ? "" : $" (Mitgliedsnummer {member.Number})")} hat die Einwilligung zu Werbung per E-Mail widerrufen.\n\n"
                + "Rundschreiben mit Werbung gehen ab jetzt nicht mehr an diese Person. Bitte beachtet das auch bei Listen außerhalb der App.\n\nvereinsmeier";
            foreach (var to in await privacy.RecipientsAsync(ct))
                await mail.QueueAsync(to, "Einwilligung zu Werbung widerrufen", body, AdvertisingRevokedKind, ids[0], ct: ct);
            await db.SaveChangesAsync(ct);
        }
        if (tx is not null) await tx.CommitAsync(ct);
        return ids.Count;
    }
}
