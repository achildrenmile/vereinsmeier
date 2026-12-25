using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Api.Members;

/// <summary>UC-M-07: when personal data and the personal parts of financial records may be anonymised.</summary>
public static class RetentionRules
{
    /// <summary>BAO § 132 requires seven years; a configured shorter period is ignored.</summary>
    public const int MinFinancialYears = 7;

    /// <summary>
    /// Date from which the personal data of a former member or rejected applicant is anonymised:
    /// the exit (or rejection) date plus the retention months. Null while the person is an applicant or member.
    /// AddMonths clamps to the month end (31 Aug + 6 months = 28/29 Feb).
    /// </summary>
    public static DateOnly? PersonalDataDueOn(MemberStatus status, DateOnly? exitDate, DateOnly? rejectedOn, int months)
    {
        DateOnly? from = status switch
        {
            MemberStatus.Left => exitDate,
            MemberStatus.Rejected => rejectedOn,
            _ => null,
        };
        return from?.AddMonths(Math.Max(0, months));
    }

    /// <summary>
    /// Financial records are kept for the configured years from the end of the calendar year they belong to
    /// (BAO § 132); the personal parts may be removed from 1 January of the year after.
    /// A booking of 15 Mar 2026 is kept until 31 Dec 2033 and anonymised from 1 Jan 2034.
    /// </summary>
    public static DateOnly FinancialDueOn(DateOnly recordDate, int years) =>
        new(recordDate.Year + Math.Max(MinFinancialYears, years) + 1, 1, 1);

    public static bool IsDue(DateOnly? dueOn, DateOnly today) => dueOn is { } d && today >= d;
}

/// <param name="MemberId">For <see cref="RetentionService.ActionAuditor"/> the id of the latest term.</param>
/// <param name="Login">User name of an account that still exists; it has to be deleted by hand at the login service.</param>
public sealed record RetentionCandidate(Guid MemberId, int? Number, string Name, string Status, DateOnly? ReferenceDate,
    DateOnly DueOn, string Action, bool Due, int Records, string? BlockedBy, string? Login = null);

public sealed record RetentionRunResult(int MembersAnonymised, int FinancialRecordsAnonymised, int Blocked, int AuditorsAnonymised = 0);

/// <summary>
/// Anonymises former members after the retention period. Personal data (name, contact, address, birth date, call sign)
/// is removed from the member record, the mail log and the account link; fee claims, bookings and amounts stay.
/// The personal parts of bank lines and cash entries (payer name, IBAN, remittance text) stay for the BAO period
/// and are removed afterwards. The online application of the member is deleted with its mails and proof file; its
/// payments live on in the cash book. Every anonymisation writes an audit entry that names the fields but not their old values.
/// </summary>
public sealed class RetentionService(VereinsDb db, TimeProvider clock, IOptions<ClubOptions> club, ILogger<RetentionService> log, IFileStore? files = null)
{
    public const string AnonymisedName = "Anonymisiert";
    public const string AnonymisedBookingText = "Mitgliedsbeitrag (anonymisiert)";
    public const string AnonymisedCourseText = "Kursgebühr (anonymisiert)";
    public const string ActionPersonal = "personal";
    public const string ActionFinancial = "financial";
    /// <summary>External auditor: name and address are removed some time after the last term (UC-K-05).</summary>
    public const string ActionAuditor = "auditor";

    private DateOnly Today => ClubTime.Today(clock);

