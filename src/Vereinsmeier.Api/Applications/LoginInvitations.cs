using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public enum LoginState { None, Invited, Linked, Unavailable }

/// <param name="Failed">Members to try again later.</param>
/// <param name="Unreachable">The identity provider did not answer; the run stopped early.</param>
public sealed record InvitationRunResult(int Invited, int AddressTaken, IReadOnlyList<Guid> Failed, bool Unreachable);

/// <summary>
/// UC-M-06: login accounts for members. The progress lives in existing tables, so a retry continues where it stopped:
/// the <see cref="AccountLink"/> is stored once the account exists, and a <see cref="SentMail"/> of kind
/// <see cref="InvitationKind"/> keeps an error until the invitation mail is on its way.
/// </summary>
public sealed class LoginInvitations(VereinsDb db, ILoginAccounts accounts, PraesidiumMail mail, ICurrentActor actor, TimeProvider clock, ILogger<LoginInvitations> log)
{
    public const string InvitationKind = "login-invitation";
    public const string AddressTakenKind = "login-address-taken";
    private const string NotSent = "Einladung noch nicht verschickt";
    public const string AddressTakenMessage =
        "Für diese E-Mail-Adresse gibt es bereits einen Zugang. Er wird nicht automatisch verknüpft: Das Mitglied meldet sich damit an "
        + "und wählt unter „Mein Bereich“ „Verknüpfung anfragen“, danach bestätigst du die Anfrage unter „Zugänge“.";

    /// <summary>First invitation, or the invitation mail once more.</summary>
    public async Task InviteAsync(Guid memberId, CancellationToken ct = default)
    {
        try
        {
            await ProcessAsync(memberId, ct);
        }
        catch (LoginAddressTakenException)
        {
            throw new DomainException(AddressTakenMessage);
        }
        catch (LoginServiceException ex)
        {
            log.LogWarning("Login invitation for member {Id} failed: {Error}", memberId, ex.Message);
            throw new DomainException("Der Anmeldedienst hat die Einladung nicht angenommen. Bitte versuche es später noch einmal.");
        }
    }

