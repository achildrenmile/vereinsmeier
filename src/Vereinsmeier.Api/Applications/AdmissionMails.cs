using System.Globalization;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public sealed record MailText(string Subject, string Body)
{
    public const int MaxSubject = 200;
    public const int MaxBody = 10_000;

    /// <summary>Checks a text edited by a person before it is sent.</summary>
    public static MailText Validated(string? subject, string? body)
    {
        subject = subject?.Trim() ?? "";
        body = body?.Replace("\r\n", "\n").Trim() ?? "";
        if (subject == "") throw new DomainException("Der Betreff fehlt.");
        if (body == "") throw new DomainException("Der Text der Mail fehlt.");
        if (subject.Length > MaxSubject || subject.Any(char.IsControl)) throw new DomainException($"Der Betreff muss einzeilig sein und darf höchstens {MaxSubject} Zeichen haben.");
        if (body.Length > MaxBody) throw new DomainException($"Der Text ist zu lang (max. {MaxBody} Zeichen).");
        var open = MailTemplate.Unknown(subject + "\n" + body, []).ToList();
        if (open.Count > 0) throw new DomainException($"Der Text enthält noch Platzhalter: {string.Join(", ", open.Select(p => "{" + p + "}"))}.");
        return new(subject, body);
    }
}

/// <summary>Texts and sending of the mails around decision, payment and admission. Everything is stored by the caller's save.</summary>
public sealed class AdmissionMails(PraesidiumMail mail, IOptions<ClubOptions> options, ILogger<AdmissionMails> log, IOptions<LoginAccountOptions>? login = null)
{
    public const string AcceptedKind = "application-accepted";
    public const string RejectedKind = "application-rejected";
    public const string DecisionKind = "application-decision";
    public const string ReminderKind = "application-payment-reminder";
    public const string LapsedKind = "application-lapsed";
    public const string PaymentWaitingKind = "application-payment-waiting";
    public const string PossiblePaymentKind = "application-possible-payment";

    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");
    private ClubOptions Club => options.Value;

    public static string Euro(decimal amount) => amount.ToString("0.00", De) + " €";
    private static string Date(DateOnly d) => d.ToString("dd.MM.yyyy", De);
    private string Signature => $"Das Präsidium von {Club.Name}";

    private static string Lines(int feeYear, decimal membershipFee, string? courseName, decimal courseFee) =>
        string.Join('\n', new[]
        {
            membershipFee > 0 ? $"Mitgliedsbeitrag {feeYear}: {Euro(membershipFee)}" : null,
            courseName is not null ? $"Kursgebühr {courseName}: {Euro(courseFee)}" : null,
        }.Where(l => l is not null));

    public MailText AcceptancePreview(MembershipApplication a, AdmissionTerms terms, string reference)
    {
        if (terms.Total > 0) RequireIban();
        var t = Club.MailTemplates;
        var template = !terms.Free ? t.AcceptanceBody
            : terms.Total > 0
                ? "Liebe/r {vorname},\n\ndanke für deinen Antrag! Wir freuen uns, dich bei {verein} aufzunehmen. "
                    + "Deine Mitgliedschaft ist beitragsfrei und beginnt sofort.\n\nOffen ist noch die Gebühr für deinen Kurs:\n\n"
                    + "{positionen}\nGesamt: {betrag} €\n\nIBAN: {iban}\nVerwendungszweck: {verwendungszweck}\n\n"
                    + "Bitte überweise den Betrag bis {faellig}. Den QR-Code im Anhang kannst du mit deiner Banking-App scannen.\n\nDanke!\nDas Präsidium von {verein}"
                : "Liebe/r {vorname},\n\ndanke für deinen Antrag! Wir freuen uns, dich bei {verein} aufzunehmen. "
                    + "Deine Mitgliedschaft ist beitragsfrei und beginnt sofort.\n\nDas Präsidium von {verein}";
        var values = Values(a);
        values["positionen"] = Lines(terms.FeeYear, terms.MembershipFee, a.CourseName, terms.CourseFee);
        values["jahr"] = terms.FeeYear.ToString(CultureInfo.InvariantCulture);
        values["betrag"] = terms.Total.ToString("0.00", De);
        values["iban"] = FeeNoticePdf.FormatIban(Club.Iban);
        values["verwendungszweck"] = reference;
        values["faellig"] = Date(terms.DueOn);
        return new(MailTemplate.Render(t.AcceptanceSubject, values), MailTemplate.Render(template, values));
    }