    /// <summary>What the daily job would anonymise today, plus what becomes due within <paramref name="aheadDays"/>.</summary>
    public async Task<List<RetentionCandidate>> PreviewAsync(int aheadDays = 0, CancellationToken ct = default)
    {
        var today = Today;
        var horizon = today.AddDays(Math.Clamp(aheadDays, 0, 3650));
        var result = new List<RetentionCandidate>();

        foreach (var (m, reference, due) in await PersonalCandidatesAsync(horizon, ct))
            result.Add(new(m.Id, m.Number, m.FullName, m.Status.ToString(), reference, due, ActionPersonal, RetentionRules.IsDue(due, today),
                1, await BlockerAsync(m, ct), await db.AccountLinks.Where(l => l.MemberId == m.Id).Select(l => l.Username).FirstOrDefaultAsync(ct)));

        foreach (var group in (await FinancialRecordsAsync(horizon, ct)).GroupBy(r => r.Member))
        {
            var m = group.Key;
            var due = group.Min(r => r.DueOn);
            result.Add(new(m.Id, m.Number, m.FullName, m.Status.ToString(), m.ExitDate, due, ActionFinancial, RetentionRules.IsDue(due, today),
                group.Count(r => r.DueOn <= horizon), null));
        }
        foreach (var (terms, ended, due) in await ExternalAuditorsAsync(horizon, ct))
            result.Add(new(terms[0].Id, null, terms[0].Name ?? "", "External", ended, due, ActionAuditor, RetentionRules.IsDue(due, today), terms.Count, null));
        return result.OrderBy(r => r.DueOn).ThenBy(r => r.Number).ToList();
    }

    /// <summary>Daily job: anonymises everything that is due and not blocked.</summary>
    public async Task<RetentionRunResult> RunAsync(CancellationToken ct = default)
    {
        var today = Today;
        int members = 0, blocked = 0, records = 0;
        foreach (var (m, _, _) in await PersonalCandidatesAsync(today, ct))
        {
            if (await BlockerAsync(m, ct) is { } reason)
            {
                log.LogInformation("Retention: member {Id} not anonymised: {Reason}", m.Id, reason);
                blocked++;
                continue;
            }
            if (await AnonymiseMemberAsync(m, ct)) members++;
            else blocked++;
        }

        foreach (var r in await FinancialRecordsAsync(today, ct))
        {
            AuditRedaction.Mark(r.Entity);
            switch (r.Entity)
            {
                case BankTransaction t:
                    t.CounterpartyName = null;
                    t.CounterpartyIban = null;
                    t.RemittanceInfo = null;
                    break;
                case Cash.CashEntry e:
                    e.Counterparty = null;
                    e.Text = e.ApplicationId is null ? AnonymisedBookingText : AnonymisedCourseText;
                    break;
            }
            records++;
        }
        await db.SaveChangesAsync(ct);

        var auditors = 0;
        foreach (var (terms, _, _) in await ExternalAuditorsAsync(today, ct))
        {
            await AnonymiseAuditorAsync(terms, ct);
            auditors++;
        }
        return new(members, records, blocked, auditors);
    }

    /// <summary>External auditors by person, latest term first; due the retention months after the last day of the last term.</summary>
    private async Task<List<(List<AuditorTerm> Terms, DateOnly Ended, DateOnly DueOn)>> ExternalAuditorsAsync(DateOnly horizon, CancellationToken ct)
    {
        var terms = await db.AuditorTerms.Where(t => t.MemberId == null && t.AnonymisedAt == null).OrderByDescending(t => t.StartsOn).ToListAsync(ct);
        if (terms.Count == 0) return [];
        var assemblies = await new AuditorDirectory(db, clock).AssembliesAsync(ct);
        var result = new List<(List<AuditorTerm>, DateOnly, DateOnly)>();
        foreach (var person in terms.GroupBy(t => t.PersonKey))
        {
            var ended = person.Max(t => AuditorRules.LastDay(t, assemblies));
            var due = ended.AddMonths(Math.Max(0, club.Value.PersonalDataRetentionMonths));
            // The last day itself still belongs to the term.
            if (ended < Today && due <= horizon) result.Add((person.ToList(), ended, due));
        }
        return result;
    }

    /// <summary>Dates, fiscal years and the resolution stay. Names in stored audit reports stay as well: they are part of the report.</summary>
    private async Task AnonymiseAuditorAsync(List<AuditorTerm> terms, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await RemoveAuditorDataAsync(terms, ct);
        await tx.CommitAsync(CancellationToken.None);
    }

