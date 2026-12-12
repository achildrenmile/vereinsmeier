using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public sealed record DeclarationTextDto(DeclarationKind Kind, string Text);
public sealed record ConfirmationDto(string Role, string ApplicantName, bool Confirmed, List<DeclarationTextDto> Declarations);
public sealed record ConfirmResultDto(ApplicationStatus Status, bool WaitingForGuardian);

/// <summary>Submission, confirmation (double opt-in) and paper entry of applications (UC-M-01).</summary>
public sealed class ApplicationIntake(VereinsDb db, PraesidiumMail mail, IOptions<ClubOptions> club, IFileStore files, TimeProvider clock, ILogger<ApplicationIntake> log)
{
    public const string ConfirmationKind = "application-confirmation";
    public const string GuardianKind = "application-guardian";
    public const string DuplicateKind = "application-duplicate";
    public const string ReceivedKind = "application-received";
    public const string NoticeKind = "application-notice";

    /// <summary>Replaces the body of a confirmation mail in the outbox once its link was used.</summary>
    public const string UsedLinkBody = "Der Bestätigungslink aus dieser Nachricht wurde bereits verwendet und hier entfernt.";

    private const string Duplicate = "Für diese E-Mail-Adresse gibt es bereits einen Antrag oder eine Mitgliedschaft.";
    private const string InvalidLink = "Der Link ist ungültig oder abgelaufen. Bitte stelle den Antrag noch einmal.";
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");
    private static readonly TimeZoneInfo Vienna = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");

    private ClubOptions Club => club.Value;

    /// <summary>Unconfirmed applications submitted at or before this time are expired, whether or not the daily job ran.</summary>
    public static DateTimeOffset ExpiryCutoff(ClubOptions club, DateTimeOffset now) => now.AddDays(-Math.Max(1, club.Application.ConfirmationDays));

    /// <summary>
    /// Serialises all writes of the intake until the end of the transaction, so that two parallel requests
    /// cannot both pass the duplicate check or confirm twice.
    /// </summary>
    public static Task LockAsync(VereinsDb db, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(7300801)", ct);

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public ApplicationDraft Validate(ApplicationForm form, bool paper = false) =>
        ApplicationRules.Validate(form, Club, DateOnly.FromDateTime(clock.GetLocalNow().DateTime), clock.GetUtcNow(), paper);

    /// <summary>
    /// Stores the application and mails the confirmation link. For an address that already has an application or
    /// membership it only mails a notice to that address; the caller cannot tell the difference.
    /// </summary>
    public async Task SubmitAsync(ApplicationDraft draft, CancellationToken ct = default)
    {
        var app = draft.Application;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ct);
        if (await FindDuplicateAsync(app.Email, ct) is { } existing)
        {
            await DuplicateNoticeAsync(app.Email, existing, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return;
        }

        var token = NewToken();
        app.ConfirmTokenHash = Hash(token);
        await mail.QueueAsync(app.Email, $"Bitte bestätige deinen Mitgliedsantrag bei {Club.Name}",
            $"Hallo,\n\nmit dieser E-Mail-Adresse wurde ein Antrag auf Mitgliedschaft bei {Club.Name} gestellt. "
            + $"Bitte bestätige ihn bis {Deadline(app)}:\n\n{ConfirmationLink(token)}\n\n"
            + "Erst danach wird der Antrag bearbeitet. Ohne Bestätigung löschen wir die Daten.\n\n"
            + $"Warst das nicht du, kannst du diese Nachricht ignorieren.\n\n{Club.Name}", ConfirmationKind, app.Id, ct: ct);
        await StoreAsync(draft, tx, ct);
    }

    /// <summary>Application from a paper form, entered by the Präsidium: no confirmation, waiting for the decision at once.</summary>
    public async Task<Guid> EnterPaperAsync(ApplicationDraft draft, CancellationToken ct = default)
    {
        var app = draft.Application;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ct);
        if (await FindDuplicateAsync(app.Email, ct) is not null) throw new DomainException(Duplicate);
        await ApplyAsync(app, ct);
        await StoreAsync(draft, tx, ct);
        return app.Id;
    }

    /// <summary>What the link in the mail is about; changes nothing.</summary>
    public async Task<ConfirmationDto> DescribeAsync(string? token, CancellationToken ct = default)
    {
        var (app, guardian) = await FindByTokenAsync(token, ct);
        return new(guardian ? "Guardian" : "Applicant", app.FullName, (guardian ? app.GuardianConfirmedAt : app.ConfirmedAt) is not null,
            app.Declarations.OrderBy(d => d.Kind).Select(d => new DeclarationTextDto(d.Kind, d.Text)).ToList());
    }