    public MailText RejectionPreview(MembershipApplication a) =>
        new(MailTemplate.Render(Club.MailTemplates.RejectionSubject, Values(a)), MailTemplate.Render(Club.MailTemplates.RejectionBody, Values(a)));

    public Task AcceptedAsync(MembershipApplication a, MailText text, CancellationToken ct) =>
        ToApplicantAsync(a, text, AcceptedKind, a.Total > 0 ? PaymentQr(a) : null, ct);

    public Task RejectedAsync(MembershipApplication a, MailText text, CancellationToken ct) => ToApplicantAsync(a, text, RejectedKind, null, ct);

    /// <summary>Informs the whole Präsidium. The internal note stays in the app.</summary>
    public async Task DecisionAsync(MembershipApplication a, CancellationToken ct)
    {
        var accepted = a.Status != ApplicationStatus.Rejected;
        var verdict = accepted ? "angenommen" : "abgelehnt";
        var body = $"Hallo,\n\n{a.DecidedBy} hat den Mitgliedsantrag von {a.FullName} {verdict}.\n\n"
            + (accepted ? $"Beitragskategorie: {CategoryLabel(a)}\nMitgliedsart: {TypeLabel(a.MemberType)}\n"
                + (a.Total > 0 ? Lines(a.FeeYear!.Value, a.MembershipFee, a.CourseName, a.CourseFee) + $"\nZahlungsreferenz: {a.Reference}\n" : "")
                + (a.Status == ApplicationStatus.Completed ? "Die Mitgliedschaft ist beitragsfrei und damit sofort wirksam.\n" : "Die Mitgliedschaft wird mit dem ersten Mitgliedsbeitrag wirksam.\n")
                + "\n" : "")
            + (a.FrameworkResolution is { Length: > 0 } r ? $"Grundlage: Rahmenbeschluss {r}\n\n" : "")
            + $"Zum Antrag: {Link(a)}\n\nvereinsmeier";
        await ToBoardAsync(await mail.AllAsync(ct), $"Mitgliedsantrag {verdict}: {a.FullName}", body, DecisionKind, a, ct);
    }

    /// <param name="members">The applicant first, then the household members.</param>
    public Task WelcomeAsync(MembershipApplication a, IReadOnlyList<Member> members, CancellationToken ct)
    {
        var m = members[0];
        var body = $"Liebe/r {m.FirstName},\n\nherzlich willkommen bei {Club.Name}! "
            + $"Du bist ab {Date(m.EntryDate!.Value)} {TypeLabel(m.Type)} mit der Mitgliedsnummer {m.Number}.\n\n"
            + (a.MembershipFee > 0 ? $"Dein Mitgliedsbeitrag für {a.FeeYear} ist eingelangt, danke!\n\n" : "Deine Mitgliedschaft ist derzeit beitragsfrei.\n\n")
            + (members.Count > 1
                ? "Aus deinem Haushalt sind ebenfalls Mitglied:\n" + string.Join('\n', members.Skip(1).Select(h => $"{h.FullName}, Mitgliedsnummer {h.Number}")) + "\n\n"
                : "")
            + (a.CourseName is not null && !a.CoursePaid ? $"Die Gebühr für den Kurs „{a.CourseName}“ ({Euro(a.CourseFee)}) ist noch offen. Den Zugang zum Kurs bekommst du nach der Zahlung.\n\n" : "")
            + (login?.Value.Configured == true
                ? $"In deinem persönlichen Bereich siehst du deine Daten und Beiträge: {mail.Link("/")}\nFür den Zugang bekommst du eine eigene E-Mail, mit der du dein Passwort festlegst.\n\n" : "")
            + $"Wir freuen uns auf dich!\n{Signature}";
        return ToApplicantAsync(a, new($"Willkommen bei {Club.Name}", body), MemberNotifier.WelcomeKind, null, ct);
    }