    private async Task RemoveAuditorDataAsync(List<AuditorTerm> terms, CancellationToken ct)
    {
        var address = terms[0].Email ?? "";
        var ids = terms.Select(t => t.Id).ToList();
        foreach (var t in terms)
        {
            AuditRedaction.Mark(t);
            t.Name = null;
            t.Email = null;
            t.EndNote = null;
            t.AnonymisedAt = clock.GetUtcNow();
        }
        await db.OutboxMails.Where(o => o.RelatedId != null && ids.Contains(o.RelatedId.Value)).ExecuteDeleteAsync(ct);
        // An account that asked for a link but never became a member's account has no other purpose.
        if (address != "" && !await db.Members.AnyAsync(m => m.AnonymisedAt == null && m.Email.ToLower() == address, ct)
            && !await db.AuditorTerms.AnyAsync(t => !ids.Contains(t.Id) && t.Email == address, ct))
            foreach (var link in await db.AccountLinks.Where(l => l.MemberId == null && l.Email.ToLower() == address).ToListAsync(ct))
            {
                LoginRemovalService.Keep(db, link, LoginRemovalReason.Auditor, clock.GetUtcNow());
                AuditRedaction.Mark(link);
                db.AccountLinks.Remove(link);
            }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Why the member cannot be anonymised on request now; null: nothing stands in the way.</summary>
    public async Task<string?> BlockedAsync(Member m, CancellationToken ct = default) =>
        m.Status is not (MemberStatus.Left or MemberStatus.Rejected) ? "Die Mitgliedschaft oder der Antrag ist noch aufrecht und muss zuerst beendet werden."
            : await BlockerAsync(m, ct);

    /// <summary>
    /// Anonymises a former member before the period ends, after a person confirmed an erasure request (UC-P-03).
    /// The caller holds the transaction and the locks of <see cref="LockAsync"/>, and deletes the returned files
    /// and drains <see cref="Archive.ArchiveFiles"/>.
    /// </summary>
    public async Task<List<string>> AnonymiseNowAsync(Guid memberId, CancellationToken ct = default)
    {
        var m = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (m.AnonymisedAt is not null) throw new DomainException("Das Mitglied ist schon anonymisiert.");
        if (await BlockedAsync(m, ct) is { } reason) throw new DomainException(reason);
        return await RemovePersonalDataAsync(m, ct);
    }

    /// <summary>For a caller that holds its own transaction: draws the archive scans of the person first, and says afterwards whether the transaction committed.</summary>
    public Task PrepareArchiveAsync(Guid memberId, CancellationToken ct = default) => Archive.ArchivePersonalData.PrepareAsync(db, files, club.Value.Archive, log, memberId, ct);
    public Task FinishArchiveAsync(bool committed) => Archive.ArchiveWork.FinishAsync(db, files, clock, log, committed);

    /// <summary>Why the terms of an external auditor cannot be anonymised on request now; null: nothing stands in the way.</summary>
    public async Task<string?> AuditorBlockedAsync(IReadOnlyCollection<AuditorTerm> terms, CancellationToken ct = default)
    {
        var assemblies = await new AuditorDirectory(db, clock).AssembliesAsync(ct);
        return terms.Any(t => AuditorRules.LastDay(t, assemblies) >= Today) ? "Laufende Funktionsperiode als Rechnungsprüfer/in" : null;
    }

    /// <summary>Anonymises an external auditor on request, as <see cref="AnonymiseNowAsync"/> does for a member. The caller holds the transaction.</summary>
    public async Task AnonymiseAuditorNowAsync(IReadOnlyCollection<Guid> termIds, CancellationToken ct = default)
    {
        var terms = await db.AuditorTerms.Where(t => termIds.Contains(t.Id) && t.MemberId == null && t.AnonymisedAt == null).OrderByDescending(t => t.StartsOn).ToListAsync(ct);
        if (terms.Count == 0) throw new DomainException("Funktionsperiode nicht gefunden.");
        if (await AuditorBlockedAsync(terms, ct) is { } reason) throw new DomainException(reason);
        await RemoveAuditorDataAsync(terms, ct);
    }

    /// <summary>
    /// Every lock the removal of a person's data needs, always in this order and before the first save, because a save takes the audit lock.
    /// </summary>
    public static async Task LockAsync(VereinsDb db, CancellationToken ct = default)
    {
        await TakeoverModel.LockAsync(db, ct);
        await Archive.ArchiveModel.LockAsync(db, ct);
        await Handover.HandoverService.LockAsync(db, ct);
        await CircularMails.CircularMailMapping.LockAsync(db, ct);
    }

    /// <summary>False: something came up since the candidates were read, e.g. a handover was started.</summary>
    private async Task<bool> AnonymiseMemberAsync(Member m, CancellationToken ct)
    {
        // Drawn before the transaction: nobody waits for the renderer while locks are held.
        await Archive.ArchivePersonalData.PrepareAsync(db, files, club.Value.Archive, log, m.Id, ct);
        List<string> proofs;
        var committed = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await LockAsync(db, ct);
            if (await BlockerAsync(m, ct) is not null) return false;
            proofs = await RemovePersonalDataAsync(m, ct);
            await tx.CommitAsync(CancellationToken.None);
            committed = true;
        }
        finally
        {
            await Archive.ArchiveWork.FinishAsync(db, files, clock, log, committed);
        }
        if (files is not null)
            foreach (var key in proofs) await files.DeleteAsync(key, ct);
        await Archive.ArchiveFiles.DrainAsync(db, files, clock, log, ct: ct);
        return true;
    }

