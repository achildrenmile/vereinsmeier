using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Api.Privacy;

/// <param name="Until">Last day the data is kept; null: no fixed end.</param>
public sealed record StaysDto(string What, string Reason, DateOnly? Until);

/// <param name="Blocker">Why it cannot be erased now; null: it can.</param>
public sealed record ErasableDto(Guid Id, string Name, string Text, string? Blocker);

/// <param name="Auditor">Terms of an external auditor (UC-K-05).</param>
/// <param name="Takeover">Records in the staging area of the takeover (UC-T-01).</param>
/// <param name="Unclear">Staged records that may belong to the person and tasks that name them; somebody has to look at them.</param>
/// <param name="Removed">What the erasure removes.</param>
/// <param name="Manual">What a person has to do outside this function.</param>
/// <param name="Others">Records with the same address but another name; they are not part of the request.</param>
/// <param name="AnswerText">Suggested answer with the reasons for what stays.</param>
public sealed record ErasurePreviewDto(ErasableDto? Member, ErasableDto? Auditor, List<ErasableDto> Applications, List<string> Removed, List<StaysDto> Stays, List<string> Manual, List<string> Others,
    string AnswerText, ErasableDto? Takeover, List<string> Unclear);

/// <summary>For the person handling an access request: what the export leaves out on purpose.</summary>
/// <param name="TaskTexts">The export holds free texts of tasks; names the app does not know are not masked in them.</param>
public sealed record ExportHintsDto(List<string> Others, List<string> Unclear, bool TaskTexts);

/// <param name="Member">Anonymise the member record of the request.</param>
/// <param name="ApplicationIds">Applications to delete, from the preview.</param>
/// <param name="Auditor">Anonymise the terms as external auditor.</param>
/// <param name="Takeover">Empty the records in the staging area of the takeover.</param>
public sealed record EraseInput(bool Member, List<Guid>? ApplicationIds, bool Auditor = false, bool Takeover = false);

