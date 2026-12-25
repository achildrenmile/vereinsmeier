using System.Buffers.Text;
using System.Globalization;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public sealed record DeclarationTextDto(DeclarationKind Kind, string Text);
public sealed record DetailDto(string Label, string Value);
/// <param name="Details">What was entered, so that the recipient notices data that somebody else typed in; empty after the confirmation.</param>
public sealed record ConfirmationDto(string Role, string ApplicantName, bool Confirmed, List<DeclarationTextDto> Declarations, List<DetailDto> Details);
public sealed record ConfirmResultDto(ApplicationStatus Status, bool WaitingForGuardian);

/// <summary>Submission, confirmation (double opt-in) and paper entry of applications (UC-M-01).</summary>
public sealed class ApplicationIntake(VereinsDb db, PraesidiumMail mail, IOptions<ClubOptions> club, IFileStore files, ApplicationLimits limits,
    TimeProvider clock, ILogger<ApplicationIntake> log)
{
    public const string ConfirmationKind = "application-confirmation";
    public const string GuardianKind = "application-guardian";
    public const string DuplicateKind = "application-duplicate";
    public const string ReceivedKind = "application-received";
    public const string NoticeKind = "application-notice";

    /// <summary>Replaces the body of a confirmation mail in the outbox once its link was used.</summary>
    public const string UsedLinkBody = "Der Bestätigungslink aus dieser Nachricht wurde bereits verwendet und hier entfernt.";

    private const string Busy = "Derzeit warten sehr viele Anträge auf ihre Bestätigung. Bitte versuch es in ein paar Stunden noch einmal.";
    private const string GuardianLimit = "An die E-Mail-Adresse der erziehungsberechtigten Person haben wir in den letzten 24 Stunden schon mehrere Nachrichten geschickt. "
        + "Dein Antrag ist deshalb noch nicht bestätigt. Bitte klick morgen noch einmal auf den Link oder stelle den Antrag neu, falls die Adresse falsch war.";
    private const string Duplicate = "Für diese E-Mail-Adresse gibt es bereits einen Antrag oder eine Mitgliedschaft.";
    private const string InvalidLink = "Der Link ist ungültig oder abgelaufen. Hast du mehrere Nachrichten von uns bekommen, dann verwende den Link aus der neuesten. Sonst stelle den Antrag bitte noch einmal.";
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    private ClubOptions Club => club.Value;

    /// <summary>The guardian can only act once the own mail was sent, so this much time is left from then on.</summary>
    public const int GuardianDays = 3;

    private static int ConfirmationDays(ClubOptions club) => Math.Max(1, club.Application.ConfirmationDays);

    /// <summary>End of the confirmation period. The guardian's mail is sent at the moment of <see cref="MembershipApplication.ConfirmedAt"/>.</summary>
    public static DateTimeOffset ExpiresAt(MembershipApplication app, ClubOptions club)
    {
        var end = app.SubmittedAt.AddDays(ConfirmationDays(club));
        return app.GuardianEmail is not null && app.ConfirmedAt?.AddDays(GuardianDays) is { } guardian && guardian > end ? guardian : end;
    }

    /// <summary><see cref="ExpiresAt"/> as a query: unconfirmed and expired, whether or not the daily job ran.</summary>
    public static Expression<Func<MembershipApplication, bool>> Expired(ClubOptions club, DateTimeOffset now)
    {
        var submitted = now.AddDays(-ConfirmationDays(club));
        var asked = now.AddDays(-GuardianDays);
        return a => a.Status == ApplicationStatus.Unconfirmed && a.SubmittedAt <= submitted
            && (a.GuardianEmail == null || a.ConfirmedAt == null || a.ConfirmedAt <= asked);
    }

    /// <summary>
    /// Serialises all writes of the intake until the end of the transaction, so that two parallel requests
    /// cannot both pass the duplicate check or confirm twice.
    /// </summary>
    public static Task LockAsync(VereinsDb db, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(7300801)", ct);

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public const string ClosedMessage = "Der Online-Antrag ist derzeit nicht geöffnet. Bitte melde dich beim Verein.";

    /// <summary>Refuses everything that only serves a new online application while the club has not opened the form.</summary>
    public static void EnsureOpen(ClubOptions club)
    {
        if (!club.Application.OnlineOpen) throw new ApplicationLimitException(StatusCodes.Status403Forbidden, ClosedMessage);
    }

    public ApplicationDraft Validate(ApplicationForm form, bool paper = false) =>
        ApplicationRules.Validate(form, Club, ClubTime.Today(clock), clock.GetUtcNow(), paper);

    /// <summary>
    /// Stores the application and mails the confirmation link. An unconfirmed application with the same address is
    /// replaced. For an address with an application in progress or a membership only a notice goes to that address,
    /// and above the mail limit nothing happens; the caller cannot tell the difference.
    /// </summary>
    public async Task SubmitAsync(ApplicationDraft draft, CancellationToken ct = default)
    {
        var app = draft.Application;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ct);
        // Before anything that depends on the address, so that the answer is the same for every address.
        await RequireCapacityAsync(ct);
        // The declaration refers to the version that was shown; a new one may have been published meanwhile.
        if (app.Declarations.Single(d => d.Kind == DeclarationKind.Privacy).PrivacyInformationNumber != await Privacy.PrivacyInformationService.CurrentNumberAsync(db, ct))
            throw new DomainException(ApplicationRules.FormChanged);
        if (await FindDuplicateAsync(app.Email, ct) is { } existing)
        {
            await DuplicateNoticeAsync(app.Email, existing, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return;
        }
        if (!limits.Allows(ConfirmationKind, app.Email))
        {
            log.LogWarning("Application not stored: limit of confirmation mails for one address reached");
            return;
        }

        var token = NewToken();
        app.ConfirmTokenHash = Hash(token);
        await StoreAsync(draft, tx, async () =>
        {
            await mail.QueueAsync(app.Email, $"Bitte bestätige deinen Mitgliedsantrag bei {Club.Name}",
                $"Hallo,\n\nmit dieser E-Mail-Adresse wurde ein Antrag auf Mitgliedschaft bei {Club.Name} gestellt. "
                + $"Bitte bestätige ihn bis {Deadline(app)}:\n\n{ConfirmationLink(token)}\n\n"
                + "Erst danach wird der Antrag bearbeitet. Ohne Bestätigung löschen wir die Daten. "
                + "Ältere Links für diese Adresse gelten nicht mehr.\n\n"
                + $"Warst das nicht du, kannst du diese Nachricht ignorieren.\n\n{Club.Name}", ConfirmationKind, app.Id, ct: ct);
            limits.Record(ConfirmationKind, app.Email);
        }, ct);
    }

    /// <summary>Application from a paper form, entered by the Präsidium: no confirmation, waiting for the decision at once.</summary>
    public async Task<Guid> EnterPaperAsync(ApplicationDraft draft, CancellationToken ct = default)
    {
        var app = draft.Application;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ct);
        if (await FindDuplicateAsync(app.Email, ct) is not null) throw new DomainException(Duplicate);
        await StoreAsync(draft, tx, () => ApplyAsync(app, ct), ct);
        return app.Id;
    }

    /// <summary>What the link in the mail is about; changes nothing.</summary>
    public async Task<ConfirmationDto> DescribeAsync(string? token, CancellationToken ct = default)
    {
        var (app, guardian) = await FindByTokenAsync(token, ct);
        var role = guardian ? "Guardian" : "Applicant";
        // A used link only says that it was used: it may still lie in a mailbox or a browser.
        if (app.Status != ApplicationStatus.Unconfirmed || (guardian ? app.GuardianConfirmedAt : app.ConfirmedAt) is not null) return new(role, "", true, [], []);
        return new(role, app.FullName, false, app.Declarations.OrderBy(d => d.Kind).Select(d => new DeclarationTextDto(d.Kind, d.Text)).ToList(), Details(app, guardian));
    }

    private List<DetailDto> Details(MembershipApplication app, bool guardian)
    {
        var details = new List<DetailDto>();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrEmpty(value)) details.Add(new(label, value));
        }
        Add("Name", app.FullName);
        Add("Adresse", $"{app.Street}, {app.PostalCode} {app.City}");
        Add("Geburtsdatum", app.BirthDate.ToString("dd.MM.yyyy", De));
        Add("Telefon", app.Phone);
        Add("Rufzeichen", app.CallSign);
        Add("Beitragskategorie", Club.FeeCategories.FirstOrDefault(c => c.Key == app.FeeCategory)?.Label ?? app.FeeCategory);
        Add("Kurs", app.CourseName);
        Add("Weitere Personen", string.Join(", ", app.Household.OrderBy(p => p.BirthDate).ThenBy(p => p.FirstName).Select(p => $"{p.FirstName} {p.LastName}")));
        if (!guardian && app.GuardianEmail is not null) Add("Erziehungsberechtigte Person", $"{app.GuardianName}, {app.GuardianEmail}");
        return details;
    }

    /// <summary>Confirms as applicant or guardian, depending on the token. Repeating it changes nothing.</summary>
    public async Task<ConfirmResultDto> ConfirmAsync(string? token, CancellationToken ct = default)
    {
        // Before the lock: wrong links must not make everybody else wait.
        await FindByTokenAsync(token, ct);
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ct);
        var (app, guardian) = await FindByTokenAsync(token, ct);
        var now = clock.GetUtcNow();
        if (app.Status == ApplicationStatus.Unconfirmed && (guardian ? app.GuardianConfirmedAt : app.ConfirmedAt) is null)
        {
            if (!guardian && app.GuardianEmail is not null && !limits.Allows(GuardianKind, app.GuardianEmail))
            {
                log.LogWarning("Application {Id}: limit of mails to the guardian's address reached", app.Id);
                throw new ApplicationLimitException(StatusCodes.Status429TooManyRequests, GuardianLimit);
            }
            if (guardian) app.GuardianConfirmedAt = now;
            else
            {
                app.ConfirmedAt = now;
                if (app.GuardianEmail is not null) await AskGuardianAsync(app, ct);
            }
            // The outbox keeps sent mails: remove the token there as soon as it has served its purpose.
            var kind = guardian ? GuardianKind : ConfirmationKind;
            await db.OutboxMails.Where(m => m.RelatedId == app.Id && m.Kind == kind)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Body, UsedLinkBody), ct);
            if (!WaitingForGuardian(app)) await ApplyAsync(app, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        // A later decision is not shown here: an old link must not reveal it.
        return new(app.Status == ApplicationStatus.Unconfirmed ? ApplicationStatus.Unconfirmed : ApplicationStatus.Applied, WaitingForGuardian(app));
    }

    private static bool WaitingForGuardian(MembershipApplication app) =>
        app.Status == ApplicationStatus.Unconfirmed && app.GuardianEmail is not null && app.GuardianConfirmedAt is null;

    private async Task<(MembershipApplication Application, bool Guardian)> FindByTokenAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200) throw new DomainException(InvalidLink);
        var hash = Hash(token.Trim());
        var app = await db.MembershipApplications.Include(a => a.Declarations).Include(a => a.Household)
            .SingleOrDefaultAsync(a => a.ConfirmTokenHash == hash || a.GuardianTokenHash == hash, ct);
        if (app is null || (app.Status == ApplicationStatus.Unconfirmed && ExpiresAt(app, Club) <= clock.GetUtcNow()))
            throw new DomainException(InvalidLink);
        return (app, app.GuardianTokenHash == hash);
    }

    private async Task RequireCapacityAsync(CancellationToken ct)
    {
        var open = await db.MembershipApplications.CountAsync(a => a.Status == ApplicationStatus.Unconfirmed, ct)
            - await db.MembershipApplications.CountAsync(Expired(Club, clock.GetUtcNow()), ct);
        if (open < limits.MaxUnconfirmed) return;
        log.LogWarning("Application refused: {Count} unconfirmed applications are open (Application:MaxUnconfirmed)", open);
        throw new ApplicationLimitException(StatusCodes.Status503ServiceUnavailable, Busy);
    }

    /// <summary>
    /// Id of the application in progress or membership with this address, also as another person of the household; unconfirmed
    /// applications do not count, they are replaced.
    /// </summary>
    private async Task<Guid?> FindDuplicateAsync(string email, CancellationToken ct) =>
        await db.MembershipApplications
                .Where(a => (a.Email == email || a.Household.Any(p => p.Email == email)) && (a.Status == ApplicationStatus.Applied || a.Status == ApplicationStatus.Accepted))
                .Select(a => (Guid?)a.Id).FirstOrDefaultAsync(ct)
            ?? await db.Members
                .Where(m => m.Email.ToLower() == email && m.Status != MemberStatus.Left && m.Status != MemberStatus.Rejected)
                .Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct);

    private async Task DuplicateNoticeAsync(string email, Guid existing, CancellationToken ct)
    {
        var since = clock.GetUtcNow().AddDays(-1);
        if (await db.SentMails.AnyAsync(s => s.Kind == DuplicateKind && s.To == email && s.At > since, ct)) return;
        await mail.QueueAsync(email, $"Dein Mitgliedsantrag bei {Club.Name}",
            $"Hallo,\n\nmit dieser E-Mail-Adresse wurde gerade ein Antrag auf Mitgliedschaft bei {Club.Name} gestellt. "
            + "Es gibt dafür aber bereits einen Antrag oder eine Mitgliedschaft, deshalb haben wir keinen neuen Antrag angelegt.\n\n"
            + "Hast du Fragen dazu, melde dich bitte beim Präsidium.\n\n"
            + $"Warst das nicht du, kannst du diese Nachricht ignorieren.\n\n{Club.Name}", DuplicateKind, existing, ct: ct);
    }

    private async Task AskGuardianAsync(MembershipApplication app, CancellationToken ct)
    {
        var token = NewToken();
        app.GuardianTokenHash = Hash(token);
        await mail.QueueAsync(app.GuardianEmail!, $"Bitte bestätige den Mitgliedsantrag von {app.FullName}",
            $"Hallo,\n\n{app.FullName} möchte Mitglied bei {Club.Name} werden, ist noch nicht volljährig und hat dich als "
            + $"erziehungsberechtigte Person angegeben. Bitte bestätige den Antrag bis {Deadline(app)}:\n\n{ConfirmationLink(token)}\n\n"
            + "Ohne deine Bestätigung wird der Antrag nicht bearbeitet und wir löschen die Daten.\n\n"
            + $"Betrifft dich das nicht, kannst du diese Nachricht ignorieren.\n\n{Club.Name}", GuardianKind, app.Id, ct: ct);
        limits.Record(GuardianKind, app.GuardianEmail!);
    }

    /// <summary>Moves to <see cref="ApplicationStatus.Applied"/>: the application as PDF to the applicant, a notice to those who decide.</summary>
    private async Task ApplyAsync(MembershipApplication app, CancellationToken ct)
    {
        app.Status = ApplicationStatus.Applied;
        await mail.QueueAsync(app.Email, $"Dein Mitgliedsantrag bei {Club.Name} ist eingegangen",
            $"Hallo {app.FirstName},\n\ndanke für deinen Antrag! Er ist jetzt vollständig bei uns eingegangen; im Anhang findest du ihn als PDF. "
            + "Wir melden uns, sobald über die Aufnahme entschieden ist. Bis dahin musst du nichts bezahlen.\n\n"
            + $"Das Präsidium von {Club.Name}", ReceivedKind, app.Id,
            [("Mitgliedsantrag.pdf", ApplicationPdf.Render(Club, app, app.Declarations), "application/pdf")], ct);

        var body = $"Hallo,\n\nes gibt einen neuen Mitgliedsantrag von {app.FullName}.\n\n"
            + $"Annehmen: {mail.Link($"/antraege/{app.Id}?aktion=annehmen")}\n"
            + $"Ablehnen: {mail.Link($"/antraege/{app.Id}?aktion=ablehnen")}\n\n"
            + "Die Links öffnen den Antrag in der App; entschieden wird erst dort nach der Anmeldung.\n\nvereinsmeier";
        var deciders = await mail.DecidersAsync(ct);
        foreach (var to in deciders)
            await mail.QueueAsync(to, "Neuer Mitgliedsantrag", body, NoticeKind, app.Id, ct: ct);
        if (deciders.Count == 0) log.LogWarning("Application {Id}: nobody to notify, no Präsident or Vizepräsident with a valid address", app.Id);
    }

    /// <summary>
    /// Saves proof, application and mails together and removes unconfirmed applications with the same address.
    /// Order matters: <see cref="OutboxMailSender"/> drops unsaved mails only if other unsaved changes show that the
    /// work failed, so the application is added before <paramref name="queueMails"/> runs.
    /// </summary>
    private async Task StoreAsync(ApplicationDraft draft, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, Func<Task> queueMails, CancellationToken ct)
    {
        var app = draft.Application;
        db.MembershipApplications.Add(app);
        if (draft.Proof is { } file)
        {
            app.ProofStorageKey = $"applications/{Guid.NewGuid():N}{file.Extension}";
            app.ProofContentType = file.ContentType;
        }
        List<string> replacedProofs;
        try
        {
            if (draft.Proof is { } proof) await files.SaveAsync(app.ProofStorageKey!, new MemoryStream(proof.Content), ct);
            var replaced = await db.MembershipApplications.Include(a => a.Household).Include(a => a.Declarations)
                .Where(a => a.Email == app.Email && a.Status == ApplicationStatus.Unconfirmed).ToListAsync(ct);
            foreach (var old in replaced) await RemoveAsync(db, old, ct);
            replacedProofs = replaced.Select(a => a.ProofStorageKey).OfType<string>().ToList();
            await queueMails();
            await db.SaveChangesAsync(ct);
            // Not cancellable: otherwise the row could be stored although the file is removed below.
            await tx.CommitAsync(CancellationToken.None);
        }
        catch
        {
            if (app.ProofStorageKey is not null) await DeleteFileAsync(app.ProofStorageKey);
            throw;
        }
        // Only now: until the commit the old application could still come back.
        foreach (var key in replacedProofs) await DeleteFileAsync(key);
    }

    /// <summary>Marks the application with household and declarations for deletion and deletes every mail about it.</summary>
    public static async Task RemoveAsync(VereinsDb db, MembershipApplication app, CancellationToken ct)
    {
        await db.SentMails.Where(m => m.RelatedId == app.Id).ExecuteDeleteAsync(ct);
        await db.OutboxMails.Where(m => m.RelatedId == app.Id).ExecuteDeleteAsync(ct);
        db.MembershipApplications.Remove(app);
    }

    private async Task DeleteFileAsync(string key)
    {
        try
        {
            await files.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Proof file {Key} could not be deleted; please remove it by hand", key);
        }
    }

    /// <summary>The token is in the fragment, so it reaches neither server logs nor referrers.</summary>
    private string ConfirmationLink(string token) => mail.Link("/antrag/bestaetigen#token=" + token);

    private string Deadline(MembershipApplication app) =>
        ClubTime.Text(ExpiresAt(app, Club));
}
