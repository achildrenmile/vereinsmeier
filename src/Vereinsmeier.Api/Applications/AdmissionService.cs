using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public sealed record AcceptancePreviewInput(MemberType MemberType, DateOnly? ExemptionProofUntil, decimal? CourseFee);

public sealed record AcceptancePreview(int FeeYear, decimal MembershipFee, decimal CourseFee, decimal Total, DateOnly DueOn, string Reference,
    string Subject, string Body, bool Free);

public sealed record AcceptInput(MemberType MemberType, DateOnly? ExemptionProofUntil, decimal? CourseFee, string? CourseFeeReason, string? Subject, string? Body);

public sealed record RejectInput(string? InternalNote, string? Subject, string? Body);

public sealed record CloseInput(string? InternalNote);

public sealed record ConfirmPaymentInput(Guid? TransactionId, PaymentKind? Kind, DateOnly? PaidOn, decimal MembershipFee, decimal CourseFee, Guid? AccountId, string? Note);

/// <summary>
/// Decision, payment and admission of an application (UC-M-02, M-02a, M-08, M-09). Every step is one transaction
/// under the admission lock, so reference and member numbers are unique and nobody decides or pays twice.
/// </summary>
public sealed class AdmissionService(VereinsDb db, IOptions<ClubOptions> options, TimeProvider clock, ICurrentActor actor, CashService cash,
    PaymentSuggestions suggestions, AdmissionMails mails, IEnumerable<IAdmissionFollowUp> followUps)
{
    private const int MaxNote = 2000;

    private ClubOptions Club => options.Value;
    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    public async Task<AcceptancePreview> PreviewAcceptanceAsync(Guid id, AcceptancePreviewInput input, CancellationToken ct = default)
    {
        var a = await LoadForDecisionAsync(id, ct);
        var terms = AdmissionRules.Terms(a, input.ExemptionProofUntil, input.CourseFee, null, Today, Club, reasonRequired: false, input.MemberType);
        // Reads only: the number is taken by the acceptance.
        var last = await db.ApplicationReferenceCounters.Where(c => c.Year == terms.FeeYear).Select(c => c.LastNumber).SingleOrDefaultAsync(ct);
        var reference = AdmissionRules.Reference(Club, terms.FeeYear, last + 1);
        var text = mails.AcceptancePreview(a, terms, reference);
        return new(terms.FeeYear, terms.MembershipFee, terms.CourseFee, terms.Total, terms.DueOn, reference, text.Subject, text.Body, terms.Free);
    }

    /// <param name="deciderEmail">Address from the login of the deciding person.</param>
    public Task AcceptAsync(Guid id, AcceptInput input, string? deciderEmail, CancellationToken ct = default) => InTransactionAsync(async () =>
    {
        var a = await LoadForDecisionAsync(id, ct);
        var terms = AdmissionRules.Terms(a, input.ExemptionProofUntil, input.CourseFee, input.CourseFeeReason, Today, Club, reasonRequired: true, input.MemberType);
        var text = MailText.Validated(input.Subject, input.Body);
        var reference = await TakeReferenceAsync(terms.FeeYear, ct);
        // The text was written with the reference of the preview; another acceptance may have taken it in the meantime.
        if (terms.Total > 0 && !FeeRules.Normalize(text.Body).Contains(FeeRules.Normalize(reference)))
            throw new DomainException($"Im Text fehlt der richtige Verwendungszweck {reference}. Bitte die Vorschau neu laden oder den Text korrigieren.");

        Decide(a, ApplicationStatus.Accepted, deciderEmail);
        a.MemberType = input.MemberType;
        a.ExemptionProofUntil = terms.ExemptionProofUntil;
        a.Reference = reference;
        a.FeeYear = terms.FeeYear;
        a.MembershipFee = terms.MembershipFee;
        a.CourseFee = terms.CourseFee;
        a.CourseFeeReason = terms.CourseFeeReason;
        if (terms.Total > 0) a.PaymentMailSentAt = clock.GetUtcNow();
        await mails.AcceptedAsync(a, text, ct);
        if (terms.Free) await CompleteAsync(a, await AdmitAsync(a, ct), ct);
        await mails.DecisionAsync(a, ct);
    }, ct);

    public async Task<MailText> PreviewRejectionAsync(Guid id, CancellationToken ct = default) =>
        mails.RejectionPreview(await LoadForDecisionAsync(id, ct));

    public Task RejectAsync(Guid id, RejectInput input, string? deciderEmail, CancellationToken ct = default) => InTransactionAsync(async () =>
    {
        var a = await LoadForDecisionAsync(id, ct);
        var note = input.InternalNote?.Trim() ?? "";
        if (note == "") throw new DomainException("Eine Ablehnung braucht eine interne Notiz.");
        if (note.Length > MaxNote) throw new DomainException($"Die interne Notiz ist zu lang (max. {MaxNote} Zeichen).");
        var text = MailText.Validated(input.Subject, input.Body);
        Decide(a, ApplicationStatus.Rejected, deciderEmail);
        a.InternalNote = note;
        await mails.RejectedAsync(a, text, ct);
        await mails.DecisionAsync(a, ct);
    }, ct);

    /// <summary>
    /// Closes an accepted application by hand, with the same result as the lapse after the payment period. The reason is
    /// kept in <see cref="MembershipApplication.InternalNote"/>.
    /// </summary>
    public Task CloseAsync(Guid id, string? internalNote, CancellationToken ct = default) => InTransactionAsync(async () =>
    {
        var a = await LoadAsync(id, ct);
        if (a.Status != ApplicationStatus.Accepted) throw new DomainException("Nur ein angenommener Antrag ohne Zahlung kann geschlossen werden.");
        if (a.MembershipFeePaidOn is not null || a.CourseFeePaidOn is not null
            || await db.BankTransactions.AnyAsync(t => t.MatchedApplicationId == id, ct) || await db.CashEntries.AnyAsync(e => e.ApplicationId == id, ct))
            throw new DomainException("Zu diesem Antrag ist bereits eine Zahlung erfasst; er kann nicht mehr geschlossen werden.");
        var note = internalNote?.Trim() ?? "";
        if (note == "") throw new DomainException("Bitte in der internen Notiz begründen, warum der Antrag geschlossen wird.");
        if (note.Length > MaxNote) throw new DomainException($"Die interne Notiz ist zu lang (max. {MaxNote} Zeichen).");
        AddNote(a, $"Antrag geschlossen. {note}");
        a.Status = ApplicationStatus.Lapsed;
        a.ClosedAt = clock.GetUtcNow();
        await mails.ClosedAsync(a, actor.Name, ct);
    }, ct);

    public async Task<List<PaymentSuggestion>> SuggestPaymentsAsync(Guid id, CancellationToken ct = default) =>
        await suggestions.ForAsync(await LoadAsync(id, ct), ct);

    /// <summary>
    /// A person confirms a payment and how it is split. The note for a deviating amount is kept in
    /// <see cref="MembershipApplication.InternalNote"/>: only the Präsidium sees it, the audit log shows that it
    /// changed but not its text, and it is deleted with the application.
    /// </summary>
    public Task ConfirmPaymentAsync(Guid id, ConfirmPaymentInput input, CancellationToken ct = default) => InTransactionAsync(async () =>
    {
        var a = await LoadAsync(id, ct);
        if (a.Status is not (ApplicationStatus.Accepted or ApplicationStatus.Completed))
            throw new DomainException("Nur bei angenommenen Anträgen kann eine Zahlung bestätigt werden.");
        var kind = input.Kind ?? throw new DomainException("Bitte angeben, ob bar oder per Bank bezahlt wurde.");
        var paidOn = input.PaidOn ?? throw new DomainException("Das Zahlungsdatum fehlt.");
        if (paidOn > Today) throw new DomainException("Das Zahlungsdatum darf nicht in der Zukunft liegen.");
        CheckAmount(input.MembershipFee);
        CheckAmount(input.CourseFee);
        if (input.MembershipFee + input.CourseFee == 0) throw new DomainException("Bitte einen Betrag angeben.");
        if (kind == PaymentKind.Cash && input.TransactionId is not null) throw new DomainException("Eine Barzahlung hat keine Bankbuchung.");
        if (kind == PaymentKind.Bank && input.AccountId is not null)
            throw new DomainException("Bankzahlungen werden über den Kontoauszug ins Kassabuch gebucht; kein Konto angeben.");
        var note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim();
        if (note?.Length > MaxNote) throw new DomainException($"Die Notiz ist zu lang (max. {MaxNote} Zeichen).");

        var state = (await suggestions.StatesAsync([a], ct))[a.Id];
        var admits = a.Status == ApplicationStatus.Accepted;
        if (admits && input.MembershipFee == 0)
            throw new DomainException("Zuerst muss der Mitgliedsbeitrag bestätigt werden; die Kursgebühr kann danach folgen.");
        if (!admits && input.MembershipFee > 0)
        {
            if (input.TransactionId is null || state.UnlinkedMembership is not { } recorded)
                throw new DomainException(a.MembershipFee > 0 ? "Der Mitgliedsbeitrag ist bereits bezahlt." : "Für diesen Antrag ist kein Mitgliedsbeitrag offen.");
            if (recorded.Amount != input.MembershipFee)
                throw new DomainException($"Der Mitgliedsbeitrag wurde mit {AdmissionMails.Euro(recorded.Amount)} bestätigt; die Aufteilung passt nicht dazu.");
        }
        var paysCourse = input.CourseFee > 0 && state.OpenCourse > 0;
        if (input.CourseFee > 0 && !paysCourse && (input.TransactionId is null || state.UnlinkedCourse == 0))
            throw new DomainException(a.CoursePaid ? "Die Kursgebühr ist bereits bezahlt." : "Zu diesem Antrag ist keine Kursgebühr offen.");
        if (note is null && ((admits && input.MembershipFee != a.MembershipFee) || (input.CourseFee > 0 && input.CourseFee != a.CourseFee)))
            throw new DomainException("Der Betrag weicht vom vorgeschriebenen ab. Bitte in der Notiz begründen.");

        BankTransaction? credit = null;
        if (input.TransactionId is { } transactionId)
        {
            credit = await db.BankTransactions.LockAsync(transactionId, ct) ?? throw new DomainException("Bankbuchung nicht gefunden.");
            if (credit.IsAssigned()) throw new DomainException("Die Bankbuchung ist bereits zugeordnet.");
            if (credit.Amount <= 0) throw new DomainException("Nur Gutschriften können zugeordnet werden.");
            if (credit.Amount != input.MembershipFee + input.CourseFee)
                throw new DomainException($"Die Aufteilung muss genau den Betrag der Bankbuchung ergeben ({AdmissionMails.Euro(credit.Amount)}).");
        }

        if (note is not null)
            AddNote(a, $"Zahlung bestätigt: Mitgliedsbeitrag {AdmissionMails.Euro(input.MembershipFee)}, Kursgebühr {AdmissionMails.Euro(input.CourseFee)}. {note}");
        if (admits) a.MembershipFeePaidOn = paidOn;
        if (paysCourse) a.CourseFeePaidOn = paidOn;

        FeeClaim? claim = null;
        IReadOnlyList<Member> members = [];
        if (admits)
        {
            members = await AdmitAsync(a, ct);
            db.FeeClaims.Add(claim = PaidClaim(a, members[0], input.MembershipFee));
        }
        else if (input.MembershipFee > 0)
        {
            claim = await db.FeeClaims.SingleAsync(c => c.Id == state.UnlinkedMembership!.ClaimId, ct);
        }

        Guid? cashLine = null;
        if (credit is not null)
        {
            credit.MatchedApplicationId = a.Id;
            await SplitBankLineAsync(credit, claim, input.MembershipFee, a, input.CourseFee, ct);
            if (!admits && claim is not null) state.UnlinkedMembership!.BankTransactionId = credit.Id;
        }
        else if (kind == PaymentKind.Cash)
        {
            cashLine = await BookCashAsync(a, claim, input, paidOn, ct);
        }
        // An imported bank line speaks for itself; other payments of the membership fee are recorded like in the fee list.
        if (admits && credit is null)
            db.FeePayments.Add(new FeePayment
            {
                ClaimId = claim!.Id, Kind = kind, PaymentDate = paidOn, Amount = input.MembershipFee, Note = $"Antrag {a.Reference}",
                RecordedAt = clock.GetUtcNow(), RecordedBy = actor.Name, CashEntryId = cashLine,
            });
        if (admits) await CompleteAsync(a, members, ct);
    }, ct);

    private void AddNote(MembershipApplication a, string text)
    {
        var line = $"[{Today:dd.MM.yyyy}, {actor.Name}] {text}";
        a.InternalNote = string.IsNullOrWhiteSpace(a.InternalNote) ? line : $"{a.InternalNote}\n{line}";
    }

    private void Decide(MembershipApplication a, ApplicationStatus status, string? deciderEmail)
    {
        a.Status = status;
        a.DecidedAt = clock.GetUtcNow();
        if (status == ApplicationStatus.Rejected) a.ClosedAt = a.DecidedAt;
        a.DecidedBy = actor.Name;
        a.DecidedByEmail = string.IsNullOrWhiteSpace(deciderEmail) ? null : deciderEmail.Trim();
        a.FrameworkResolution = string.IsNullOrWhiteSpace(Club.Application.FrameworkResolution) ? null : Club.Application.FrameworkResolution.Trim();
    }

    /// <summary>Creates the member records: the applicant and one per household person (UC-M-08). Entry date is today, never backdated.</summary>
    private async Task<IReadOnlyList<Member>> AdmitAsync(MembershipApplication a, CancellationToken ct)
    {
        var number = await MemberNumbers.NextAsync(db, ct);
        var appliedOn = LocalDate(a.SubmittedAt);
        Member New(string firstName, string lastName, string? email, string? phone, string? callSign, DateOnly birthDate) => new()
        {
            Number = number++, FirstName = firstName, LastName = lastName, Email = email ?? "", Phone = phone, CallSign = callSign, BirthDate = birthDate,
            Street = a.Street, PostalCode = a.PostalCode, City = a.City, Type = a.MemberType, Status = MemberStatus.Active,
            FeeCategory = a.FeeCategory, AppliedOn = appliedOn, EntryDate = Today,
        };

        var applicant = New(a.FirstName, a.LastName, a.Email, a.Phone, a.CallSign, a.BirthDate);
        applicant.ExemptionProofUntil = a.ExemptionProofUntil;
        applicant.PrivacyConsentAt = a.Declarations.Where(d => d.Kind == DeclarationKind.Privacy).Select(d => (DateTimeOffset?)d.GivenAt).FirstOrDefault();
        var members = new List<Member> { applicant };
        foreach (var p in a.Household.OrderBy(p => p.BirthDate).ThenBy(p => p.FirstName, StringComparer.Ordinal))
        {
            var m = New(p.FirstName, p.LastName, p.Email, p.Phone, p.CallSign, p.BirthDate);
            m.HouseholdHeadId = applicant.Id;
            p.MemberId = m.Id;
            members.Add(m);
        }
        db.Members.AddRange(members);
        foreach (var d in a.Declarations.ToList())
        {
            d.MemberId = applicant.Id;
            d.ApplicationId = null;
        }
        a.MemberId = applicant.Id;
        a.Status = ApplicationStatus.Completed;
        return members;
    }

    private async Task CompleteAsync(MembershipApplication a, IReadOnlyList<Member> members, CancellationToken ct)
    {
        await mails.WelcomeAsync(a, members, ct);
        foreach (var f in followUps) await f.AdmittedAsync(a, members, ct);
    }

    /// <summary>
    /// The paid claim keeps the fee run of this year from charging again. A smaller amount was accepted as full payment by
    /// the confirming person, so nothing stays outstanding; the prescribed fee remains visible on the application.
    /// </summary>
    private FeeClaim PaidClaim(MembershipApplication a, Member applicant, decimal paid)
    {
        var year = a.FeeYear!.Value;
        var category = a.FeeCategory;
        try { category = FeeRules.EffectiveCategory(a.FeeCategory, a.BirthDate, a.ExemptionProofUntil, LocalDate(a.DecidedAt!.Value), Club).Key; }
        catch (InvalidOperationException) { } // the category was changed in the settings after the acceptance
        return new FeeClaim
        {
            MemberId = applicant.Id, Year = year, Category = category, Amount = Math.Min(a.MembershipFee, paid), PaidAmount = paid, Status = ClaimStatus.Paid,
            DueDate = AdmissionRules.DueOn(LocalDate(a.PaymentMailSentAt ?? a.DecidedAt!.Value), Club),
            Reference = FeeRules.Reference(Club, year, applicant.Number!.Value),
        };
    }

    /// <summary>The line from the import takes the first part, a second line the rest, so the sum stays the bank amount.</summary>
    private async Task SplitBankLineAsync(BankTransaction credit, FeeClaim? claim, decimal membershipFee, MembershipApplication a, decimal courseFee, CancellationToken ct)
    {
        var lines = await db.CashEntries.Where(e => e.BankTransactionId == credit.Id).ToListAsync(ct);
        if (lines.Count == 0) return; // no main bank account, or the year was closed at the time of the import
        if (lines.Count > 1) throw new DomainException("Die Bankbuchung ist im Kassabuch bereits aufgeteilt.");
        var line = lines[0];
        if (await db.FiscalYears.AnyAsync(f => f.Year == line.Date.Year, ct))
            throw new DomainException($"Das Jahr {line.Date.Year} ist abgeschlossen und kann nicht mehr geändert werden.");

        if (membershipFee > 0)
        {
            line.Amount = membershipFee;
            line.Category = CashCategories.Fees;
            line.FeeClaimId = claim!.Id;
            if (courseFee == 0) return;
            line = new CashEntry
            {
                AccountId = line.AccountId, Date = line.Date, Counterparty = line.Counterparty, Text = line.Text, ReceiptId = line.ReceiptId,
                BankTransactionId = credit.Id, Status = EntryStatus.Approved, CreatedBy = actor.Name, ApprovedBy = actor.Name,
            };
            db.CashEntries.Add(line);
        }
        line.Amount = courseFee;
        line.Category = CashCategories.Courses;
        line.ApplicationId = a.Id;
    }

    /// <returns>The line of the membership fee, if there is one.</returns>
    private async Task<Guid?> BookCashAsync(MembershipApplication a, FeeClaim? claim, ConfirmPaymentInput input, DateOnly paidOn, CancellationToken ct)
    {
        var account = await PaymentService.CashAccountAsync(db, input.AccountId, ct);
        Guid? membershipLine = null;
        if (input.MembershipFee > 0)
        {
            var line = await cash.AddAsync(new(account.Id, paidOn, input.MembershipFee, CashCategories.Fees, a.FullName,
                $"Mitgliedsbeitrag {a.FeeYear} {a.Reference} (bar)", null), ct);
            line.FeeClaimId = claim!.Id;
            membershipLine = line.Id;
        }
        if (input.CourseFee > 0)
        {
            var line = await cash.AddAsync(new(account.Id, paidOn, input.CourseFee, CashCategories.Courses, a.FullName,
                $"Kursgebühr {a.CourseName} {a.Reference} (bar)", null), ct);
            line.ApplicationId = a.Id;
        }
        return membershipLine;
    }

    private static void CheckAmount(decimal amount)
    {
        if (amount < 0) throw new DomainException("Beträge dürfen nicht negativ sein.");
        if (amount > AdmissionRules.MaxAmount) throw new DomainException("Der Betrag ist zu hoch.");
        if (decimal.Round(amount, 2) != amount) throw new DomainException("Betrag hat mehr als zwei Nachkommastellen.");
    }

    private DateOnly LocalDate(DateTimeOffset t) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, clock.LocalTimeZone).DateTime);

    /// <summary>Under the admission lock; a failed acceptance rolls the counter back.</summary>
    private async Task<string> TakeReferenceAsync(int year, CancellationToken ct)
    {
        var counter = await db.ApplicationReferenceCounters.SingleOrDefaultAsync(c => c.Year == year, ct);
        if (counter is null) db.ApplicationReferenceCounters.Add(counter = new ApplicationReferenceCounter { Year = year });
        counter.LastNumber++;
        return AdmissionRules.Reference(Club, year, counter.LastNumber);
    }

    private async Task<MembershipApplication> LoadAsync(Guid id, CancellationToken ct) =>
        await db.MembershipApplications.Include(a => a.Household).Include(a => a.Declarations).AsSplitQuery().SingleOrDefaultAsync(a => a.Id == id, ct)
        ?? throw new DomainException("Antrag nicht gefunden.");

    private async Task<MembershipApplication> LoadForDecisionAsync(Guid id, CancellationToken ct)
    {
        var a = await LoadAsync(id, ct);
        return a.Status switch
        {
            ApplicationStatus.Applied => a,
            ApplicationStatus.Unconfirmed => throw new DomainException("Der Antrag ist noch nicht bestätigt und kann noch nicht entschieden werden."),
            _ => throw new DomainException("Über diesen Antrag wurde bereits entschieden."),
        };
    }

    private async Task InTransactionAsync(Func<Task> work, CancellationToken ct)
    {
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await MemberNumbers.LockAsync(db, ct);
            await work();
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new DomainException("Der Antrag wurde inzwischen von jemand anderem geändert. Bitte neu laden.");
        }
    }
}
