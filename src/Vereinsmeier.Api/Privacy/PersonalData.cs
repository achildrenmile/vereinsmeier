using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.CircularMails;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Takeover;

namespace Vereinsmeier.Api.Privacy;

/// <summary>Finds what the app holds about a person beyond the member record, for the GDPR export and the erasure.</summary>
public static class PersonalData
{
    public const string NotesExist = "Zu dir gibt es interne Notizen des Präsidiums. Ihr Inhalt ist in dieser Auskunft nicht enthalten; bei Fragen dazu wende dich bitte an den Verein.";
    public const string NoNotes = "Zu dir gibt es keine internen Notizen.";

    /// <summary>
    /// Records of somebody found by address. The name has to match as well, because families share addresses;
    /// <paramref name="Others"/> names the records with the same address and another name, for the person handling the request.
    /// </summary>
    public sealed record Found(List<MembershipApplication> Applications, List<MembershipApplication> GuardianOf, List<ApplicationPerson> HouseholdEntries,
        List<AuditorTerm> AuditorTerms, StagedData Staged, List<string> Others);

    private static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && string.Equals(string.Join(' ', a.Split(' ', StringSplitOptions.RemoveEmptyEntries)), string.Join(' ', b.Split(' ', StringSplitOptions.RemoveEmptyEntries)), StringComparison.OrdinalIgnoreCase);