    /// <summary>Invites every active member whose admission came from an application and who has no login yet.</summary>
    /// <param name="skip">Members whose last attempt failed recently.</param>
    public async Task<InvitationRunResult> InviteDueAsync(IReadOnlySet<Guid>? skip = null, CancellationToken ct = default)
    {
        int invited = 0, taken = 0;
        var failed = new List<Guid>();
        if (!accounts.Available) return new(0, 0, failed, false);
        foreach (var id in await DueAsync(ct))
        {
            if (skip?.Contains(id) == true) continue;
            db.ChangeTracker.Clear();
            try
            {
                await ProcessAsync(id, ct);
                invited++;
            }
            catch (LoginAddressTakenException)
            {
                db.ChangeTracker.Clear();
                if (await ReportTakenAsync(id, ct)) taken++;
                else failed.Add(id);
            }
            catch (LoginServiceException ex)
            {
                log.LogWarning("Login invitation for member {Id} failed: {Error}", id, ex.Message);
                failed.Add(id);
                if (ex.Unreachable) return new(invited, taken, failed, true);
            }
            catch (DomainException ex)
            {
                // The data changed since the query, or another process is inviting this member right now.
                log.LogInformation("Login invitation for member {Id} skipped: {Reason}", id, ex.Message);
                failed.Add(id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Login invitation for member {Id} failed", id);
                failed.Add(id);
            }
        }
        return new(invited, taken, failed, false);
    }

    private async Task<List<Guid>> DueAsync(CancellationToken ct)
    {
        var completed = db.MembershipApplications.Where(a => a.Status == ApplicationStatus.Completed);
        return await db.Members
            .Where(m => m.Status == MemberStatus.Active && m.AnonymisedAt == null && m.Email != ""
                && (completed.Any(a => a.MemberId == m.Id)
                    || db.ApplicationPersons.Any(p => p.MemberId == m.Id && completed.Any(a => a.Id == p.ApplicationId)))
                && !db.SentMails.Any(s => s.RelatedId == m.Id && s.Kind == AddressTakenKind)
                && (!db.AccountLinks.Any(l => l.MemberId == m.Id)
                    || db.SentMails.Any(s => s.RelatedId == m.Id && s.Kind == InvitationKind && s.Error != null)))
            .OrderBy(m => m.Number).Select(m => m.Id).ToListAsync(ct);
    }

    private async Task ProcessAsync(Guid memberId, CancellationToken ct)
    {
        if (!accounts.Available) throw new DomainException("Einladungen sind nicht eingerichtet (Verbindung zum Anmeldedienst fehlt).");

        // Session lock instead of a transaction: the link must be stored even if the mail fails afterwards.
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var key = memberId.ToString();
            if (!(await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_lock(hashtextextended({key}, 0)) AS \"Value\"").ToListAsync(ct)).Single())
                throw new DomainException("Die Einladung läuft gerade.");
            try
            {
                await InviteLockedAsync(memberId, ct);
            }
            finally
            {
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock(hashtextextended({key}, 0))", CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task InviteLockedAsync(Guid memberId, CancellationToken ct)
    {
        var member = await db.Members.FirstOrDefaultAsync(m => m.Id == memberId, ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (member.Status != MemberStatus.Active || member.AnonymisedAt is not null) throw new DomainException("Nur aktive Mitglieder können eingeladen werden.");
        if (string.IsNullOrWhiteSpace(member.Email)) throw new DomainException("Das Mitglied hat keine E-Mail-Adresse.");

        var verified = (await db.MembershipApplications.Where(a => a.MemberId == memberId && !a.Paper && a.ConfirmedAt != null).Select(a => a.Email).ToListAsync(ct))
            .Any(e => string.Equals(e.Trim(), member.Email, StringComparison.OrdinalIgnoreCase));
        var mails = await db.SentMails.Where(s => s.RelatedId == memberId && s.Kind == InvitationKind).OrderBy(s => s.Id).ToListAsync(ct);
        var open = mails.FirstOrDefault(s => s.Error != null);
        var link = await db.AccountLinks.FirstOrDefaultAsync(l => l.MemberId == memberId, ct);

        if (link is { Status: LinkStatus.Pending }) throw new DomainException("Das Mitglied hat bereits eine Verknüpfung angefragt. Bitte bestätige sie unter „Zugänge“.");
        if (link is not null && mails.Count == 0) throw new DomainException("Das Mitglied hat bereits einen verknüpften Zugang.");
        if (link is null)
        {
            var email = member.Email.Trim().ToLowerInvariant();
            var subject = await accounts.EnsureAsync(new(memberId, email, member.FirstName, member.LastName, verified), ct);
            var now = clock.GetUtcNow();
            link = new AccountLink
            {
                Subject = subject, Username = email, Email = email, MemberId = memberId, Status = LinkStatus.Confirmed,
                RequestedAt = now, DecidedAt = now, DecidedBy = actor.Name,
            };
            db.AccountLinks.Add(link);
            if (open is null) db.SentMails.Add(open = Entry(link.Email, NotSent));
            await db.SaveChangesAsync(ct);
        }

        await accounts.SendInvitationAsync(link.Subject, verified, ct);
        if (open is null) db.SentMails.Add(open = Entry(link.Email, null));
        open.Error = null;
        open.At = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);

        SentMail Entry(string to, string? error) =>
            new() { At = clock.GetUtcNow(), To = to, Subject = "Einladung zu deinem Zugang", Kind = InvitationKind, RelatedId = memberId, Error = error };
    }

    /// <summary>Tells the deciders once; the log entry also ends the automatic attempts for this member.</summary>
    private async Task<bool> ReportTakenAsync(Guid memberId, CancellationToken ct)
    {
        var recipients = await mail.DecidersAsync(ct);
        if (recipients.Count == 0)
        {
            log.LogWarning("Member {Id} cannot be invited (address already has an account) and there is no Präsident address to report it to", memberId);
            return false;
        }
        var name = (await db.Members.AsNoTracking().FirstAsync(m => m.Id == memberId, ct)).FullName;
        foreach (var to in recipients)
            await mail.QueueAsync(to, "Einladung zum Zugang nicht möglich",
                $"Hallo,\n\n{name} konnte nicht automatisch eingeladen werden.\n\n{AddressTakenMessage}\n\n{mail.Link("/zugaenge")}\n\nvereinsmeier",
                AddressTakenKind, memberId, ct: ct);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Login state per member for the checklist. "Linked" is a link confirmed by the Präsidium, "Invited" one created by the invitation.</summary>
    public async Task<Dictionary<Guid, LoginState>> StatesAsync(IReadOnlyCollection<Guid> memberIds, CancellationToken ct = default)
    {
        var linked = (await db.AccountLinks.Where(l => l.MemberId != null && memberIds.Contains(l.MemberId.Value) && l.Status == LinkStatus.Confirmed)
            .Select(l => l.MemberId!.Value).ToListAsync(ct)).ToHashSet();
        var mails = (await db.SentMails.Where(s => s.RelatedId != null && memberIds.Contains(s.RelatedId.Value) && s.Kind == InvitationKind)
            .Select(s => new { Id = s.RelatedId!.Value, Sent = s.Error == null }).ToListAsync(ct)).ToLookup(s => s.Id, s => s.Sent);
        return memberIds.ToDictionary(id => id, id =>
            linked.Contains(id) && !mails.Contains(id) ? LoginState.Linked
            : linked.Contains(id) && mails[id].Any(sent => sent) ? LoginState.Invited
            : accounts.Available ? LoginState.None : LoginState.Unavailable);
    }
}

/// <summary>
/// Worker role: invites new members shortly after their admission. The admission itself only commits its data;
/// the open work is found in the database, so nothing is lost when the identity provider is down.
/// </summary>
public sealed class LoginInvitationWorker(IServiceScopeFactory scopes, IConfiguration config, TimeProvider clock, ILogger<LoginInvitationWorker> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private readonly Dictionary<Guid, (int Failures, DateTimeOffset Next)> retries = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using (var scope = scopes.CreateAsyncScope())
            if (!scope.ServiceProvider.GetRequiredService<ILoginAccounts>().Available)
            {
                log.LogWarning("Identity:* not configured; login invitations are unavailable.");
                return;
            }
        if ((config["VM_ROLE"] ?? "all") is not ("worker" or "all")) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            // First run after one interval, so a fresh database is migrated by then.
            await Task.Delay(Interval, stoppingToken);
            try
            {
                var now = clock.GetUtcNow();
                await using var scope = scopes.CreateAsyncScope();
                var r = await scope.ServiceProvider.GetRequiredService<LoginInvitations>()
                    .InviteDueAsync(retries.Where(x => x.Value.Next > now).Select(x => x.Key).ToHashSet(), stoppingToken);
                foreach (var id in r.Failed)
                {
                    // An outage says nothing about the member; those are simply tried again in the next run.
                    if (r.Unreachable && id == r.Failed[^1]) continue;
                    var failures = retries.GetValueOrDefault(id).Failures + 1;
                    retries[id] = (failures, now + MailOutbox.Backoff(failures, Interval));
                }
                if (r.Invited + r.AddressTaken > 0)
                    log.LogInformation("Login invitations: {Invited} sent, {Taken} with an existing account", r.Invited, r.AddressTaken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Login invitation run failed");
            }
        }
    }
}