    /// <summary>Confirms as applicant or guardian, depending on the token. Repeating it changes nothing.</summary>
    public async Task<ConfirmResultDto> ConfirmAsync(string? token, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ct);
        var (app, guardian) = await FindByTokenAsync(token, ct);
        var now = clock.GetUtcNow();
        if (app.Status == ApplicationStatus.Unconfirmed && (guardian ? app.GuardianConfirmedAt : app.ConfirmedAt) is null)
        {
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
        var app = await db.MembershipApplications.Include(a => a.Declarations)
            .SingleOrDefaultAsync(a => a.ConfirmTokenHash == hash || a.GuardianTokenHash == hash, ct);
        if (app is null || (app.Status == ApplicationStatus.Unconfirmed && app.SubmittedAt <= ExpiryCutoff(Club, clock.GetUtcNow())))
            throw new DomainException(InvalidLink);
        return (app, app.GuardianTokenHash == hash);
    }

    /// <summary>Id of the open application or membership with this address; expired applications do not count.</summary>
    private async Task<Guid?> FindDuplicateAsync(string email, CancellationToken ct)
    {
        var cutoff = ExpiryCutoff(Club, clock.GetUtcNow());
        return await db.MembershipApplications
                .Where(a => a.Email == email && ((a.Status == ApplicationStatus.Unconfirmed && a.SubmittedAt > cutoff)
                    || a.Status == ApplicationStatus.Applied || a.Status == ApplicationStatus.Accepted))
                .Select(a => (Guid?)a.Id).FirstOrDefaultAsync(ct)
            ?? await db.Members
                .Where(m => m.Email.ToLower() == email && m.Status != MemberStatus.Left && m.Status != MemberStatus.Rejected)
                .Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct);
    }

    private async Task DuplicateNoticeAsync(string email, Guid existing, CancellationToken ct)
    {
        var since = clock.GetUtcNow().AddDays(-1);
        if (await db.SentMails.AnyAsync(s => s.Kind == DuplicateKind && s.To == email && s.At > since, ct)) return;
        await mail.QueueAsync(email, $"Dein Mitgliedsantrag bei {Club.Name}",
            $"Hallo,\n\nmit dieser E-Mail-Adresse wurde gerade ein Antrag auf Mitgliedschaft bei {Club.Name} gestellt. "
            + "Es gibt dafür aber bereits einen Antrag oder eine Mitgliedschaft, deshalb haben wir keinen neuen Antrag angelegt.\n\n"
            + "Hast du deinen Antrag noch nicht bestätigt, dann verwende bitte den Link in unserer ersten Nachricht.\n\n"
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
        var sent = 0;
        foreach (var to in await mail.DecidersAsync(ct))
        {
            // A wrong address in the configuration must not block the applicant's confirmation.
            if (!MailboxAddress.TryParse(to, out var address)) continue;
            await mail.QueueAsync(address.Address, "Neuer Mitgliedsantrag", body, NoticeKind, app.Id, ct: ct);
            sent++;
        }
        if (sent == 0) log.LogWarning("Application {Id}: nobody to notify, no Präsident or Vizepräsident with a valid address", app.Id);
    }

    private async Task StoreAsync(ApplicationDraft draft, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, CancellationToken ct)
    {
        var app = draft.Application;
        if (draft.Proof is { } proof)
        {
            app.ProofStorageKey = $"applications/{Guid.NewGuid():N}{proof.Extension}";
            app.ProofContentType = proof.ContentType;
            await files.SaveAsync(app.ProofStorageKey, new MemoryStream(proof.Content), ct);
        }
        try
        {
            db.MembershipApplications.Add(app);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            if (app.ProofStorageKey is not null) await files.DeleteAsync(app.ProofStorageKey, CancellationToken.None);
            throw;
        }
    }

    /// <summary>The token is in the fragment, so it reaches neither server logs nor referrers.</summary>
    private string ConfirmationLink(string token) => mail.Link("/antrag/bestaetigen#token=" + token);

    private string Deadline(MembershipApplication app) =>
        TimeZoneInfo.ConvertTime(app.SubmittedAt.AddDays(Math.Max(1, Club.Application.ConfirmationDays)), Vienna).ToString("dd.MM.yyyy, HH:mm 'Uhr'", De);
}
