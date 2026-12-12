using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public sealed record DeclarationDto(Guid Id, DeclarationKind Kind, string Text, string TextVersion, int? PrivacyInformationNumber, DateTimeOffset GivenAt, DateTimeOffset? RevokedAt)
{
    public static DeclarationDto From(Declaration d) => new(d.Id, d.Kind, d.Text, d.TextVersion, d.PrivacyInformationNumber, d.GivenAt, d.RevokedAt);
}

/// <summary>A member's own declarations; only the photo consent can be revoked.</summary>
public sealed class MemberDeclarations(VereinsDb db, PraesidiumMail mail, Privacy.PrivacySettingsService privacy, TimeProvider clock)
{
    public const string RevokedKind = "photo-consent-revoked";

    public async Task<List<DeclarationDto>> ListAsync(Member member, CancellationToken ct = default) =>
        (await db.Declarations.AsNoTracking().Where(d => d.MemberId == member.Id).OrderBy(d => d.GivenAt).ThenBy(d => d.Kind).ToListAsync(ct))
        .Select(DeclarationDto.From).ToList();

    /// <summary>Null if the member has no such declaration. A repeated revocation keeps the first date and sends no second mail.</summary>
    public async Task<DeclarationDto?> RevokeAsync(Member member, Guid id, CancellationToken ct = default)
    {
        var d = await db.Declarations.FirstOrDefaultAsync(x => x.Id == id && x.MemberId == member.Id, ct);
        if (d is null) return null;
        if (d.Kind != DeclarationKind.Photo) throw new DomainException("Nur die Einwilligung zu Fotos kann widerrufen werden.");
        if (d.RevokedAt is not null) return DeclarationDto.From(d);
        d.RevokedAt = clock.GetUtcNow();
        var body = $"Hallo,\n\n{member.FullName}{(member.Number is null ? "" : $" (Mitgliedsnummer {member.Number})")} hat die Einwilligung zur Veröffentlichung von Fotos widerrufen.\n\n"
            + "Bitte entfernt Fotos, auf denen das Mitglied zu sehen ist, von Website und sozialen Medien und veröffentlicht keine neuen.\n\nvereinsmeier";
        foreach (var to in await privacy.RecipientsAsync(ct))
            await mail.QueueAsync(to, "Foto-Einwilligung widerrufen", body, RevokedKind, d.Id, ct: ct);
        await db.SaveChangesAsync(ct);
        return DeclarationDto.From(d);
    }
}
