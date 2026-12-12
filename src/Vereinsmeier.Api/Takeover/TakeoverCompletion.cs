using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Takeover;

/// <param name="Warnings">For the sender, e.g. that other persons use the address as well.</param>
public sealed record CompletionMailPreview(string To, string Subject, string Body, IReadOnlyList<string> Warnings);

public sealed record CompletionDeclarationDto(DeclarationKind Kind, string Text, bool Required, string? Url);

public sealed record CompletionData(string? FirstName, string? LastName, string? Email, string? Phone, string? CallSign, DateOnly? BirthDate,
    string? Street, string? PostalCode, string? City, DateOnly? EntryDate);

/// <param name="Role">"Person" or "Guardian".</param>
/// <param name="Data">The person's own data for the form; null once it was sent.</param>
/// <param name="Details">For the guardian: what the person entered; empty after the confirmation.</param>
public sealed record CompletionDto(string Role, string Name, bool Done, bool WaitingForGuardian, CompletionData? Data, List<DetailDto> Details,
    List<CompletionDeclarationDto> Declarations, string TextVersion, int? PrivacyInformation = null);

public sealed record CompletionForm(string? Token, string? FirstName, string? LastName, string? Email, string? Phone, string? CallSign, DateOnly? BirthDate,
    string? Street, string? PostalCode, string? City, DateOnly? EntryDate, string? GuardianName, string? GuardianEmail,
    bool StatutesAccepted, bool PrivacyAccepted, bool PhotoConsent, string? TextVersion, int? PrivacyInformation = null);

public sealed record CompletionResult(bool WaitingForGuardian);