    public Task PaymentReminderAsync(MembershipApplication a, DateOnly lastDay, CancellationToken ct)
    {
        var body = $"Liebe/r {a.FirstName},\n\nwir haben deinen Mitgliedsantrag angenommen, aber noch keinen Zahlungseingang gefunden.\n\n"
            + $"{Lines(a.FeeYear!.Value, a.MembershipFee, a.CourseName, a.CourseFee)}\nGesamt: {Euro(a.Total)}\n\n"
            + $"IBAN: {FeeNoticePdf.FormatIban(Club.Iban)}\nVerwendungszweck: {a.Reference}\n\n"
            + $"Wenn bis {Date(lastDay)} keine Zahlung einlangt, verfällt die Zusage und wir schließen den Antrag.\n"
            + $"Falls du schon bezahlt hast, ist diese Nachricht gegenstandslos.\n\nDanke!\n{Signature}";
        return ToApplicantAsync(a, new($"Erinnerung: dein Mitgliedsantrag bei {Club.Name}", body), ReminderKind, PaymentQr(a), ct);
    }

    /// <param name="possiblePayments">Credits with the same name and amount that the deciders have not been told about yet.</param>
    public async Task LapsedAsync(MembershipApplication a, int possiblePayments, CancellationToken ct)
    {
        await ToApplicantAsync(a, new($"Dein Mitgliedsantrag bei {Club.Name} ist verfallen",
            $"Liebe/r {a.FirstName},\n\nwir haben leider keine Zahlung zu deinem Mitgliedsantrag gefunden. Die Zusage ist damit verfallen und der Antrag ist geschlossen. "
            + $"Es entstehen dir keine Kosten; bitte überweise nichts mehr.\n\nWenn du weiterhin Mitglied werden möchtest, kannst du jederzeit einen neuen Antrag stellen.\n\n{Signature}"),
            LapsedKind, null, ct);
        await ToBoardAsync(await mail.DecidersAsync(ct), $"Mitgliedsantrag verfallen: {a.FullName}",
            $"Hallo,\n\nzum angenommenen Antrag von {a.FullName} ist keine Zahlung bestätigt worden. Die Zusage ist verfallen, es wurde nichts vorgeschrieben.\n\n"
            + (possiblePayments > 0 ? $"Achtung: {possiblePayments} Bankbuchung(en) ohne Verwendungszweck passen zu Name und Betrag. Bitte prüfen, ob etwas zurückzuzahlen ist.\n\n" : "")
            + $"Zum Antrag: {Link(a)}\n\nvereinsmeier", LapsedKind, a, ct);
    }

    /// <summary>Closed by a person. The reason stays in the app.</summary>
    public async Task ClosedAsync(MembershipApplication a, string closedBy, CancellationToken ct)
    {
        await ToApplicantAsync(a, new($"Dein Mitgliedsantrag bei {Club.Name} ist geschlossen",
            $"Liebe/r {a.FirstName},\n\nwir haben deinen Mitgliedsantrag geschlossen; die Zusage gilt damit nicht mehr. "
            + $"Es entstehen dir keine Kosten; bitte überweise nichts mehr.\n\nWenn du weiterhin Mitglied werden möchtest, kannst du jederzeit einen neuen Antrag stellen.\n\n{Signature}"),
            LapsedKind, null, ct);
        await ToBoardAsync(await mail.AllAsync(ct), $"Mitgliedsantrag geschlossen: {a.FullName}",
            $"Hallo,\n\n{closedBy} hat den angenommenen Mitgliedsantrag von {a.FullName} geschlossen. Es wurde nichts vorgeschrieben.\n\n"
            + $"Zum Antrag: {Link(a)}\n\nvereinsmeier", DecisionKind, a, ct);
    }

