using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

public enum LoginRemovalReason { Anonymised, Auditor, Former }

/// <summary>
/// The login account of somebody whose data was removed here still exists at the login service, with name, address and roles.
/// The app never deletes accounts. This open point stays until a person confirms that the account is gone; then user name and
/// account id are removed, and only who confirmed it and when remains (UC-M-07).
/// </summary>
public sealed class LoginRemoval : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Needed to find the account; null after the confirmation.</summary>
    [AuditRedacted] public string? Subject { get; set; }
    [AuditRedacted] public string? Username { get; set; }
    public LoginRemovalReason Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateOnly? ConfirmedOn { get; set; }
    public string? ConfirmedBy { get; set; }
}

/// <param name="Id">The open point, or the link while the member is not anonymised yet.</param>
/// <param name="Linked">True: the member is still known; the account may also be deleted now.</param>
/// <param name="Open">A person has to do something now.</param>
public sealed record FormerLoginDto(Guid Id, bool Linked, Guid? MemberId, int? Number, string? Name, DateOnly? LeftOn, string Username, string Reason,
    DateOnly? RolesRemovedOn, string? RolesRemovedBy, DateTimeOffset? Since, bool Open, string Text);

public sealed class LoginRemovalService(VereinsDb db, ILoginAccounts logins, TimeProvider clock, ICurrentActor actor, ILogger<LoginRemovalService> log)
{
    private static readonly string[] RolesOfTheApp = [Roles.Praesident, Roles.Vizepraesident, Roles.Kassier, Roles.Mitglied, Roles.Admin];

    private static IQueryable<AccountLink> Former(VereinsDb db) =>
        db.AccountLinks.Where(l => db.Members.Any(m => m.Id == l.MemberId && (m.Status == MemberStatus.Left || m.Status == MemberStatus.Rejected)));

    /// <summary>Keeps the account of a link as an open point. Called in the transaction that removes the link.</summary>
    public static void Keep(VereinsDb db, AccountLink link, LoginRemovalReason reason, DateTimeOffset now) =>
        db.LoginRemovals.Add(new LoginRemoval { Subject = link.Subject, Username = link.Username, Reason = reason, CreatedAt = now });

    /// <summary>Logins of former members: first those where something is to do.</summary>
    public async Task<List<FormerLoginDto>> ListAsync(CancellationToken ct = default)
    {
        var linked = await (from l in Former(db).AsNoTracking() join m in db.Members.AsNoTracking() on l.MemberId equals m.Id select new { l, m }).ToListAsync(ct);
        var kept = await db.LoginRemovals.AsNoTracking().Where(r => r.ConfirmedOn == null).ToListAsync(ct);
        return kept.Select(r => new FormerLoginDto(r.Id, false, null, null, null, null, r.Username ?? "", r.Reason.ToString(), null, null, r.CreatedAt, true,
                "Die Daten der Person sind hier anonymisiert. Das Konto gibt es im Anmeldedienst noch, mit Name und E-Mail-Adresse: bitte dort löschen und hier bestätigen."))
            .Concat(linked.Select(x => new FormerLoginDto(x.l.Id, true, x.m.Id, x.m.Number, x.m.FullName, x.m.ExitDate, x.l.Username, nameof(LoginRemovalReason.Former),
                x.l.RolesRemovedOn, x.l.RolesRemovedBy, null, x.l.RolesRemovedOn is null, x.l.RolesRemovedOn is null
                    ? "Die Person ist kein Mitglied mehr. Bitte im Anmeldedienst die Rollen entziehen und das Konto sperren, und das hier bestätigen."
                    : "Rollen entzogen. Das Konto ist spätestens zu löschen, wenn die Daten der Person anonymisiert werden. Dann steht es hier wieder als offen.")))
            .OrderByDescending(x => x.Open).ThenBy(x => x.Linked).ThenBy(x => x.Since).ThenBy(x => x.Number).ToList();
    }