    /// <summary>Saves within the transaction of the caller and returns the files to delete.</summary>
    private async Task<List<string>> RemovePersonalDataAsync(Member m, CancellationToken ct)
    {
        var (oldFirstName, oldLastName, oldEmail) = (m.FirstName, m.LastName, m.Email);
        var handoverIdentity = await Handover.HandoverPersonalData.IdentityAsync(db, m.Id, ct);
        var proofs = new List<string>();
        AuditRedaction.Mark(m);
        m.FirstName = AnonymisedName;
        m.LastName = "";
        m.Email = "";
        m.Phone = null;
        m.CallSign = null;
        m.BirthDate = null;
        m.Street = null;
        m.PostalCode = null;
        m.City = null;
        m.PraesidiumFunction = null;
        m.HouseholdHeadId = null;
        m.ExemptionProofUntil = null;
        m.InformationMailsOffAt = null;
        m.AnonymisedAt = clock.GetUtcNow();

        foreach (var link in await db.AccountLinks.Where(l => l.MemberId == m.Id).ToListAsync(ct))
        {
            // The account itself is not ours to delete: it stays an open point until a person confirms that it is gone.
            LoginRemovalService.Keep(db, link, LoginRemovalReason.Anonymised, clock.GetUtcNow());
            AuditRedaction.Mark(link);
            db.AccountLinks.Remove(link);
        }
        foreach (var a in await db.MembershipApplications.Include(a => a.Household).Include(a => a.Declarations).AsSplitQuery()
            .Where(a => a.MemberId == m.Id).ToListAsync(ct))
        {
            await db.SentMails.Where(s => s.RelatedId == a.Id).ExecuteDeleteAsync(ct);
            await db.OutboxMails.Where(o => o.RelatedId == a.Id).ExecuteDeleteAsync(ct);
            if (a.ProofStorageKey is not null) proofs.Add(a.ProofStorageKey);
            AuditRedaction.Mark(a);
            db.MembershipApplications.Remove(a);
        }
        // Household members outlive the applicant's record and the other way round: only this person's entry goes.
        db.ApplicationPersons.RemoveRange(await db.ApplicationPersons.Where(p => p.MemberId == m.Id).ToListAsync(ct));
        foreach (var d in await db.Declarations.Where(d => d.MemberId == m.Id).ToListAsync(ct))
        {
            AuditRedaction.Mark(d);
            db.Declarations.Remove(d);
        }
        foreach (var i in await db.OnboardingItems.Where(i => i.MemberId == m.Id).ToListAsync(ct))
        {
            AuditRedaction.Mark(i);
            db.OnboardingItems.Remove(i);
        }
        foreach (var c in await db.MemberFeeChanges.Where(c => c.MemberId == m.Id).ToListAsync(ct))
        {
            AuditRedaction.Mark(c);
            db.MemberFeeChanges.Remove(c);
        }
        foreach (var c in await db.MemberCorrections.Where(c => c.MemberId == m.Id).ToListAsync(ct))
        {
            AuditRedaction.Mark(c);
            db.MemberCorrections.Remove(c);
        }
        foreach (var i in await db.InventoryItems.Where(i => i.ResponsibleMemberId == m.Id).ToListAsync(ct)) i.ResponsibleMemberId = null;
        foreach (var w in await db.ClaimWriteOffs.Where(w => db.FeeClaims.Any(c => c.Id == w.ClaimId && c.MemberId == m.Id)).ToListAsync(ct))
        {
            AuditRedaction.Mark(w);
            w.Reason = "";
        }
        foreach (var p in await db.DunningPauses.Where(p => p.MemberId == m.Id).ToListAsync(ct))
        {
            AuditRedaction.Mark(p);
            db.DunningPauses.Remove(p);
        }
        await MembershipEndings.AnonymiseAsync(db, m.Id, $"{oldFirstName} {oldLastName}".Trim(), ct);
        await MinutesPeople.AnonymiseAsync(db, m.Id, ct);
        await PersonalData.AnonymiseAsync(db, m.Id, oldEmail, await db.Members.AnyAsync(o => o.Id != m.Id && o.Email.ToLower() == oldEmail.ToLower(), ct), ct);
        foreach (var t in await db.AuditorTerms.Where(t => t.MemberId == m.Id && t.EndNote != null).ToListAsync(ct))
        {
            AuditRedaction.Mark(t);
            t.EndNote = null;
        }
        await Offices.OfficePersonalData.AnonymiseAsync(db, m.Id, ct);
        await Tasks.TaskPersonalData.AnonymiseAsync(db, m.Id, oldFirstName, oldLastName, oldEmail, ct);
        await Handover.HandoverPersonalData.AnonymiseAsync(db, m.Id, handoverIdentity, ct);
        await AnonymiseMailsAsync(m.Id, oldFirstName, oldLastName, oldEmail, ct);
        await TakeoverPersonalData.AnonymiseAsync(db, m.Id, ct);
        // Last: it saves on its own (the stored scans are cut), and the steps above look for the links that are removed here.
        await Archive.ArchivePersonalData.AnonymiseAsync(db, files, clock, club.Value.Archive, m.Id, ct);
        await db.SaveChangesAsync(ct);
        return proofs;
    }