    /// <summary>Applications without a member record; those of a member belong to the member export.</summary>
    /// <param name="member">Staged records linked to this member count as well (UC-T-02).</param>
    public static async Task<Found> FindAsync(VereinsDb db, IEnumerable<string?> emails, IReadOnlyCollection<string> names, CancellationToken ct, Guid? member = null, TakeoverOptions? takeover = null)
    {
        var addresses = emails.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e!.Trim().ToLowerInvariant()).Distinct().ToList();
        var staged = await TakeoverPersonalData.FindAsync(db, addresses, names, member, takeover ?? new(), ct);
        if (addresses.Count == 0) return new([], [], [], [], staged, []);
        bool Known(string? name) => names.Any(n => Same(n, name));
        var applications = await db.MembershipApplications.AsNoTracking().Include(a => a.Household).Include(a => a.Declarations).AsSplitQuery()
            .Where(a => a.MemberId == null && addresses.Contains(a.Email.ToLower())).OrderBy(a => a.SubmittedAt).ToListAsync(ct);
        var guardian = await db.MembershipApplications.AsNoTracking()
            .Where(a => a.GuardianEmail != null && addresses.Contains(a.GuardianEmail.ToLower())).OrderBy(a => a.SubmittedAt).ToListAsync(ct);
        var persons = await db.ApplicationPersons.AsNoTracking()
            .Where(p => p.MemberId == null && p.Email != null && addresses.Contains(p.Email.ToLower())).ToListAsync(ct);
        var terms = await db.AuditorTerms.AsNoTracking()
            .Where(t => t.MemberId == null && t.AnonymisedAt == null && t.Email != null && addresses.Contains(t.Email)).OrderByDescending(t => t.StartsOn).ToListAsync(ct);
        var others = applications.Where(a => !Known(a.FullName)).Select(a => $"Antrag von {a.FullName}")
            .Concat(guardian.Where(a => !Known(a.GuardianName)).Select(a => $"{a.GuardianName} als erziehungsberechtigte Person"))
            .Concat(persons.Where(p => !Known($"{p.FirstName} {p.LastName}")).Select(p => $"{p.FirstName} {p.LastName} als Person im Haushalt eines Antrags"))
            .Concat(terms.Where(t => !Known(t.Name)).Select(t => $"{t.Name} als Rechnungsprüfer/in").Distinct())
            .Concat(staged.Others).ToList();
        return new(applications.Where(a => Known(a.FullName)).ToList(), guardian.Where(a => Known(a.GuardianName)).ToList(),
            persons.Where(p => Known($"{p.FirstName} {p.LastName}")).ToList(), terms.Where(t => Known(t.Name)).ToList(), staged, others);
    }

    /// <summary>
    /// Other people use the member's address as well. Mails, receipts and accounts that are only known by the address may then
    /// be about them and must not reach this member.
    /// </summary>
    public static async Task<bool> SharedAddressAsync(VereinsDb db, Member member, CancellationToken ct)
    {
        var (id, email) = (member.Id, member.Email.ToLowerInvariant());
        return email == "" || await db.Members.AnyAsync(m => m.Id != id && m.Email.ToLower() == email, ct)
            || (await FindAsync(db, [email], [member.FullName], ct, id)).Others.Count > 0;
    }

    public sealed record NamedReport(int Year, DateOnly Date);

    /// <summary>Audit reports that name the person as auditor; the other auditors are not mentioned.</summary>
    public static async Task<List<NamedReport>> AuditReportsAsync(VereinsDb db, IReadOnlyCollection<string> names, CancellationToken ct) =>
        (await db.AuditReports.AsNoTracking().OrderBy(r => r.Year).Select(r => new { r.Year, r.Date, r.Auditors }).ToListAsync(ct))
        .Where(r => r.Auditors.Split([",", ";", "\n", " und "], StringSplitOptions.None).Any(a => names.Any(n => Same(n, a))))
        .Select(r => new NamedReport(r.Year, r.Date)).ToList();

    public static object Export(Found f) => new
    {
        applications = f.Applications.Select(a => new
        {
            a.Id, Status = a.Status.ToString(), a.FirstName, a.LastName, a.Email, a.Phone, a.CallSign, a.BirthDate, a.Street, a.PostalCode, a.City,
            a.FeeCategory, hasProof = a.ProofStorageKey is not null, a.Paper, a.SubmittedAt, a.ConfirmedAt, a.GuardianName, a.GuardianEmail, a.GuardianConfirmedAt,
            a.DecidedAt, a.ClosedAt, a.Reference, a.FeeYear, a.MembershipFee, a.CourseName, a.CourseFee, a.CourseFeeReason, a.CourseFeePaidOn,
            household = a.Household.Select(p => new { p.FirstName, p.LastName, p.BirthDate, p.Email, p.Phone, p.CallSign }),
            declarations = a.Declarations.Select(d => new { Kind = d.Kind.ToString(), d.Text, d.TextVersion, d.PrivacyInformationNumber, d.GivenAt, d.RevokedAt }),
        }),
        guardianIn = f.GuardianOf.Select(a => new { name = a.GuardianName, email = a.GuardianEmail, applicationSubmittedAt = a.SubmittedAt, confirmedAt = a.GuardianConfirmedAt }),
        householdEntries = f.HouseholdEntries.Select(p => new { p.FirstName, p.LastName, p.BirthDate, p.Email, p.Phone, p.CallSign }),
        auditorTerms = f.AuditorTerms.Select(AuditorService.Describe),
        takeover = f.Staged.Export,
        guardianInTakeover = f.Staged.GuardianIn,
    };

    public static object InternalNotes(bool exist) => new { exist, statement = exist ? NotesExist : NoNotes };

    /// <summary>The parts of the member export that other modules hold.</summary>
    public static async Task<object> ForMemberAsync(VereinsDb db, Member member, bool readByPraesidium, CancellationToken ct)
    {
        var (id, email) = (member.Id, member.Email.ToLowerInvariant());
        var shared = await SharedAddressAsync(db, member, ct);
        var claimIds = db.FeeClaims.Where(c => c.MemberId == id).Select(c => c.Id);
        var found = await FindAsync(db, [email], [member.FullName], ct, id);
        var notes = found.Staged.HasNote || found.Applications.Any(a => a.InternalNote is not null)
            || await db.MembershipApplications.AnyAsync(a => a.MemberId == id && a.InternalNote != null, ct);
        var settings = await PrivacySettingsService.LoadAsync(db, ct);
        return new
        {
            otherApplications = Export(found),
            internalNotes = InternalNotes(notes),
            resolutions = (await db.Resolutions.AsNoTracking().Where(r => r.MemberIds.Contains(id) || r.ConflictedMemberIds.Contains(id)).OrderBy(r => r.Date).ToListAsync(ct))
                .Select(r => new { r.Label, r.Date, r.Title, concerned = r.MemberIds.Contains(id), conflicted = r.ConflictedMemberIds.Contains(id) }),
            namedInMinutes = await db.MeetingPersons.AsNoTracking().Where(p => p.MemberId == id)
                .Join(db.Meetings, p => p.MeetingId, m => m.Id, (p, m) => new { p, m }).OrderBy(x => x.m.StartsAt)
                .Select(x => new { x.p.MeetingId, x.m.StartsAt, x.p.Name, x.p.Function }).ToListAsync(ct),
            assemblyInvitations = await db.AssemblyInvitations.AsNoTracking().Where(i => i.MemberId == id)
                .Join(db.Meetings, i => i.MeetingId, m => m.Id, (i, m) => new { i, m }).OrderBy(x => x.m.StartsAt)
                .Select(x => new { x.m.StartsAt, byMail = x.i.SentMailId != null, letterDeliveredOn = x.i.DeliveredOn }).ToListAsync(ct),
            auditReports = await AuditReportsAsync(db, [member.FullName], ct),
            paperArchive = await Archive.ArchivePersonalData.ExportAsync(db, id, ct),
            recordedPayments = (await db.FeePayments.AsNoTracking().Where(p => claimIds.Contains(p.ClaimId)).OrderBy(p => p.PaymentDate).ToListAsync(ct))
                .Select(p => new { p.ClaimId, Kind = p.Kind.ToString(), p.PaymentDate, p.Amount, p.Note, p.VoidedAt, p.VoidReason }),
            paymentCorrections = await db.PaymentCorrections.AsNoTracking().Where(c => c.ClaimId != null && claimIds.Contains(c.ClaimId.Value)).OrderBy(c => c.At).Select(c => new { c.Amount, c.Reason, c.At }).ToListAsync(ct),
            voidedBookings = await db.CashEntries.AsNoTracking().Where(e => e.VoidedByMemberId == id).OrderBy(e => e.Date).Select(e => new { e.Date, e.Amount, e.VoidedBy, e.VoidedByFunction, e.VoidedAt }).ToListAsync(ct),
            circularVotes = (await db.CircularVotes.AsNoTracking().Where(v => v.MemberId == id).OrderBy(v => v.At).ToListAsync(ct))
                .Select(v => new { v.CircularId, Choice = v.Choice.ToString(), v.At }),
            circularTestMails = await CircularMailPersonalData.TestMailsAsync(db, member.Id, ct),
            circularMails = await CircularMailPersonalData.ExportAsync(db, member, ct),
            responsibleFor = await db.InventoryItems.AsNoTracking().Where(i => i.ResponsibleMemberId == id).OrderBy(i => i.Number).Select(i => new { i.Number, i.Name }).ToListAsync(ct),
            tasks = await Tasks.TaskPersonalData.ExportAsync(db, member, readByPraesidium, ct),
            receiptsSent = shared ? [] : await ReceiptsAsync(db, email, ct),
            dataSubjectRequests = (await db.DataSubjectRequests.AsNoTracking().Where(r => r.MemberId == id).OrderBy(r => r.ReceivedOn).ToListAsync(ct)).Select(ExportRequest),
            dataProtectionContact = !shared && string.Equals(settings.ContactEmail, email, StringComparison.OrdinalIgnoreCase)
                ? new { settings.ContactName, settings.ContactEmail, settings.ContactPhone } : null,
        };
    }

    public sealed record SentReceipt(DateTimeOffset ReceivedAt, string FileName, string? Note);

    public static async Task<List<SentReceipt>> ReceiptsAsync(VereinsDb db, string email, CancellationToken ct) =>
        (await db.Receipts.AsNoTracking().Where(r => r.Sender != null && r.Sender.ToLower() == email).OrderBy(r => r.ReceivedAt).ToListAsync(ct))
        .Select(r => new SentReceipt(r.ReceivedAt, r.OriginalFileName, r.Note)).ToList();

    public static object ExportRequest(DataSubjectRequest r) => new
    {
        Kind = r.Kind.ToString(), r.ReceivedOn, r.Name, r.Email, r.Note, r.IdentityCheckedOn, r.IdentityMethod, r.ExtensionMonths, r.ExtensionReason, r.ExtensionNoticeOn,
        r.AnsweredOn, Outcome = r.Outcome?.ToString(), r.Answer, r.ErasedAt,
    };

    /// <summary>
    /// Part of the anonymisation of a member, in the same save. A request keeps name and address until its own period ends
    /// (proof of the answer), but loses the link: otherwise it would name the anonymised member.
    /// </summary>
    public static async Task AnonymiseAsync(VereinsDb db, Guid memberId, string email, bool sharedAddress, CancellationToken ct)
    {
        foreach (var r in await db.DataSubjectRequests.Where(r => r.MemberId == memberId).ToListAsync(ct)) r.MemberId = null;
        // Reasons are free text and may name the person; that something was corrected stays.
        var claims = await db.FeeClaims.Where(c => c.MemberId == memberId).Select(c => c.Id).ToListAsync(ct);
        foreach (var c in await db.PaymentCorrections.Where(c => c.ClaimId != null && claims.Contains(c.ClaimId.Value)).ToListAsync(ct)) c.Reason = "";
        foreach (var p in await db.FeePayments.Where(p => claims.Contains(p.ClaimId) && p.VoidReason != null).ToListAsync(ct)) p.VoidReason = "";
        foreach (var e in await db.CashEntries.Where(e => e.FeeClaimId != null && claims.Contains(e.FeeClaimId.Value) && e.VoidReason != null).ToListAsync(ct)) e.VoidReason = "";
        await CircularMailPersonalData.AnonymiseAsync(db, memberId, email, sharedAddress, ct);
        if (sharedAddress || email == "") return;
        var s = await db.PrivacySettings.SingleOrDefaultAsync(x => x.Id == PrivacySettings.SingletonId, ct);
        if (s is not null && string.Equals(s.ContactEmail, email, StringComparison.OrdinalIgnoreCase))
            (s.ContactName, s.ContactEmail, s.ContactPhone) = (null, null, null);
    }
}