    /// <summary>A credit without the payment reference does not stop the lapse, so the deciders have to look at it in time.</summary>
    public async Task PossiblePaymentAsync(MembershipApplication a, int suggestions, DateOnly lastDay, CancellationToken ct) =>
        await ToBoardAsync(await mail.DecidersAsync(ct), $"Mögliche Zahlung: Mitgliedsantrag {a.FullName}",
            $"Hallo,\n\nzum Antrag von {a.FullName} gibt es {suggestions} Bankbuchung(en) mit passendem Namen und Betrag, aber ohne Verwendungszweck. "
            + $"Ohne Bestätigung verfällt die Zusage nach dem {Date(lastDay)}.\n\nBitte prüfen: {Link(a)}\n\nvereinsmeier", PossiblePaymentKind, a, ct);

    public async Task PaymentWaitingAsync(MembershipApplication a, int suggestions, CancellationToken ct) =>
        await ToBoardAsync(await mail.DecidersAsync(ct), $"Zahlung prüfen: Mitgliedsantrag {a.FullName}",
            $"Hallo,\n\ndie Zahlungsfrist für den Antrag von {a.FullName} ist abgelaufen, aber es gibt {suggestions} Bankbuchung(en) mit dem richtigen Verwendungszweck, die noch niemand bestätigt hat. "
            + $"Der Antrag bleibt deshalb offen.\n\nBitte prüfen: {Link(a)}\n\nvereinsmeier", PaymentWaitingKind, a, ct);

    private string Link(MembershipApplication a) => mail.Link($"/antraege/{a.Id}");

    private string CategoryLabel(MembershipApplication a) => Club.FeeCategories.FirstOrDefault(c => c.Key == a.FeeCategory)?.Label ?? a.FeeCategory;

    private static string TypeLabel(MemberType t) => t == MemberType.Ordinary ? "ordentliches Mitglied" : "Fördermitglied";

    private Dictionary<string, string> Values(MembershipApplication a) => new()
    {
        ["verein"] = Club.Name, ["vorname"] = a.FirstName, ["nachname"] = a.LastName,
    };

    private void RequireIban()
    {
        if (!BankDetails.IsValidIban(Club.Iban)) throw new DomainException("Die IBAN des Vereins fehlt oder ist ungültig. Bitte in den Einstellungen eintragen.");
    }

    private (string, byte[], string) PaymentQr(MembershipApplication a)
    {
        RequireIban();
        var name = Club.Name.Length > 70 ? Club.Name[..70] : Club.Name;
        return ("Zahlung-QR.png", EpcQr.Png(EpcQr.Payload(name, Club.Iban, Club.Bic, a.Total, a.Reference!)), "image/png");
    }

    private async Task ToApplicantAsync(MembershipApplication a, MailText text, string kind, (string, byte[], string)? attachment, CancellationToken ct)
    {
        try
        {
            await mail.QueueAsync(a.Email, text.Subject, text.Body, kind, a.Id, attachment is { } f ? [f] : null, ct);
        }
        catch (MimeKit.ParseException)
        {
            throw new DomainException("Die E-Mail-Adresse im Antrag ist ungültig; die Mail kann nicht verschickt werden.");
        }
    }

    /// <summary>One wrong address in the Präsidium must not block a decision.</summary>
    private async Task ToBoardAsync(IEnumerable<string> recipients, string subject, string body, string kind, MembershipApplication a, CancellationToken ct)
    {
        foreach (var to in recipients)
        {
            try { await mail.QueueAsync(to, subject, body, kind, a.Id, ct: ct); }
            catch (MimeKit.ParseException) { log.LogWarning("Mail ({Kind}) skipped: invalid address of a Präsidium member", kind); }
        }
    }
}
