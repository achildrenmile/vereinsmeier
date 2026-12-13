using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.CircularMails;

/// <param name="Information">The member gets club information.</param>
/// <param name="AdvertisingSince">Null: no valid consent.</param>
/// <param name="ConsentText">What the member agrees to when giving the consent now.</param>
public sealed record MailPreferencesDto(bool Information, DateTimeOffset? InformationOffSince, DateTimeOffset? AdvertisingSince, string ConsentText, string ConsentTextVersion);

/// <param name="ConsentTextVersion">Version of the text that was shown; needed to give the consent.</param>
public sealed record AdvertisingInput(bool Consent, string? ConsentTextVersion);

public sealed record InformationMailsInput(bool Wanted);

public sealed record StopLinkDto(CircularMailKind Kind, bool Stopped);

/// <summary>Which voluntary mails a member wants (UC-N-01, UC-P-05). Notices the club has to send are not affected.</summary>
public sealed class MailPreferences(VereinsDb db, MailPreferenceLinks links, MemberDeclarations declarations, IOptionsSnapshot<ClubOptions> club, TimeProvider clock)
{
    /// <summary>§ 4 (4) DSG: from this age on a person can consent alone.</summary>
    public const int ConsentAge = 14;

    public async Task<MailPreferencesDto> GetAsync(Member m, CancellationToken ct = default)
    {
        var latest = (await db.Declarations.AsNoTracking().Where(d => d.MemberId == m.Id && d.Kind == DeclarationKind.Advertising).ToListAsync(ct))
            .OrderByDescending(d => d.GivenAt).ThenByDescending(d => d.RevokedAt).FirstOrDefault();
        var o = club.Value.CircularMail;
        return new(m.InformationMailsOffAt is null, m.InformationMailsOffAt, latest is { RevokedAt: null } ? latest.GivenAt : null, o.ConsentText, o.ConsentTextVersion);
    }

    public async Task<MailPreferencesDto> SetInformationAsync(Member m, bool wanted, CancellationToken ct = default)
    {
        // A repeated call keeps the first date.
        m.InformationMailsOffAt = wanted ? null : m.InformationMailsOffAt ?? clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return await GetAsync(m, ct);
    }

    public async Task<MailPreferencesDto> SetAdvertisingAsync(Member m, AdvertisingInput input, CancellationToken ct = default)
    {
        if (!input.Consent)
        {
            await declarations.RevokeAdvertisingAsync(m, ct);
            return await GetAsync(m, ct);
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await CircularMailMapping.LockAsync(db, ct);
        var o = club.Value.CircularMail;
        if (input.ConsentTextVersion != o.ConsentTextVersion) throw new DomainException("Der Text der Einwilligung wurde inzwischen geändert. Bitte lade die Seite neu und lies ihn noch einmal.");
        if (m.BirthDate is { } birth && birth.AddYears(ConsentAge) > ClubTime.Today(clock)) throw new DomainException($"Diese Einwilligung ist erst ab {ConsentAge} Jahren möglich.");
        if ((await GetAsync(m, ct)).AdvertisingSince is null)
        {
            db.Declarations.Add(new Declaration
            {
                MemberId = m.Id, Kind = DeclarationKind.Advertising, Text = o.ConsentText, TextVersion = o.ConsentTextVersion,
                PrivacyInformationNumber = await PrivacyInformationService.CurrentNumberAsync(db, ct), GivenAt = clock.GetUtcNow(),
            });
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return await GetAsync(m, ct);
    }

    /// <summary>What the link in a mail switches off; nothing about the persons.</summary>
    public async Task<StopLinkDto> DescribeAsync(string? token, CancellationToken ct = default)
    {
        var (kind, members) = await ReadAsync(token, ct);
        foreach (var m in members)
            if (kind == CircularMailKind.Information ? m.InformationMailsOffAt is null : (await GetAsync(m, ct)).AdvertisingSince is not null) return new(kind, false);
        return new(kind, true);
    }

    /// <summary>Switches off for everybody the mail was addressed to. Can be repeated.</summary>
    public async Task<StopLinkDto> StopAsync(string? token, CancellationToken ct = default)
    {
        var (kind, members) = await ReadAsync(token, ct);
        foreach (var m in members)
            if (kind == CircularMailKind.Information) await SetInformationAsync(m, false, ct);
            else await declarations.RevokeAdvertisingAsync(m, ct);
        return new(kind, true);
    }

    private async Task<(CircularMailKind Kind, List<Member> Members)> ReadAsync(string? token, CancellationToken ct)
    {
        const string invalid = "Dieser Link ist ungültig.";
        var (kind, ids) = links.Read(token) ?? throw new DomainException(invalid);
        var members = await db.Members.Where(m => ids.Contains(m.Id) && m.AnonymisedAt == null).ToListAsync(ct);
        return members.Count > 0 ? (kind, members) : throw new DomainException(invalid);
    }
}