    /// <summary>
    /// Mails in the outbox carry names in text and attachments: those about the person or to the person are deleted.
    /// The mail log (sent_mails) stays as metadata without address and name.
    /// </summary>
    private async Task AnonymiseMailsAsync(Guid memberId, string firstName, string lastName, string email, CancellationToken ct)
    {
        var records = await db.FeeClaims.Where(c => c.MemberId == memberId).Select(c => c.Id)
            .Concat(db.Loans.Where(l => l.MemberId == memberId).Select(l => l.Id)).ToListAsync(ct);
        var related = new List<Guid>(records) { memberId };
        related.AddRange(await db.Declarations.Where(d => d.MemberId == memberId).Select(d => d.Id)
            .Concat(db.AccountLinks.Where(l => l.MemberId == memberId).Select(l => l.Id))
            .Concat(db.AuditorTerms.Where(t => t.MemberId == memberId).Select(t => t.Id)).ToListAsync(ct));
        related.AddRange(await Offices.OfficePersonalData.IdsAsync(db, memberId, ct));
        related.AddRange(await db.HandoverChecklists.Where(c => c.MemberId == memberId).Select(c => c.Id).ToListAsync(ct));
        await db.OutboxMails.Where(o => o.RelatedId != null && related.Contains(o.RelatedId.Value)).ExecuteDeleteAsync(ct);
        // The mails about a family application name every person of the household.
        await db.OutboxMails.Where(o => o.Status != OutboxStatus.Queued
            && db.ApplicationPersons.Any(p => p.MemberId == memberId && p.ApplicationId == o.RelatedId)).ExecuteDeleteAsync(ct);

        var address = email.ToLowerInvariant();
        // A household may share one address: then only the mails about this person lose the recipient.
        var shared = email == "" || await db.Members.AnyAsync(o => o.Id != memberId && o.Email.ToLower() == address, ct);
        // Somebody who applies again gets new mails at the old address.
        if (!shared && !await db.MembershipApplications.AnyAsync(a => a.MemberId != memberId && (a.Email.ToLower() == address || a.GuardianEmail!.ToLower() == address), ct))
            await db.OutboxMails.Where(o => o.To.ToLower() == address).ExecuteDeleteAsync(ct);

        var fullName = $"{firstName} {lastName}".Trim();
        var needle = fullName.ToLowerInvariant();
        var log = await db.SentMails.Where(s => (s.RelatedId != null && related.Contains(s.RelatedId.Value))
            || (!shared && s.To.ToLower() == address) || (needle != "" && s.Subject.ToLower().Contains(needle))).ToListAsync(ct);
        foreach (var s in log)
        {
            s.Subject = WithoutName(s.Subject, fullName);
            // A single name is only removed where the mail is known to be about this person.
            if ((s.RelatedId is { } id && related.Contains(id)) || (!shared && string.Equals(s.To, email, StringComparison.OrdinalIgnoreCase)))
                s.Subject = WithoutName(WithoutName(s.Subject, lastName), firstName);
            if (email != "" && string.Equals(s.To, email, StringComparison.OrdinalIgnoreCase) && (!shared || (s.RelatedId is { } r && related.Contains(r))))
                s.To = "";
        }
    }

