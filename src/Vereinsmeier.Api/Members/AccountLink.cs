using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

public enum LinkStatus { Pending, Confirmed, Rejected }

/// <summary>
/// Links a login account (OIDC subject) to a member record (ADR 0002). Requested by the account holder
/// via the email claim, confirmed once by the Präsidium. After confirmation the link follows the subject,
/// so a later email change does not break it.
/// </summary>
public sealed class AccountLink : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>The "sub" claim of the identity provider; stable for the account.</summary>
    public string Subject { get; set; } = "";
    public string Username { get; set; } = "";
    /// <summary>Email claim at the time of the request; candidates are matched by it.</summary>
    public string Email { get; set; } = "";
    public Guid? MemberId { get; set; }
    public LinkStatus Status { get; set; } = LinkStatus.Pending;
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
    /// <summary>Email change requested by the member, waiting for the Präsidium.</summary>
    public string? RequestedEmail { get; set; }
    public DateTimeOffset? EmailChangeRequestedAt { get; set; }
    /// <summary>After the exit a person confirmed that the roles at the login service are gone. The app changes nothing there.</summary>
    public DateOnly? RolesRemovedOn { get; set; }
    public string? RolesRemovedBy { get; set; }
}

/// <summary>The identity of the signed-in account, taken from the token.</summary>
public sealed record AccountIdentity(string Subject, string Username, string? Email, bool EmailVerified)
{
    public static AccountIdentity? From(System.Security.Claims.ClaimsPrincipal user) =>
        user.FindFirst("sub")?.Value is { Length: > 0 } sub
            ? new(sub,
                user.FindFirst("preferred_username")?.Value ?? user.Identity?.Name ?? sub,
                user.FindFirst("email")?.Value?.Trim().ToLowerInvariant(),
                HasVerifiedEmail(user))
            : null;

    /// <summary>Only "true" counts. Without the claim nobody has confirmed the address, so it does not identify the person.</summary>
    public static bool HasVerifiedEmail(System.Security.Claims.ClaimsPrincipal user) =>
        string.Equals(user.FindFirst("email_verified")?.Value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>The address of the account, or null if the identity provider does not report it as verified.</summary>
    public static string? VerifiedEmail(System.Security.Claims.ClaimsPrincipal user) =>
        HasVerifiedEmail(user) ? user.FindFirst("email")?.Value : null;
}

public sealed record LinkCandidate(Guid Id, int? Number, string Name, string Status, DateOnly? EntryDate);

public sealed record PendingLinkDto(Guid Id, string Username, string Email, string Status, DateTimeOffset RequestedAt,
    Guid? MemberId, string? RequestedEmail, DateTimeOffset? EmailChangeRequestedAt, IReadOnlyList<LinkCandidate> Candidates);

public sealed record ConfirmLinkInput(Guid? MemberId);

public sealed class AccountLinkService(VereinsDb db, TimeProvider clock, ICurrentActor actor)
{
    /// <summary>Members that may be linked to an account with this email: not anonymised, admitted at some point.</summary>
    private IQueryable<Member> Candidates(string email) =>
        db.Members.Where(m => m.Email.ToLower() == email && m.AnonymisedAt == null && (m.Status == MemberStatus.Active || m.Status == MemberStatus.Left));

    public Task<AccountLink?> FindAsync(string subject, CancellationToken ct = default) =>
        db.AccountLinks.FirstOrDefaultAsync(l => l.Subject == subject, ct);

    /// <summary>Records a link request. With one matching member it is preselected; with several the Präsidium chooses.</summary>
    public async Task<AccountLink> RequestAsync(AccountIdentity who, CancellationToken ct = default)
    {
        var link = await FindAsync(who.Subject, ct);
        if (link is { Status: LinkStatus.Confirmed or LinkStatus.Pending }) return link;
        if (string.IsNullOrWhiteSpace(who.Email)) throw new DomainException("Dein Zugang hat keine E-Mail-Adresse. Bitte wende dich an das Präsidium.");
        if (!who.EmailVerified) throw new DomainException(
            "Die E-Mail-Adresse deines Zugangs ist noch nicht bestätigt. Bitte bestätige sie über die Nachricht des Anmeldedienstes und melde dich neu an. Hast du keine bekommen, wende dich an das Präsidium.");
        var candidates = await Candidates(who.Email).Select(m => m.Id).ToListAsync(ct);
        if (candidates.Count == 0)
            throw new DomainException("Zu deiner E-Mail-Adresse gibt es keinen Mitgliedseintrag. Bitte wende dich an das Präsidium.");

        if (link is null)
        {
            link = new AccountLink { Subject = who.Subject };
            db.AccountLinks.Add(link);
        }
        link.Username = who.Username;
        link.Email = who.Email;
        link.MemberId = candidates.Count == 1 ? candidates[0] : null;
        link.Status = LinkStatus.Pending;
        link.RequestedAt = clock.GetUtcNow();
        link.DecidedAt = null;
        link.DecidedBy = null;
        await db.SaveChangesAsync(ct);
        return link;
    }