/// <summary>Access export and erasure for a data subject request. Both need a checked identity; nothing is erased without a person choosing it.</summary>
public sealed class RequestFulfilment(VereinsDb db, SelfService self, RetentionService retention, ApplicationDeletionJob applications, IFileStore files, ProcessingRecord record,
    IOptionsSnapshot<ClubOptions> club, ICurrentActor actor, TimeProvider clock)
{
    private const string Rights = "Du hast das Recht auf Berichtigung, Löschung, Einschränkung der Verarbeitung, Datenübertragbarkeit und Widerspruch. "
        + "Eine Einwilligung kannst du jederzeit widerrufen. Du kannst dich bei der Österreichischen Datenschutzbehörde beschweren (dsb.gv.at).";

    /// <summary>GDPR Art. 15/20: everything held about the person, as one JSON document.</summary>
    public async Task<object> ExportAsync(Guid id, CancellationToken ct = default)
    {
        var (r, member) = await LoadAsync(id, ct);
        if (r.Kind is not (RequestKind.Access or RequestKind.Portability)) throw new DomainException("Den Export gibt es nur für Auskunft und Datenübertragung.");
        // Only approved contents go out; a draft may still be incomplete.
        var entries = (await record.ApprovedAsync(ct))?.Entries ?? [];
        var settings = await PrivacySettingsService.LoadAsync(db, ct);
        var info = new
        {
            controller = club.Value.Name, settings.ControllerDetails, settings.ContactName, settings.ContactEmail,
            processingNote = entries.Count > 0 ? null
                : "Das Verarbeitungsverzeichnis ist noch nicht freigegeben. Zwecke, Rechtsgrundlagen, Empfänger und Speicherdauer teilt dir der Verein in seiner Antwort mit.",
            processing = entries.Select(e => new
            {
                e.Title, e.Purpose, e.LegalBasis, e.DataCategories, e.Recipients, externalServices = e.Processors.Select(p => p.Name), e.ThirdCountries, e.ErasurePeriods,
            }),
            source = "Die Daten stammen von dir selbst, von der Person, die einen Antrag für deinen Haushalt gestellt hat, von Kontoauszügen, aus früheren Listen des Vereins und aus der Arbeit des Vereins.",
            automatedDecisions = "Es gibt keine automatisierten Entscheidungen.",
            rights = Rights,
        };
        if (member is not null)
        {
            // The request may name an earlier address; the member export only knows the current one.
            var other = string.Equals(r.Email, member.Email, StringComparison.OrdinalIgnoreCase) ? null : await PersonalData.FindAsync(db, [r.Email], [r.Name, member.FullName], ct, member.Id);
            return new { exportedAt = clock.GetUtcNow(), information = info, data = await self.ExportAsync(member, ct, readByPraesidium: true), otherAddress = other is null ? null : PersonalData.Export(other) };
        }

        var found = await FindAsync(r, member, ct);
        var email = r.Email?.ToLowerInvariant() ?? "";
        // Mails and receipts are only known by address. If somebody else uses it too, they might be about that person.
        if (found.Others.Count > 0 || await db.Members.AnyAsync(m => m.Email.ToLower() == email, ct)) email = "";
        var links = email == "" ? [] : await db.AccountLinks.AsNoTracking().Where(l => l.MemberId == null && l.Email.ToLower() == email).ToListAsync(ct);
        return new
        {
            exportedAt = clock.GetUtcNow(),
            information = info,
            data = new
            {
                applications = PersonalData.Export(found),
                internalNotes = PersonalData.InternalNotes(found.Staged.HasNote || found.Applications.Any(a => a.InternalNote is not null)),
                accountLinks = links.Select(l => new { l.Username, l.Email, Status = l.Status.ToString(), l.RequestedAt }),
                loginsToDelete = email == "" ? [] : await db.LoginRemovals.AsNoTracking().Where(l => l.Username != null && l.Username.ToLower() == email).Select(l => new { l.Username, since = l.CreatedAt }).ToListAsync(ct),
                receiptsSent = email == "" ? [] : await PersonalData.ReceiptsAsync(db, email, ct),
                mailsAndReceipts = email == "" ? "Nicht enthalten, weil keine E-Mail-Adresse angegeben ist oder auch andere Personen sie verwenden." : null,
                auditReports = found.AuditorTerms.Count == 0 ? [] : await PersonalData.AuditReportsAsync(db, [r.Name], ct),
                sentMails = email == "" ? [] : await db.SentMails.AsNoTracking().Where(m => m.To.ToLower() == email).OrderBy(m => m.At)
                    .Select(m => new { m.At, m.To, m.Subject, m.Kind }).ToListAsync(ct),
                dataSubjectRequests = new[] { PersonalData.ExportRequest(r) },
            },
        };
    }

    public async Task<ExportHintsDto> HintsAsync(Guid id, CancellationToken ct = default)
    {
        var (r, member) = await LoadAsync(id, ct);
        var found = await FindAsync(r, member, ct);
        return new(found.Others, await UnclearAsync(r, member, found, ct), member is not null && await Tasks.TaskPersonalData.InvolvedAsync(db, member.Id, ct));
    }

    public async Task<ErasurePreviewDto> PreviewAsync(Guid id, CancellationToken ct = default)
    {
        var (r, member) = await LoadAsync(id, ct);
        RequireErasure(r);
        return await PreviewAsync(r, member, null, ct);
    }

    /// <summary>
    /// Erases what the person chose in the preview and keeps the suggested answer with the request. Everything happens in one
    /// transaction. The files go last before the commit: if one cannot be deleted, nothing has changed and the erasure can be repeated.
    /// </summary>
    public async Task<string> EraseAsync(Guid id, EraseInput input, CancellationToken ct = default)
    {
        // Archive scans are drawn before the transaction: nobody waits for the renderer while locks are held.
        if (input.Member && await db.DataSubjectRequests.AsNoTracking().Where(r => r.Id == id).Select(r => r.MemberId).FirstOrDefaultAsync(ct) is { } person)
            await retention.PrepareArchiveAsync(person, ct);
        var committed = false;
        try
        {
            var answer = await EraseUnderLockAsync(id, input, ct);
            committed = true;
            return answer;
        }
        finally
        {
            await retention.FinishArchiveAsync(committed);
        }
    }

    private async Task<string> EraseUnderLockAsync(Guid id, EraseInput input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // A second erasure waits here and then sees that the first one is done; nobody can confirm an application meanwhile.
        await ApplicationIntake.LockAsync(db, ct);
        await RetentionService.LockAsync(db, ct);
        var (r, member) = await LoadAsync(id, ct);
        RequireErasure(r);
        var chosen = (input.ApplicationIds ?? []).Distinct().ToList();
        if (!input.Member && !input.Auditor && !input.Takeover && chosen.Count == 0) throw new DomainException("Bitte wähle aus, was gelöscht werden soll.");
        var preview = await PreviewAsync(r, member, input, ct);
        if (input.Member && preview.Member is null) throw new DomainException("Die Anfrage ist keinem Mitglied zugeordnet.");
        if (input.Auditor && preview.Auditor is null) throw new DomainException("Zu dieser Anfrage gibt es keine Funktionsperiode als Rechnungsprüfer/in.");
        if (input.Takeover && preview.Takeover is null) throw new DomainException("Zu dieser Anfrage gibt es keine Daten in der Übernahme.");
        var targets = chosen.Select(a => preview.Applications.SingleOrDefault(x => x.Id == a) ?? throw new DomainException("Der Antrag gehört nicht zu dieser Anfrage.")).ToList();
        if (input.Member) targets.Add(preview.Member!);
        if (input.Auditor) targets.Add(preview.Auditor!);
        if (targets.FirstOrDefault(t => t.Blocker is not null) is { } blocked) throw new DomainException($"{blocked.Text}: {blocked.Blocker}");

        var found = await FindAsync(r, member, ct);
        var terms = input.Auditor ? found.AuditorTerms.Select(t => t.Id).ToList() : [];
        var keys = new List<string>();
        foreach (var application in chosen)
            if (await applications.RemoveAsync(application, ct) is { ProofStorageKey: { } key }) keys.Add(key);
        r.ErasedAt = clock.GetUtcNow();
        r.ErasedBy = actor.Name;
        r.Answer = preview.AnswerText;
        if (input.Takeover) await TakeoverPersonalData.EraseAsync(db, found.Staged.Own, ct);
        if (input.Auditor) await retention.AnonymiseAuditorNowAsync(terms, ct);
        if (input.Member) keys.AddRange(await retention.AnonymiseNowAsync(member!.Id, ct));
        await db.SaveChangesAsync(ct);
        foreach (var key in keys) await files.DeleteAsync(key, CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
        await Archive.ArchiveFiles.DrainAsync(db, files, clock, null, ct: CancellationToken.None);
        return preview.AnswerText;
    }

    private async Task<ErasurePreviewDto> PreviewAsync(DataSubjectRequest r, Member? member, EraseInput? choice, CancellationToken ct)
    {
        var settings = await PrivacySettingsService.LoadAsync(db, ct);
        var found = await FindAsync(r, member, ct);
        var apps = found.Applications.Select(a => new ErasableDto(a.Id, a.FullName, $"Antrag vom {ClubTime.Text(ClubTime.Date(a.SubmittedAt))}",
            a.Status is ApplicationStatus.Applied or ApplicationStatus.Accepted ? "Über den Antrag ist noch nicht endgültig entschieden. Bitte lehne ihn zuerst ab oder schließe ihn." : null)).ToList();
        var removed = new List<string>();
        var stays = new List<StaysDto>();
        var manual = new List<string> { "Daten außerhalb der App (Website, Chatgruppen, Fotos, Postfächer) von Hand löschen." };
        // Without a choice: everything that can be erased. What stays although it could go needs a reason from the person deciding.
        bool Erases(ErasableDto e, bool chosen)
        {
            var erases = e.Blocker is null && (choice is null || chosen);
            if (!erases) stays.Add(new(e.Text, e.Blocker ?? $"{ProcessingTemplates.Todo}: Grund]", null));
            return erases;
        }
        if (apps.Count(a => Erases(a, choice?.ApplicationIds?.Contains(a.Id) == true)) > 0) removed.Add("Anträge mit Erklärungen, Nachweis und E-Mails");

        ErasableDto? auditor = null;
        var erasesAuditor = false;
        if (found.AuditorTerms.Count > 0)
        {
            auditor = new(found.AuditorTerms[0].Id, found.AuditorTerms[0].Name ?? "", "Daten als Rechnungsprüfer/in", await retention.AuditorBlockedAsync(found.AuditorTerms, ct));
            erasesAuditor = Erases(auditor, choice?.Auditor == true);
            if (erasesAuditor)
            {
                removed.Add("Name, E-Mail und Notiz bei den Funktionsperioden als Rechnungsprüfer/in");
                stays.Add(new("Zeitraum, Rechnungsjahre und Beschluss der Funktionsperioden", "Im Eintrag steht danach kein Name mehr.", null));
            }
        }

        ErasableDto? takeover = null;
        if (found.Staged is { Own.Count: > 0 } staged)
        {
            takeover = new(staged.Own[0], member?.FullName ?? r.Name, "Angaben in der Übernahme bestehender Daten", null);
            // Records linked to the member go with the member record.
            var withMember = choice?.Member == true && staged.Linked.Count == staged.Own.Count;
            if (withMember || Erases(takeover, choice?.Takeover == true))
            {
                removed.Add("Angaben aus früheren Listen des Vereins, persönlicher Link und E-Mails dazu");
                stays.Add(new("Prüfwerte (Hash) der Einträge aus früheren Listen", "Damit ein erneuter Import dieser Listen dich nicht wieder anlegt (Art. 6 Abs. 1 lit. f DSGVO).", staged.DeletesOn));
            }
        }
        // Pictures of lists may show this person, and what was read from them too. They are not searched by name, so a person has to look.
        if (found.Staged.Own.Count > 0 && await db.RecognitionJobs.AsNoTracking().CountAsync(j => j.OwnerKind == Recognition.RecognitionOwners.TakeoverSource, ct) is var pictures and > 0)
        {
            manual.Add($"Bilder von Listen in der Übernahme ({pictures}) und die daraus gelesenen Vorschläge prüfen: Sie können Angaben dieser Person zeigen und bleiben bis zur Löschung der Übernahme. Bei Bedarf unter Übernahme, Fotos und Scans löschen.");
            stays.Add(new("Bilder von Listen in der Übernahme und gelesene Vorschläge", $"{ProcessingTemplates.Todo}: Sie zeigen oft viele Personen und können nicht einzeln gelöscht werden. Bitte prüfen, ob sie diese Person zeigen, und gegebenenfalls das Bild löschen. Sonst werden sie mit der Übernahme gelöscht.]", found.Staged.DeletesOn));
        }
        if (found.Staged.GuardianIn.Count > 0)
            stays.Add(new("Angaben als erziehungsberechtigte Person in der Übernahme", "Sie gehören zu den Angaben der minderjährigen Person und werden mit diesen gelöscht.", found.Staged.DeletesOn));

        ErasableDto? erasable = null;
        var applicationIds = found.Applications.Select(a => a.Id).ToList();
        var claimIds = new List<Guid>();
        if (member is not null)
        {
            erasable = new(member.Id, member.FullName, "Mitgliedsdaten", await retention.BlockedAsync(member, ct));
            var erases = Erases(erasable, choice?.Member == true);
            if (erases)
            {
                removed.Add("Name, Adresse, E-Mail, Telefon, Geburtsdatum, Rufzeichen und Haushalt im Mitgliedseintrag");
                removed.Add("Mitgliedsantrag, Erklärungen, Einwilligungen, Verknüpfung mit dem Login und E-Mails");
                removed.Add("Einträge in den Empfängerlisten von Rundschreiben und die Einstellung dazu");
                stays.Add(new("Mitgliedsnummer, Mitgliedsart, Daten der Mitgliedschaft, Funktionsperioden im Präsidium und als Rechnungsprüfer/in, Meldungen an die Vereinsbehörde und Ausleihen",
                    "Im Mitgliedseintrag steht danach kein Name mehr. Ein Bezug zu dir ist nur noch über die hier genannten Aufzeichnungen möglich.", null));
            }
            if (erases && await db.MeetingPersons.AnyAsync(p => p.MemberId == member.Id, ct))
                removed.Add("Name und Funktion in den Anwesenheitslisten abgeschlossener Protokolle und bei Befangenheit");
            if (erases && await Tasks.TaskPersonalData.InvolvedAsync(db, member.Id, ct))
            {
                removed.Add("Bezug zu dir und dein voller Name bei Aufgaben des Vereins, E-Mails dazu");
                stays.Add(new("Aufgaben des Vereins ohne Bezug zu dir", "Nachweis, wie Beschlüsse umgesetzt wurden (Art. 6 Abs. 1 lit. f DSGVO).", null));
            }
            claimIds = await db.FeeClaims.Where(c => c.MemberId == member.Id).Select(c => c.Id).ToListAsync(ct);
            applicationIds.AddRange(await db.MembershipApplications.Where(a => a.MemberId == member.Id).Select(a => a.Id).ToListAsync(ct));
            if (await db.Resolutions.AnyAsync(x => x.MemberIds.Contains(member.Id) || x.ConflictedMemberIds.Contains(member.Id), ct)
                || await db.Meetings.AnyAsync(x => x.PresentMemberIds.Contains(member.Id), ct) || await db.Motions.AnyAsync(x => x.MemberId == member.Id, ct))
                stays.Add(new("Beschlüsse, Protokolle und Anträge an Sitzungen", "Nachweis der Vereinsgebarung (Art. 6 Abs. 1 lit. f, Art. 17 Abs. 3 lit. e DSGVO).", null));
            stays.Add(new("Frühere Werte im Änderungsprotokoll", "Das Protokoll ist unveränderbar, damit Änderungen an Mitglieds- und Finanzdaten nachweisbar bleiben (Art. 5 Abs. 2, Art. 17 Abs. 3 lit. e DSGVO).", null));
            if (await Offices.OfficePersonalData.LivesAtServiceAddressAsync(db, member, ct)) manual.Add("Die Zustellanschrift des Vereins scheint die Adresse dieser Person zu sein: bitte prüfen und ändern (Funktionen & Meldungen).");
            if (await db.AccountLinks.Where(l => l.MemberId == member.Id).Select(l => l.Username).FirstOrDefaultAsync(ct) is { } login)
                manual.Add($"Login „{login}“ im Anmeldedienst löschen: Dort gibt es das Konto mit Name und E-Mail-Adresse noch. Es bleibt nach der Löschung hier ein offener Punkt unter „Zugänge & DSGVO“, bis jemand das bestätigt.");
        }
        var years = club.Value.FinancialRetentionYears;
        var dates = await db.BankTransactions.Where(t => (t.MatchedClaimId != null && claimIds.Contains(t.MatchedClaimId.Value))
                || (t.MatchedApplicationId != null && applicationIds.Contains(t.MatchedApplicationId.Value))).Select(t => t.BookingDate)
            .Concat(db.CashEntries.Where(e => (e.FeeClaimId != null && claimIds.Contains(e.FeeClaimId.Value))
                || (e.ApplicationId != null && applicationIds.Contains(e.ApplicationId.Value))).Select(e => e.Date)).ToListAsync(ct);
        // Older bookings lose the personal data with the next run of the retention job.
        if (dates.Count > 0 && RetentionRules.FinancialDueOn(dates.Max(), years) > ClubTime.Today(clock))
            stays.Insert(0, new("Buchungen und Zahlungen mit Name, IBAN und Verwendungszweck",
                $"Gesetzliche Aufbewahrungspflicht von {Math.Max(RetentionRules.MinFinancialYears, years)} Jahren (§ 132 BAO, Art. 17 Abs. 3 lit. b DSGVO).",
                RetentionRules.FinancialDueOn(dates.Max(), years).AddDays(-1)));
        if (found.GuardianOf.Count > 0)
            stays.Add(new("Angaben als erziehungsberechtigte Person", "Sie gehören zum Antrag der minderjährigen Person und werden mit diesem gelöscht.", null));
        if (found.HouseholdEntries.Count > 0)
            stays.Add(new("Angaben als Person im Haushalt", "Sie gehören zum Antrag der Familie und werden mit diesem gelöscht.", null));
        if ((await PersonalData.AuditReportsAsync(db, member is null ? [r.Name] : [r.Name, member.FullName], ct)).Count > 0)
            stays.Add(new("Name in Prüfberichten der Rechnungsprüfung", "Der Name der prüfenden Person ist Teil des Berichts (§ 21 VerG).", null));
        var senders = new[] { r.Email, member?.Email }.Where(x => !string.IsNullOrEmpty(x)).Select(x => x!.ToLowerInvariant()).ToList();
        if (await db.LoginRemovals.Where(x => x.Username != null && senders.Contains(x.Username.ToLower())).Select(x => x.Username).FirstOrDefaultAsync(ct) is { } kept)
            manual.Add($"Login „{kept}“ ist im Anmeldedienst noch zu löschen und danach unter „Zugänge & DSGVO“ zu bestätigen.");
        // Not deleted by this function and only known by the address: the person deciding gives the reason or removes it by hand.
        if (member is null && senders.Count > 0 && found.Others.Count == 0 && !await db.Members.AnyAsync(m => senders.Contains(m.Email.ToLower()), ct))
        {
            if (!erasesAuditor && await db.AccountLinks.AnyAsync(l => l.MemberId == null && senders.Contains(l.Email.ToLower()), ct))
                stays.Add(new("Anfrage zur Verknüpfung eines Zugangs", $"{ProcessingTemplates.Todo}: Grund]", null));
            if (await db.SentMails.AnyAsync(m => senders.Contains(m.To.ToLower()) && (m.RelatedId == null || !applicationIds.Contains(m.RelatedId.Value)), ct))
                stays.Add(new("Zeitpunkt, Adresse und Betreff weiterer E-Mails an dich", $"{ProcessingTemplates.Todo}: Grund]", null));
        }
        if (await db.Receipts.AnyAsync(x => x.Sender != null && senders.Contains(x.Sender.ToLower()), ct))
            stays.Add(new("Eingesandte Belege", "Belege sind mindestens sieben Jahre aufzubewahren (§ 132 BAO).", null));
        stays.Add(new("Diese Anfrage samt Antwort", "Nachweis, dass die Anfrage beantwortet wurde (Art. 5 Abs. 2, Art. 17 Abs. 3 lit. e DSGVO). "
            + $"Löschung {settings.RequestRetentionMonths} Monate nach der Antwort.", null));
        return new(erasable, auditor, apps, removed, stays, manual, found.Others, AnswerText(r, removed, stays), takeover, await UnclearAsync(r, member, found, ct));
    }

    private string AnswerText(DataSubjectRequest r, List<string> removed, List<StaysDto> stays) =>
        $"Hallo {r.Name},\n\ndeine Anfrage auf Löschung vom {ClubTime.Text(r.ReceivedOn)} haben wir bearbeitet.\n\n"
        + (removed.Count == 0 ? "Wir haben keine Daten gefunden, die wir löschen können.\n\n" : "Gelöscht oder anonymisiert:\n" + string.Concat(removed.Select(x => $"- {x}\n")) + "\n")
        + "Folgende Daten müssen oder dürfen wir weiter aufbewahren:\n"
        + string.Concat(stays.Select(s => $"- {s.What}{(s.Until is { } u ? $" (bis {ClubTime.Text(u)})" : "")}: {s.Reason}\n"))
        + $"\nBist du damit nicht einverstanden, kannst du dich bei der Österreichischen Datenschutzbehörde beschweren (dsb.gv.at) oder einen gerichtlichen Rechtsbehelf einlegen.\n\n{club.Value.Name}";

    private Task<PersonalData.Found> FindAsync(DataSubjectRequest r, Member? m, CancellationToken ct) =>
        PersonalData.FindAsync(db, [r.Email, m?.Email], m is null ? [r.Name] : [r.Name, m.FullName], ct, m?.Id, club.Value.Takeover);

    /// <summary>Records that may be about the person; the app cannot tell, somebody has to look at them.</summary>
    private async Task<List<string>> UnclearAsync(DataSubjectRequest r, Member? m, PersonalData.Found found, CancellationToken ct) =>
        [.. found.Staged.Unclear, .. await Tasks.TaskPersonalData.MentionsAsync(db, [r.Name, m?.FullName ?? ""], ct)];

    private static void RequireErasure(DataSubjectRequest r)
    {
        if (r.Kind != RequestKind.Erasure) throw new DomainException("Löschen ist nur bei einer Anfrage auf Löschung möglich.");
        if (r.ErasedAt is not null) throw new DomainException("Die Daten wurden schon gelöscht.");
    }

    private async Task<(DataSubjectRequest Request, Member? Member)> LoadAsync(Guid id, CancellationToken ct)
    {
        var r = await db.DataSubjectRequests.FindAsync([id], ct) ?? throw new DomainException("Anfrage nicht gefunden.");
        if (r.AnsweredOn is not null) throw new DomainException("Die Anfrage ist schon beantwortet.");
        if (r.IdentityCheckedOn is null) throw new DomainException("Bitte prüfe zuerst die Identität der Person.");
        return (r, r.MemberId is { } m ? await db.Members.FindAsync([m], ct) : null);
    }
}