    private static string WithoutName(string text, string name) => string.IsNullOrWhiteSpace(name) ? text
        : Regex.Replace(text, $@"(?<!\w){Regex.Escape(name)}(?!\w)", AnonymisedName, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private async Task<List<(Member Member, DateOnly? Reference, DateOnly DueOn)>> PersonalCandidatesAsync(DateOnly horizon, CancellationToken ct)
    {
        var months = club.Value.PersonalDataRetentionMonths;
        var people = await db.Members
            .Where(m => m.AnonymisedAt == null && (m.Status == MemberStatus.Left || m.Status == MemberStatus.Rejected))
            .ToListAsync(ct);
        var resolutionIds = people.Where(m => m.Status == MemberStatus.Rejected && m.ExitResolutionId != null).Select(m => m.ExitResolutionId!.Value).ToList();
        var decided = await db.Resolutions.Where(r => resolutionIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Date, ct);

        var result = new List<(Member, DateOnly?, DateOnly)>();
        foreach (var m in people)
        {
            // A rejected application counts from the rejection resolution; without one from the application date.
            DateOnly? rejectedOn = m.ExitResolutionId is { } rid && decided.TryGetValue(rid, out var d) ? d : m.AppliedOn;
            var reference = m.Status == MemberStatus.Left ? m.ExitDate : rejectedOn;
            if (RetentionRules.PersonalDataDueOn(m.Status, m.ExitDate, rejectedOn, months) is { } due && due <= horizon)
                result.Add((m, reference, due));
        }
        return result;
    }

    /// <summary>Open debts and unreturned items must be settled before the person can be anonymised. Names every reason, so none hides behind another.</summary>
    private async Task<string?> BlockerAsync(Member m, CancellationToken ct)
    {
        var reasons = new List<string>();
        if (await db.FeeClaims.AnyAsync(c => c.MemberId == m.Id && c.Status == ClaimStatus.Open && c.Amount > c.PaidAmount, ct)) reasons.Add("Offene Beitragsforderung");
        if (await db.Loans.AnyAsync(l => l.MemberId == m.Id && l.ReturnedOn == null, ct)) reasons.Add("Nicht zurückgegebener Gegenstand");
        if (await db.DataSubjectRequests.AnyAsync(r => r.MemberId == m.Id && r.AnsweredOn == null && r.Kind != RequestKind.Erasure, ct)) reasons.Add("Offene Anfrage zum Datenschutz");
        reasons.AddRange(await Offices.OfficePersonalData.BlockersAsync(db, m.Id, Today, ct));
        reasons.AddRange(await Handover.HandoverPersonalData.BlockersAsync(db, m.Id, ct));
        var terms = await db.AuditorTerms.AsNoTracking().Where(t => t.MemberId == m.Id).ToListAsync(ct);
        if (terms.Count > 0)
        {
            var assemblies = await new AuditorDirectory(db, clock).AssembliesAsync(ct);
            if (terms.Any(t => AuditorRules.LastDay(t, assemblies) >= Today)) reasons.Add("Laufende Funktionsperiode als Rechnungsprüfer/in");
        }
        return reasons.Count == 0 ? null : string.Join("; ", reasons);
    }

    private sealed record FinancialRecord(Member Member, object Entity, DateOnly DueOn);

    /// <summary>Bank lines and cash entries of anonymised members that still carry personal data and whose BAO period ends by the horizon.</summary>
    private async Task<List<FinancialRecord>> FinancialRecordsAsync(DateOnly horizon, CancellationToken ct)
    {
        var years = club.Value.FinancialRetentionYears;
        var members = await db.Members.Where(m => m.AnonymisedAt != null).ToDictionaryAsync(m => m.Id, ct);
        if (members.Count == 0) return [];
        var ids = members.Keys.ToList();
        var claims = await db.FeeClaims.Where(c => ids.Contains(c.MemberId)).Select(c => new { c.Id, c.MemberId }).ToDictionaryAsync(c => c.Id, c => c.MemberId, ct);
        var claimIds = claims.Keys.ToList();

        var txs = await db.BankTransactions
            .Where(t => t.MatchedClaimId != null && claimIds.Contains(t.MatchedClaimId.Value)
                && (t.CounterpartyName != null || t.CounterpartyIban != null || t.RemittanceInfo != null))
            .ToListAsync(ct);
        var entries = await db.CashEntries
            .Where(e => e.FeeClaimId != null && claimIds.Contains(e.FeeClaimId.Value) && (e.Counterparty != null || e.Text != AnonymisedBookingText))
            .ToListAsync(ct);

        var result = new List<FinancialRecord>();
        foreach (var t in txs)
            if (RetentionRules.FinancialDueOn(t.BookingDate, years) is var due && due <= horizon)
                result.Add(new(members[claims[t.MatchedClaimId!.Value]], t, due));
        foreach (var e in entries)
            if (RetentionRules.FinancialDueOn(e.Date, years) is var due && due <= horizon)
                result.Add(new(members[claims[e.FeeClaimId!.Value]], e, due));

        // Payments of an application: the application is deleted when its member is anonymised, so a line that points to
        // a missing application belongs to such a member. Who it was is not known any more.
        var unknown = new Member { Id = Guid.Empty, FirstName = AnonymisedName, Status = MemberStatus.Left };
        foreach (var t in await db.BankTransactions
            .Where(t => t.MatchedApplicationId != null && !db.MembershipApplications.Any(a => a.Id == t.MatchedApplicationId)
                && (t.CounterpartyName != null || t.CounterpartyIban != null || t.RemittanceInfo != null)).ToListAsync(ct))
            if (RetentionRules.FinancialDueOn(t.BookingDate, years) is var due && due <= horizon)
                result.Add(new(unknown, t, due));
        foreach (var e in await db.CashEntries
            .Where(e => e.ApplicationId != null && !db.MembershipApplications.Any(a => a.Id == e.ApplicationId)
                && (e.Counterparty != null || e.Text != AnonymisedCourseText)).ToListAsync(ct))
            if (RetentionRules.FinancialDueOn(e.Date, years) is var due && due <= horizon)
                result.Add(new(unknown, e, due));
        return result;
    }
}

/// <summary>Runs the retention job once per day after 03:00 club time (worker role).</summary>
public sealed class RetentionWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<RetentionWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateOnly? lastRun = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var local = ClubTime.Now(clock);
            var today = DateOnly.FromDateTime(local.DateTime);
            if (local.Hour >= 3 && lastRun != today)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var r = await scope.ServiceProvider.GetRequiredService<RetentionService>().RunAsync(stoppingToken);
                    log.LogInformation("Retention job: {Members} members and {Records} financial records anonymised, {Auditors} external auditors anonymised, {Blocked} blocked",
                        r.MembersAnonymised, r.FinancialRecordsAnonymised, r.AuditorsAnonymised, r.Blocked);
                    lastRun = today;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Retention job failed");
                }
            }
            await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
        }
    }
}