    /// <summary>Open link requests and email change requests for the Präsidium.</summary>
    public async Task<List<PendingLinkDto>> PendingAsync(CancellationToken ct = default)
    {
        var links = await db.AccountLinks
            .Where(l => l.Status == LinkStatus.Pending || (l.Status == LinkStatus.Confirmed && l.RequestedEmail != null))
            .OrderBy(l => l.RequestedAt).ToListAsync(ct);
        var result = new List<PendingLinkDto>();
        foreach (var l in links)
        {
            var candidates = l.Status == LinkStatus.Pending
                ? await Candidates(l.Email).OrderBy(m => m.Number).ToListAsync(ct)
                : await db.Members.Where(m => m.Id == l.MemberId).ToListAsync(ct);
            result.Add(new(l.Id, l.Username, l.Email, l.Status.ToString(), l.RequestedAt, l.MemberId, l.RequestedEmail, l.EmailChangeRequestedAt,
                candidates.Select(m => new LinkCandidate(m.Id, m.Number, m.FullName, m.Status.ToString(), m.EntryDate)).ToList()));
        }
        return result;
    }

    /// <summary>Confirms a pending request once. The member must match the requested email and must not be linked yet.</summary>
    public async Task<AccountLink> ConfirmAsync(Guid id, Guid? memberId, CancellationToken ct = default)
    {
        var link = await db.AccountLinks.FindAsync([id], ct) ?? throw new DomainException("Anfrage nicht gefunden.");
        if (link.Status != LinkStatus.Pending) throw new DomainException("Die Anfrage ist bereits entschieden.");
        var chosen = memberId ?? link.MemberId ?? throw new DomainException("Bitte das Mitglied auswählen.");
        if (!await Candidates(link.Email).AnyAsync(m => m.Id == chosen, ct))
            throw new DomainException("Das Mitglied passt nicht zur E-Mail-Adresse des Zugangs.");
        if (await db.AccountLinks.AnyAsync(l => l.MemberId == chosen && l.Status == LinkStatus.Confirmed && l.Id != id, ct))
            throw new DomainException("Dieses Mitglied ist bereits mit einem anderen Zugang verknüpft.");
        link.MemberId = chosen;
        link.Status = LinkStatus.Confirmed;
        link.DecidedAt = clock.GetUtcNow();
        link.DecidedBy = actor.Name;
        await db.SaveChangesAsync(ct);
        return link;
    }

    public async Task<AccountLink> RejectAsync(Guid id, CancellationToken ct = default)
    {
        var link = await db.AccountLinks.FindAsync([id], ct) ?? throw new DomainException("Anfrage nicht gefunden.");
        if (link.Status != LinkStatus.Pending) throw new DomainException("Die Anfrage ist bereits entschieden.");
        link.Status = LinkStatus.Rejected;
        link.MemberId = null;
        link.DecidedAt = clock.GetUtcNow();
        link.DecidedBy = actor.Name;
        await db.SaveChangesAsync(ct);
        return link;
    }

    /// <summary>
    /// The member asks to change the email address. It is the login and mail address, so the Präsidium confirms it
    /// (protects against a hijacked session redirecting club mail); the account email in the identity provider is
    /// changed separately by the member.
    /// </summary>
    public async Task<AccountLink> RequestEmailChangeAsync(AccountLink link, Member member, string email, CancellationToken ct = default)
    {
        email = EmailAddress.Normalize(email) ?? throw new DomainException("Eine gültige E-Mail-Adresse ist Pflicht.");
        if (email == member.Email) throw new DomainException("Das ist bereits deine E-Mail-Adresse.");
        link.RequestedEmail = email;
        link.EmailChangeRequestedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return link;
    }

    /// <summary>A changed address must not belong to somebody else: accounts are matched to members by it.</summary>
    public static async Task RequireFreeAddressAsync(VereinsDb db, Guid memberId, string email, CancellationToken ct)
    {
        if (await db.Members.AnyAsync(m => m.Id != memberId && m.Email.ToLower() == email && m.Status != MemberStatus.Left && m.Status != MemberStatus.Rejected, ct))
            throw new DomainException("Für diese E-Mail-Adresse gibt es bereits einen Antrag oder eine Mitgliedschaft.");
    }

    public async Task<Member> ConfirmEmailChangeAsync(Guid id, CancellationToken ct = default)
    {
        var link = await db.AccountLinks.FindAsync([id], ct) ?? throw new DomainException("Anfrage nicht gefunden.");
        if (link.Status != LinkStatus.Confirmed || link.RequestedEmail is null || link.MemberId is null)
            throw new DomainException("Es gibt keine offene Änderung der E-Mail-Adresse.");
        var member = await db.Members.FindAsync([link.MemberId.Value], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        var email = link.RequestedEmail;
        await RequireFreeAddressAsync(db, member.Id, email, ct);
        member.Email = email;
        link.RequestedEmail = null;
        link.EmailChangeRequestedAt = null;
        await db.SaveChangesAsync(ct);
        return member;
    }

    public async Task RejectEmailChangeAsync(Guid id, CancellationToken ct = default)
    {
        var link = await db.AccountLinks.FindAsync([id], ct) ?? throw new DomainException("Anfrage nicht gefunden.");
        if (link.RequestedEmail is null) throw new DomainException("Es gibt keine offene Änderung der E-Mail-Adresse.");
        link.RequestedEmail = null;
        link.EmailChangeRequestedAt = null;
        await db.SaveChangesAsync(ct);
    }
}