/// <summary>
/// UC-T-04: the personal link. It shows only the person's own valid values: no sources, notes, contradictions or other
/// persons. What is entered becomes one more source that the Präsidium reviews; it never changes a member record.
/// </summary>
public sealed class TakeoverCompletion(VereinsDb db, PraesidiumMail mail, ApplicationLimits limits, IOptions<ClubOptions> options, ICurrentActor actor,
    TimeProvider clock, ILogger<TakeoverCompletion> log)
{
    public const string CompletionKind = "takeover-completion";
    public const string GuardianKind = "takeover-guardian";
    public const string UsedLinkBody = "Der persönliche Link aus dieser Nachricht gilt nicht mehr und wurde hier entfernt.";

    private const string InvalidLink = "Der Link ist ungültig oder abgelaufen. Hast du mehrere Nachrichten von uns bekommen, dann verwende den Link aus der neuesten. Sonst melde dich bitte beim Präsidium.";

    private ClubOptions Club => options.Value;
    private DateOnly Today => ClubTime.Today(clock);
    private string TextVersion => $"{Club.Takeover.StatutesTextVersion}/{Club.Application.TextVersion}";

    // Präsidium

    public async Task<CompletionMailPreview> PreviewAsync(Guid personId, CancellationToken ct = default)
    {
        var state = await TakeoverState.LoadAsync(db, Club, ct);
        var p = state.RequireRoot(personId);
        var to = Recipient(state, p);
        var warnings = new List<string>();
        var sharing = state.Roots.Where(x => x != p && state.RowsOf(x).Any(r => state.Data(r).GetValueOrDefault(TakeoverField.Email) == to)).Select(state.Label)
            .Concat(state.Members.Values.Where(m => string.Equals(m.Email, to, StringComparison.OrdinalIgnoreCase)).Select(m => m.FullName)).Distinct().ToList();
        if (sharing.Count > 0) warnings.Add($"Diese Adresse gehört auch zu: {string.Join(", ", sharing)}. Wer die Nachricht öffnet, sieht die Daten dieser Person.");
        if (TakeoverMatching.Find(state).Any(s => s.Strength == MatchStrength.Strong && (s.PersonId == p.Id || s.TargetId == p.Id)))
            warnings.Add("Für diese Person gibt es noch eine offene mögliche Dublette. Entscheide sie am besten vorher: Beim Zusammenführen wird der Link ungültig.");
        var (subject, body) = Text(state, p, "(persönlicher Link)", clock.GetUtcNow().AddDays(Days));
        return new(to, subject, body, warnings);
    }

    private int Days => Math.Clamp(Club.Takeover.CompletionDays, 1, 90);

    /// <summary>Address of the person's link, or the reason why none can be sent.</summary>
    private string Recipient(TakeoverState state, TakeoverPerson p)
    {
        if (p.Status == TakeoverStatus.NotMember) throw new DomainException("Für „kein Mitglied“ wird kein Link verschickt.");
        if (p.MemberId is not null) throw new DomainException("Diese Person ist schon Mitglied und ändert ihre Daten unter „Mein Bereich“.");
        if (p.ApplicationId is not null) throw new DomainException("Für diese Person gibt es einen offenen Antrag; dort stehen ihre Angaben.");
        var email = state.Field(p, TakeoverField.Email);
        if (email.Status == FieldStatus.Contradiction) throw new DomainException("Bitte zuerst die richtige E-Mail-Adresse wählen.");
        return email.Value ?? throw new DomainException("Es gibt keine E-Mail-Adresse. Du kannst eine eintragen.");
    }

    public Task SendAsync(Guid personId, CancellationToken ct = default) => TakeoverModel.LockedAsync(db, async () =>
    {
        var state = await TakeoverState.LoadAsync(db, Club, ct);
        var p = state.RequireRoot(personId);
        var to = Recipient(state, p);
        if (!limits.Allows(CompletionKind, to)) throw new DomainException("An diese Adresse gingen in den letzten 24 Stunden schon mehrere Links. Bitte warte bis morgen.");
        var now = clock.GetUtcNow();
        // Only the newest link works.
        await TakeoverCleanup.RevokeAsync(db, state.InvitationsOf(p), now, ct);
        var token = ApplicationIntake.NewToken();
        var invitation = new TakeoverInvitation
        {
            PersonId = p.Id, Email = to, TokenHash = ApplicationIntake.Hash(token), SentAt = now, SentBy = actor.Name, ExpiresAt = now.AddDays(Days),
        };
        db.TakeoverInvitations.Add(invitation);
        var (subject, body) = Text(state, p, Link(token), invitation.ExpiresAt);
        await mail.QueueAsync(to, subject, body, CompletionKind, invitation.Id, ct: ct);
        limits.Record(CompletionKind, to);
    }, ct);

    public Task RevokeAsync(Guid personId, CancellationToken ct = default) => TakeoverModel.LockedAsync(db, async () =>
    {
        var state = await TakeoverState.LoadAsync(db, Club, ct);
        await TakeoverCleanup.RevokeAsync(db, state.InvitationsOf(state.RequireRoot(personId)), clock.GetUtcNow(), ct);
    }, ct);

    private (string Subject, string Body) Text(TakeoverState state, TakeoverPerson p, string link, DateTimeOffset until)
    {
        var firstName = state.Field(p, TakeoverField.FirstName).Value;
        return ($"Bitte prüfe deine Daten bei {Club.Name}",
            $"Hallo{(firstName is null ? "" : " " + firstName)},\n\n{Club.Name} überträgt die bisherige Mitgliederliste in eine neue Mitgliederverwaltung. "
            + $"Bitte prüfe und ergänze deine Daten bis {ClubTime.Text(until)} über deinen persönlichen Link:\n\n{link}\n\n"
            + "Gib den Link nicht weiter: Er zeigt deine Daten. Nach dem Absenden prüft das Präsidium deine Angaben.\n\n"
            + $"Betrifft dich das nicht, dann gib uns bitte kurz Bescheid.\n\nDas Präsidium von {Club.Name}");
    }

    /// <summary>The token is in the fragment, so it reaches neither server logs nor referrers.</summary>
    private string Link(string token) => mail.Link("/meine-angaben#token=" + token);

    // Public, by token

    private sealed record Opened(TakeoverState State, TakeoverPerson Person, TakeoverInvitation Invitation, bool Guardian);

    /// <summary>Every reason why a link does not work gives the same answer.</summary>
    private async Task<Opened> FindAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200) throw new DomainException(InvalidLink);
        var hash = ApplicationIntake.Hash(token.Trim());
        var found = await db.TakeoverInvitations.AsNoTracking().SingleOrDefaultAsync(i => i.TokenHash == hash || i.GuardianTokenHash == hash, ct);
        if (found is null || found.RevokedAt is not null || found.ExpiresAt <= clock.GetUtcNow()) throw new DomainException(InvalidLink);
        var state = await TakeoverState.LoadAsync(db, Club, ct);
        var invitation = state.Invitations.Single(i => i.Id == found.Id);
        var person = state.Root(state.Persons[invitation.PersonId]);
        if (person.Status is TakeoverStatus.Done or TakeoverStatus.NotMember) throw new DomainException(InvalidLink);
        // The address was corrected after sending: the old recipient may be somebody else.
        if (invitation.SubmittedAt is null && state.Field(person, TakeoverField.Email).Value is var email
            && (email is null || TakeoverValues.Key(TakeoverField.Email, email) != TakeoverValues.Key(TakeoverField.Email, invitation.Email)))
            throw new DomainException(InvalidLink);
        return new(state, person, invitation, invitation.GuardianTokenHash == hash);
    }

    /// <summary>What the link is about; changes nothing.</summary>
    public async Task<CompletionDto> OpenAsync(string? token, CancellationToken ct = default)
    {
        var (state, person, i, guardian) = await FindAsync(token, ct);
        var answers = i.Answers is null ? null : TakeoverValues.Read(i.Answers);
        var waiting = i.SubmittedAt is not null && i.CompletedAt is null;
        // A used link only says that it was used.
        if (guardian && i.CompletedAt is not null) return new("Guardian", "", true, false, null, [], [], TextVersion);
        if (guardian)
            return new("Guardian", answers is null ? "" : $"{answers[TakeoverField.FirstName]} {answers[TakeoverField.LastName]}", false, waiting, null,
                answers is null ? [] : Details(answers),
                System.Text.Json.JsonSerializer.Deserialize<List<GivenDeclaration>>(i.Declarations, TakeoverValues.Json)!.Select(d => new CompletionDeclarationDto(d.Kind, d.Text, false, null)).ToList(), TextVersion);
        if (i.SubmittedAt is not null) return new("Person", "", true, waiting, null, [], [], TextVersion);

        var information = await Privacy.PrivacyInformationService.CurrentNumberAsync(db, ct);
        // A contradiction is not shown: one of the values may belong to somebody else.
        var v = state.Fields(person).ToDictionary(f => f.Field, f => f.Status == FieldStatus.Contradiction ? null : f.Value);
        var (street, postalCode, city) = TakeoverValues.AddressParts(v[TakeoverField.Address]);
        var data = new CompletionData(v[TakeoverField.FirstName], v[TakeoverField.LastName], v[TakeoverField.Email], v[TakeoverField.Phone], v[TakeoverField.CallSign],
            TakeoverValues.StoredDate(v[TakeoverField.BirthDate]), street, postalCode, city, TakeoverValues.StoredDate(v[TakeoverField.EntryDate]));
        return new("Person", $"{data.FirstName} {data.LastName}".Trim(), false, false, data, [],
            Texts(information).Select(t => new CompletionDeclarationDto(t.Kind, t.Text, t.Required, t.Url)).ToList(), TextVersion, information);
    }

    private IEnumerable<(DeclarationKind Kind, string Text, string Version, bool Required, string? Url)> Texts(int? information)
    {
        var a = Club.Application;
        yield return (DeclarationKind.Statutes, Club.Takeover.StatutesText, Club.Takeover.StatutesTextVersion, true, a.StatutesUrl);
        yield return (DeclarationKind.Privacy, a.PrivacyText, a.TextVersion, true, information is { } n ? $"{Privacy.PrivacyInformationService.Path}/{n}" : a.PrivacyUrl);
        yield return (DeclarationKind.Photo, a.PhotoText, a.TextVersion, false, null);
    }

    private List<DetailDto> Details(Dictionary<TakeoverField, string> answers) =>
        TakeoverValues.Decided.Select(f => (Field: f, Value: TakeoverValues.Get(answers, f))).Where(x => x.Value is not null)
            .Select(x => new DetailDto(TakeoverValues.Label(x.Field), TakeoverValues.Display(x.Field, x.Value!, Club))).ToList();

    public Task<CompletionResult> SubmitAsync(CompletionForm f, CancellationToken ct = default) => TakeoverModel.LockedAsync(db, async () =>
    {
        var (state, person, i, guardian) = await FindAsync(f.Token, ct);
        if (guardian) throw new DomainException(InvalidLink);
        if (i.SubmittedAt is not null) return new CompletionResult(i.CompletedAt is null); // sent twice
        // The declaration refers to the version that was shown; a new one may have been published meanwhile.
        if (f.TextVersion != TextVersion || f.PrivacyInformation != await Privacy.PrivacyInformationService.CurrentNumberAsync(db, ct)) throw new DomainException("Das Formular wurde inzwischen geändert. Bitte öffne den Link aus der E-Mail noch einmal.");

        var errors = new List<string>();
        var answers = new Dictionary<TakeoverField, string>();
        void Set(TakeoverField field, string? value)
        {
            if (!string.IsNullOrEmpty(value)) answers[field] = value;
        }
        Set(TakeoverField.FirstName, ApplicationRules.Name(f.FirstName, "Vorname", errors));
        Set(TakeoverField.LastName, ApplicationRules.Name(f.LastName, "Nachname", errors));
        var email = ApplicationRules.Email(f.Email, "E-Mail-Adresse", errors);
        if (string.IsNullOrWhiteSpace(f.Email)) errors.Add("E-Mail-Adresse fehlt.");
        Set(TakeoverField.Email, email);
        var phone = ApplicationRules.Phone(f.Phone, "Telefonnummer", errors);
        Set(TakeoverField.Phone, TakeoverValues.Phone(phone) ?? phone);
        Set(TakeoverField.CallSign, ApplicationRules.CallSign(f.CallSign, errors));
        var birth = ApplicationRules.BirthDate(f.BirthDate, "Geburtsdatum", Today, errors);
        Set(TakeoverField.BirthDate, birth?.ToString("yyyy-MM-dd"));
        Set(TakeoverField.Street, ApplicationRules.Text(f.Street, "Straße", 200, errors));
        Set(TakeoverField.PostalCode, ApplicationRules.Text(f.PostalCode, "Postleitzahl", 10, errors));
        Set(TakeoverField.City, ApplicationRules.Text(f.City, "Ort", 100, errors));
        if (string.IsNullOrWhiteSpace(f.Street) || string.IsNullOrWhiteSpace(f.PostalCode) || string.IsNullOrWhiteSpace(f.City)) errors.Add("Die Adresse ist nicht vollständig.");
        if (f.EntryDate is { } entry)
        {
            if (entry > Today || entry < Today.AddYears(-120) || entry < birth) errors.Add("Das Eintrittsdatum ist ungültig.");
            else Set(TakeoverField.EntryDate, entry.ToString("yyyy-MM-dd"));
        }
        // The earlier birth date counts as well: a typing error must not skip the guardian.
        var known = TakeoverValues.StoredDate(state.Field(person, TakeoverField.BirthDate).Value);
        var minor = (birth is { } b && FeeRules.Age(b, Today) < ApplicationRules.AdultAge) || (known is { } k && FeeRules.Age(k, Today) < ApplicationRules.AdultAge);
        if (minor)
        {
            i.GuardianName = ApplicationRules.Name(f.GuardianName, "Name der erziehungsberechtigten Person", errors);
            i.GuardianEmail = ApplicationRules.Email(f.GuardianEmail, "E-Mail-Adresse der erziehungsberechtigten Person", errors);
            if (string.IsNullOrWhiteSpace(f.GuardianEmail)) errors.Add("E-Mail-Adresse der erziehungsberechtigten Person fehlt.");
            else if (i.GuardianEmail is { } g && (g == email || string.Equals(g, i.Email, StringComparison.OrdinalIgnoreCase)))
                errors.Add("Die erziehungsberechtigte Person braucht eine andere E-Mail-Adresse als die, an die dieser Link ging. Habt ihr nur eine gemeinsame, meldet euch bitte beim Präsidium.");
        }
        if (!f.StatutesAccepted) errors.Add("Bitte bestätige die Anerkennung der Statuten.");
        if (!f.PrivacyAccepted) errors.Add("Bitte bestätige die Datenschutzinformation.");
        if (errors.Count > 0) throw new DomainException(string.Join(" ", errors));
        if (minor && !limits.Allows(ApplicationIntake.GuardianKind, i.GuardianEmail!))
            throw new ApplicationLimitException(StatusCodes.Status429TooManyRequests,
                "An die E-Mail-Adresse der erziehungsberechtigten Person haben wir in den letzten 24 Stunden schon mehrere Nachrichten geschickt. Bitte versuche es morgen noch einmal.");

        var now = clock.GetUtcNow();
        i.SubmittedAt = now;
        i.Declarations = System.Text.Json.JsonSerializer.Serialize(Texts(f.PrivacyInformation).Where(t => t.Required || f.PhotoConsent)
            .Select(t => new GivenDeclaration(t.Kind, t.Text, t.Version, now, t.Kind == DeclarationKind.Privacy ? f.PrivacyInformation : null)), TakeoverValues.Json);
        await TakeoverCleanup.ClearTokenAsync(db, i.Id, CompletionKind, ct);
        if (!minor)
        {
            Complete(state, person, i, answers, now);
            return new CompletionResult(false);
        }
        i.Answers = TakeoverValues.Write(answers);
        await AskGuardianAsync(i, $"{answers[TakeoverField.FirstName]} {answers[TakeoverField.LastName]}", now, ct);
        return new CompletionResult(true);
    }, ct);

    private async Task AskGuardianAsync(TakeoverInvitation i, string name, DateTimeOffset now, CancellationToken ct)
    {
        var token = ApplicationIntake.NewToken();
        i.GuardianTokenHash = ApplicationIntake.Hash(token);
        // The guardian can only act from now on.
        if (now.AddDays(ApplicationIntake.GuardianDays) is var end && end > i.ExpiresAt) i.ExpiresAt = end;
        await mail.QueueAsync(i.GuardianEmail!, $"Bitte bestätige die Angaben von {name}",
            $"Hallo,\n\n{name} hat Daten für die Mitgliederverwaltung von {Club.Name} ergänzt, ist noch nicht volljährig und hat dich als "
            + $"erziehungsberechtigte Person angegeben. Bitte prüfe und bestätige die Angaben bis {ClubTime.Text(i.ExpiresAt)}:\n\n{Link(token)}\n\n"
            + "Ohne deine Bestätigung werden die Angaben nicht verwendet und gelöscht.\n\n"
            + $"Betrifft dich das nicht, kannst du diese Nachricht ignorieren.\n\n{Club.Name}", GuardianKind, i.Id, ct: ct);
        limits.Record(ApplicationIntake.GuardianKind, i.GuardianEmail!);
    }

    /// <summary>The guardian confirms; repeating it changes nothing.</summary>
    public Task ConfirmAsync(string? token, CancellationToken ct = default) => TakeoverModel.LockedAsync(db, async () =>
    {
        var (state, person, i, guardian) = await FindAsync(token, ct);
        if (!guardian) throw new DomainException(InvalidLink);
        if (i.CompletedAt is not null) return;
        Complete(state, person, i, TakeoverValues.Read(i.Answers!), clock.GetUtcNow());
        await TakeoverCleanup.ClearTokenAsync(db, i.Id, GuardianKind, ct);
    }, ct);

    /// <summary>The answers become a row of the source "Angaben der Person"; a later answer replaces the earlier one of the same record,
    /// but never that of a merged one, which would keep it after the merge is undone.</summary>
    private void Complete(TakeoverState state, TakeoverPerson person, TakeoverInvitation i, Dictionary<TakeoverField, string> answers, DateTimeOffset now)
    {
        var source = state.Sources.Values.FirstOrDefault(s => s.Kind == TakeoverSourceKind.Completion);
        if (source is null)
            db.TakeoverSources.Add(source = new() { Kind = TakeoverSourceKind.Completion, Name = TakeoverState.CompletionSource, CreatedAt = now, CreatedBy = actor.Name });
        var row = state.Rows.FirstOrDefault(r => r.SourceId == source.Id && r.PersonId == person.Id);
        if (row is null)
        {
            var key = TakeoverValues.Hash(source.Id.ToString("N"), person.Id.ToString("N"));
            db.TakeoverRows.Add(row = new() { SourceId = source.Id, PersonId = person.Id, KeyHash = key, NaturalKeyHash = key });
        }
        row.Data = TakeoverValues.Write(answers);
        row.ContentHash = TakeoverValues.Hash(row.Data);
        row.ImportedAt = now;
        i.Answers = null;
        i.CompletedAt = now;
        log.LogInformation("Takeover: person {Id} completed the own data", person.Id);
    }
}