    public async Task ConfirmRolesAsync(Guid linkId, CancellationToken ct = default)
    {
        var link = await FormerAsync(linkId, ct);
        if (link.RolesRemovedOn is not null) throw new DomainException("Das ist schon bestätigt.");
        if (await RolesAsync(link.Subject, ct) is { } roles && RolesOfTheApp.Intersect(roles).ToList() is { Count: > 0 } left)
            throw new DomainException($"Das Konto hat im Anmeldedienst noch diese Rollen: {string.Join(", ", left)}. Bitte zuerst dort entziehen.");
        (link.RolesRemovedOn, link.RolesRemovedBy) = (ClubTime.Today(clock), actor.Name);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The account was deleted before the member was anonymised: the link has no purpose any more.</summary>
    public async Task ConfirmLinkedDeletionAsync(Guid linkId, CancellationToken ct = default)
    {
        var link = await FormerAsync(linkId, ct);
        await RequireGoneAsync(link.Subject, ct);
        db.LoginRemovals.Add(new LoginRemoval { Reason = LoginRemovalReason.Former, CreatedAt = clock.GetUtcNow(), ConfirmedOn = ClubTime.Today(clock), ConfirmedBy = actor.Name });
        AuditRedaction.Mark(link);
        db.AccountLinks.Remove(link);
        await db.SaveChangesAsync(ct);
    }

    public async Task ConfirmDeletionAsync(Guid id, CancellationToken ct = default)
    {
        var r = await db.LoginRemovals.FindAsync([id], ct) ?? throw new DomainException("Dieser Punkt wurde nicht gefunden.");
        if (r.ConfirmedOn is not null) throw new DomainException("Das ist schon bestätigt.");
        await RequireGoneAsync(r.Subject, ct);
        (r.ConfirmedOn, r.ConfirmedBy, r.Subject, r.Username) = (ClubTime.Today(clock), actor.Name, null, null);
        await db.SaveChangesAsync(ct);
    }

    private async Task<AccountLink> FormerAsync(Guid linkId, CancellationToken ct) =>
        await Former(db).FirstOrDefaultAsync(l => l.Id == linkId, ct) ?? throw new DomainException("Es gibt keinen Login eines ehemaligen Mitglieds dazu. Bitte die Seite neu laden.");

    private async Task RequireGoneAsync(string? subject, CancellationToken ct)
    {
        if (await RolesAsync(subject, ct) is not null) throw new DomainException("Das Konto gibt es im Anmeldedienst noch. Bitte zuerst dort löschen.");
    }

    /// <summary>Roles of an account that exists; null: there is none, or the login service does not say. Then the word of the person counts.</summary>
    private async Task<IReadOnlyCollection<string>?> RolesAsync(string? subject, CancellationToken ct)
    {
        if (!logins.Available || string.IsNullOrEmpty(subject)) return null;
        try { return await logins.RolesAsync(subject, "", ct); }
        catch (LoginServiceException ex)
        {
            log.LogInformation("Login service did not confirm the state of an account: {Error}", LogText.Describe(ex));
            return null;
        }
    }
}

public static class LoginRemovalEndpoints
{
    /// <param name="links">The group /account-links, for the Präsidium.</param>
    public static void MapLoginRemovals(this RouteGroupBuilder links)
    {
        links.MapGet("/former", (LoginRemovalService s, CancellationToken ct) => s.ListAsync(ct));
        links.MapPost("/{id:guid}/roles-removed", async (Guid id, LoginRemovalService s, CancellationToken ct) => { await s.ConfirmRolesAsync(id, ct); return Results.NoContent(); });
        links.MapPost("/{id:guid}/deleted", async (Guid id, LoginRemovalService s, CancellationToken ct) => { await s.ConfirmLinkedDeletionAsync(id, ct); return Results.NoContent(); });
        links.MapPost("/removals/{id:guid}/confirm", async (Guid id, LoginRemovalService s, CancellationToken ct) => { await s.ConfirmDeletionAsync(id, ct); return Results.NoContent(); });
    }
}
