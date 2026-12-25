using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

/// <summary>The signed-in account has a confirmed link to a member record that is not anonymised.</summary>
public sealed class LinkedMemberRequirement : IAuthorizationRequirement;

/// <summary>Resolves the linked member once per request and keeps it in HttpContext.Items for the endpoints.</summary>
public sealed class LinkedMemberHandler : AuthorizationHandler<LinkedMemberRequirement>
{
    private const string ItemKey = "vm.linked-member";

    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, LinkedMemberRequirement requirement)
    {
        if (context.Resource is not HttpContext http || AccountIdentity.From(context.User) is not { } who) return;
        var db = http.RequestServices.GetRequiredService<VereinsDb>();
        var link = await db.AccountLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Subject == who.Subject && l.Status == LinkStatus.Confirmed, http.RequestAborted);
        if (link?.MemberId is not { } memberId) return;
        var member = await db.Members.FindAsync([memberId], http.RequestAborted);
        if (member is null || member.AnonymisedAt is not null) return;
        http.Items[ItemKey] = member;
        context.Succeed(requirement);
    }

    /// <summary>The member resolved by the policy; only call from endpoints that require <see cref="Policies.LinkedMember"/>.</summary>
    public static Member Member(HttpContext http) =>
        http.Items[ItemKey] as Member ?? throw new InvalidOperationException("Endpoint without the linked-member policy.");
}

public sealed record ContactInput(string? Phone, string? Street, string? PostalCode, string? City);

public sealed record MyDataDto(Guid Id, int? Number, string FirstName, string LastName, string Email, string? Phone, string? CallSign,
    DateOnly? BirthDate, string? Street, string? PostalCode, string? City, string Type, string Status, string FeeCategory,
    DateOnly? AppliedOn, DateOnly? EntryDate, DateOnly? ExitDate, DateTimeOffset? PrivacyConsentAt, string? RequestedEmail)
{
    public static MyDataDto From(Member m, AccountLink? link) => new(m.Id, m.Number, m.FirstName, m.LastName, m.Email, m.Phone, m.CallSign,
        m.BirthDate, m.Street, m.PostalCode, m.City, m.Type.ToString(), m.Status.ToString(), m.FeeCategory,
        m.AppliedOn, m.EntryDate, m.ExitDate, m.PrivacyConsentAt, link?.RequestedEmail);
}

public sealed record MyClaimDto(Guid Id, int Year, string Category, decimal Amount, decimal PaidAmount, decimal Outstanding,
    DateOnly DueDate, string Reference, string Status, int DunningLevel);

public sealed record MyLoanDto(Guid Id, string Item, string Label, DateOnly LentOn, DateOnly DueOn, DateOnly? ReturnedOn, bool Overdue);

/// <summary>UC-M-06: what a linked member may see and change about themselves. Every query is scoped to that member.</summary>
public sealed class SelfService(VereinsDb db, TimeProvider clock, IOptions<ClubOptions> club)
{
    private DateOnly Today => ClubTime.Today(clock);

    /// <summary>Phone and postal address are corrected directly (audited); email goes through <see cref="AccountLinkService.RequestEmailChangeAsync"/>.</summary>
    public async Task<Member> UpdateContactAsync(Member member, ContactInput input, CancellationToken ct = default)
    {
        static string? Clean(string? s, int max, string label) =>
            string.IsNullOrWhiteSpace(s) ? null
            : s.Trim().Length > max ? throw new DomainException($"{label} ist zu lang.")
            : s.Trim();
        var phone = Clean(input.Phone, 40, "Telefon");
        if (phone is not null && !phone.All(c => char.IsDigit(c) || c is '+' or ' ' or '/' or '-' or '(' or ')'))
            throw new DomainException("Die Telefonnummer enthält ungültige Zeichen.");
        member.Phone = phone;
        member.Street = Clean(input.Street, 200, "Straße");
        member.PostalCode = Clean(input.PostalCode, 10, "PLZ");
        member.City = Clean(input.City, 100, "Ort");
        await db.SaveChangesAsync(ct);
        return member;
    }

    public async Task<List<MyClaimDto>> ClaimsAsync(Member member, CancellationToken ct = default) =>
        (await db.FeeClaims.AsNoTracking().Where(c => c.MemberId == member.Id).OrderByDescending(c => c.Year).ToListAsync(ct))
        .Select(c => new MyClaimDto(c.Id, c.Year, c.Category, c.Amount, c.PaidAmount, c.Outstanding, c.DueDate, c.Reference, c.Status.ToString(), c.DunningLevel))
        .ToList();

    public async Task<FeeClaim?> ClaimAsync(Member member, Guid claimId, CancellationToken ct = default) =>
        await db.FeeClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Id == claimId && c.MemberId == member.Id, ct);

    public async Task<List<MyLoanDto>> LoansAsync(Member member, CancellationToken ct = default)
    {
        var today = Today;
        return (await (from l in db.Loans.AsNoTracking()
                       join i in db.InventoryItems.AsNoTracking() on l.ItemId equals i.Id
                       where l.MemberId == member.Id
                       orderby l.LentOn descending
                       select new { l, i }).ToListAsync(ct))
            .Select(x => new MyLoanDto(x.l.Id, x.i.Name, x.i.Label, x.l.LentOn, x.l.DueOn, x.l.ReturnedOn, x.l.ReturnedOn == null && x.l.DueOn < today))
            .ToList();
    }

    /// <summary>
    /// GDPR Art. 15/20: what is stored about the member, as one JSON document. The text of the Präsidium's internal
    /// note on the application is not included.
    /// </summary>
    /// <param name="readByPraesidium">Somebody reads the document before it goes out; only then it holds the free texts of tasks.</param>
    public async Task<object> ExportAsync(Member member, CancellationToken ct = default, bool readByPraesidium = false)
    {
        var claims = await db.FeeClaims.AsNoTracking().Where(c => c.MemberId == member.Id).OrderBy(c => c.Year).ToListAsync(ct);
        var claimIds = claims.Select(c => c.Id).ToList();
        var loans = await LoansAsync(member, ct);
        var loanIds = loans.Select(l => l.Id).ToList();
        var links = await db.AccountLinks.AsNoTracking().Where(l => l.MemberId == member.Id).ToListAsync(ct);
        var application = await db.MembershipApplications.AsNoTracking().Include(a => a.Household).FirstOrDefaultAsync(a => a.MemberId == member.Id, ct);
        var applicationId = application?.Id;
        // A household member gets the own entry, not the applicant's data.
        var householdEntry = await db.ApplicationPersons.AsNoTracking().FirstOrDefaultAsync(p => p.MemberId == member.Id, ct);
        var declarations = await db.Declarations.AsNoTracking().Where(d => d.MemberId == member.Id).OrderBy(d => d.GivenAt).ToListAsync(ct);
        var onboarding = await db.OnboardingItems.AsNoTracking().Where(i => i.MemberId == member.Id).OrderBy(i => i.CreatedAt).ThenBy(i => i.Kind).ToListAsync(ct);
        var entityIds = new List<Guid> { member.Id };
        if (applicationId is { } aid) entityIds.Add(aid);
        if (householdEntry is not null) entityIds.Add(householdEntry.Id);
        entityIds.AddRange(declarations.Select(d => d.Id));
        entityIds.AddRange(claimIds);
        entityIds.AddRange(loanIds);
        entityIds.AddRange(links.Select(l => l.Id));

        var bank = await db.BankTransactions.AsNoTracking()
            .Where(t => (t.MatchedClaimId != null && claimIds.Contains(t.MatchedClaimId.Value))
                || (applicationId != null && t.MatchedApplicationId == applicationId)).OrderBy(t => t.BookingDate).ToListAsync(ct);
        var bookings = await db.CashEntries.AsNoTracking()
            .Where(e => (e.FeeClaimId != null && claimIds.Contains(e.FeeClaimId.Value))
                || (applicationId != null && e.ApplicationId == applicationId)).OrderBy(e => e.Date).ToListAsync(ct);
        var auditorTerms = await db.AuditorTerms.AsNoTracking().Where(t => t.MemberId == member.Id).OrderBy(t => t.StartsOn).ToListAsync(ct);
        var offices = await Offices.OfficePersonalData.ExportAsync(db, member.Id, ct);
        var handover = await Handover.HandoverPersonalData.ExportAsync(db, member, ct);
        var typeChanges = await db.MemberTypeChanges.AsNoTracking().Where(c => c.MemberId == member.Id).OrderBy(c => c.Date).ToListAsync(ct);
        var feeChanges = await db.MemberFeeChanges.AsNoTracking().Where(c => c.MemberId == member.Id).OrderBy(c => c.RecordedAt).ToListAsync(ct);
        var corrections = await db.MemberCorrections.AsNoTracking().Where(c => c.MemberId == member.Id).OrderBy(c => c.RecordedAt).ToListAsync(ct);
        var writeOffs = await db.ClaimWriteOffs.AsNoTracking().Where(w => claimIds.Contains(w.ClaimId)).OrderBy(w => w.At).ToListAsync(ct);
        var pauses = await db.DunningPauses.AsNoTracking().Where(p => p.MemberId == member.Id).OrderBy(p => p.StartedAt).ToListAsync(ct);
        var reminders = await db.FeeReminders.AsNoTracking().Where(r => claimIds.Contains(r.ClaimId)).OrderBy(r => r.SentOn).ToListAsync(ct);
        var accounts = links.Where(l => l.Status == LinkStatus.Confirmed).Select(l => l.Subject).ToList();
        var approvals = await (from a in db.ExpenseApprovals.AsNoTracking() join e in db.CashEntries.AsNoTracking() on a.EntryId equals e.Id
            where a.MemberId == member.Id || accounts.Contains(a.Account) orderby a.At select new { a.Function, a.By, a.At, e.Date, e.Amount }).ToListAsync(ct);
        var entered = await db.CashEntries.AsNoTracking().Where(e => e.CreatedByMemberId == member.Id || (e.CreatedByAccount != null && accounts.Contains(e.CreatedByAccount))).OrderBy(e => e.Date)
            .Select(e => new { e.Date, e.Amount, e.Text, e.CreatedBy, e.CreatedByFunction }).ToListAsync(ct);
        var recategorized = await db.CashEntries.AsNoTracking().Where(e => e.CategoryChangedByMemberId == member.Id || (e.CategoryChangedByAccount != null && accounts.Contains(e.CategoryChangedByAccount))).OrderBy(e => e.Date)
            .Select(e => new { e.Date, e.Amount, e.Text, e.CategoryChangedBy, e.CategoryChangedByFunction }).ToListAsync(ct);
        // Whose claim it was is data about that other person.
        var decidedWriteOffs = await db.ClaimWriteOffs.AsNoTracking().Where(w => w.ByMemberId == member.Id || (w.ByAccount != null && accounts.Contains(w.ByAccount))).OrderBy(w => w.At)
            .Select(w => new { w.At, w.Amount, w.By }).ToListAsync(ct);
        // Mails about the application also went to the Präsidium; only those to the applicant are part of the export.
        var related = entityIds.Where(id => id != applicationId).ToList();
        // With an address that somebody else uses too, only mails known to be about this member belong here.
        var email = await Privacy.PersonalData.SharedAddressAsync(db, member, ct) ? "" : member.Email.ToLowerInvariant();
        var applicationEmail = application?.Email.ToLowerInvariant();
        var ownAddresses = links.SelectMany(l => new[] { l.Email, l.RequestedEmail }).Append(member.Email).Append(application?.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mails = await db.SentMails.AsNoTracking()
            .Where(m => (email != "" && m.To.ToLower() == email) || (m.RelatedId != null && related.Contains(m.RelatedId.Value))
                || (applicationId != null && m.RelatedId == applicationId && m.To.ToLower() == applicationEmail))
            .OrderBy(m => m.At).ToListAsync(ct);
        // The reminders about a term went to the Präsidium, so the terms only add to the history, not to the mails.
        var historyIds = entityIds.Concat(auditorTerms.Select(t => t.Id)).Concat(typeChanges.Select(c => c.Id))
            .Concat(feeChanges.Select(c => c.Id)).Concat(corrections.Select(c => c.Id)).Concat(pauses.Select(p => p.Id)).Concat(writeOffs.Select(w => w.Id)).Concat(reminders.Select(r => r.Id))
            .Concat(await MembershipEndings.IdsAsync(db, member.Id, ct))
            .Concat(await Offices.OfficePersonalData.IdsAsync(db, member.Id, ct)).Concat(await Handover.HandoverPersonalData.IdsAsync(db, member.Id, ct)).ToList();
        var history = await db.AuditEntries.AsNoTracking()
            .Where(a => historyIds.Contains(a.EntityId)).OrderBy(a => a.Id).ToListAsync(ct);
        // Who else worked on the record is data about that other person, not about the member.
        var ownLogins = links.Select(l => l.Username).Append("system").ToHashSet(StringComparer.Ordinal);
        string? Who(string? login) => string.IsNullOrEmpty(login) || ownLogins.Contains(login) ? login : "Verein";
        var motions = await db.Motions.AsNoTracking().Where(m => m.MemberId == member.Id).OrderBy(m => m.SubmittedAt).ToListAsync(ct);
        var memberId = member.Id;
        var meetings = await db.Meetings.AsNoTracking().Where(m => m.PresentMemberIds.Contains(memberId)).OrderBy(m => m.StartsAt)
            .ToListAsync(ct);

        return new
        {
            exportedAt = clock.GetUtcNow(),
            controller = club.Value.Name,
            member = new
            {
                member.Id, member.Number, member.FirstName, member.LastName, member.Email, member.Phone, member.CallSign, member.BirthDate,
                member.Street, member.PostalCode, member.City, Type = member.Type.ToString(), TypeLabel = MemberTypes.Label(member.Type), Status = member.Status.ToString(), member.FeeCategory,
                member.PraesidiumFunction, member.HouseholdHeadId, member.ExemptionProofUntil, member.AppliedOn, member.EntryDate,
                entryDateUnknown = member.EntryDate is null && member.Status is MemberStatus.Active or MemberStatus.Left,
                member.TakenOverAt, TakenOverBy = Who(member.TakenOverBy), member.TakeoverResolutionId,
                member.AdmissionResolutionId, member.ExitDate, ExitReason = member.ExitReason?.ToString(), member.ExitResolutionId,
            },
            typeChanges = typeChanges.Select(c => new { From = MemberTypes.Label(c.From), To = MemberTypes.Label(c.To), c.Date, c.ResolutionId }),
            feeCategoryChanges = feeChanges.Select(c => new { c.FromCategory, c.ToCategory, c.FromProofUntil, c.ToProofUntil, c.Reason, c.RecordedAt }),
            corrections = corrections.Select(c => new { c.Fields, c.Reason, c.RecordedAt }),
            auditorTerms = auditorTerms.Select(AuditorService.Describe),
            officeTerms = offices.Terms,
            authorityReports = offices.Reports,
            consents = new { privacyPolicy = member.PrivacyConsentAt, informationMailsOffSince = member.InformationMailsOffAt },
            handover,
            declarations = declarations.Select(d => new { Kind = d.Kind.ToString(), d.Text, d.TextVersion, d.PrivacyInformationNumber, d.GivenAt, d.RevokedAt }),
            application = application is null ? null : new
            {
                application.Id, Status = application.Status.ToString(), application.FirstName, application.LastName, application.Email, application.Phone,
                application.CallSign, application.BirthDate, application.Street, application.PostalCode, application.City, application.FeeCategory,
                hasProof = application.ProofStorageKey is not null, application.ExemptionProofUntil, application.Paper, application.SubmittedAt,
                application.ConfirmedAt, application.GuardianName, application.GuardianEmail, application.GuardianConfirmedAt,
                application.DecidedAt, DecidedBy = Who(application.DecidedBy), application.ClosedAt, application.FrameworkResolution, MemberType = application.MemberType.ToString(),
                application.Reference, application.FeeYear, application.MembershipFee, application.MembershipFeePaidOn,
                application.PaymentMailSentAt, application.PaymentReminderSentAt,
                application.CourseName, application.CourseFee, application.CourseFeeReason, application.CourseFeePaidOn,
                household = application.Household.Select(p => new { p.FirstName, p.LastName, p.BirthDate, p.Email, p.Phone, p.CallSign }),
            },
            householdApplication = householdEntry is null ? null : new
            {
                householdEntry.FirstName, householdEntry.LastName, householdEntry.BirthDate, householdEntry.Email, householdEntry.Phone, householdEntry.CallSign,
            },
            further = await Privacy.PersonalData.ForMemberAsync(db, member, readByPraesidium, ct),
            onboarding = onboarding.Select(i => new { Kind = i.Kind.ToString(), i.CreatedAt, i.DoneAt, DoneBy = Who(i.DoneBy) }),
            accountLinks = links.Select(l => new { l.Username, l.Email, Status = l.Status.ToString(), l.RequestedAt, l.DecidedAt, l.RequestedEmail, l.RolesRemovedOn }),
            feeClaims = claims.Select(c => new
            {
                c.Id, c.Year, c.Category, c.Amount, c.PaidAmount, c.Outstanding, c.DueDate, c.Reference, Status = c.Status.ToString(),
                c.NotifiedOn, c.NotifiedByLetter, c.DunningLevel, c.LastDunningOn,
            }),
            feeReminders = reminders.Select(r => new { r.ClaimId, r.Level, r.Label, r.SentOn, r.ByLetter }),
            membershipEndings = await MembershipEndings.ExportAsync(db, member.Id, ct),
            writeOffs = writeOffs.Select(w => new { w.ClaimId, w.Amount, w.Reason, w.At, w.ResolutionId }),
            dunningPauses = pauses.Select(p => new { p.StartsOn, p.Until, p.Reason, p.EndedAt, p.EndReason }),
            payments = new
            {
                bankTransactions = bank.Select(t => new { t.BookingDate, t.Amount, t.CounterpartyName, t.CounterpartyIban, t.RemittanceInfo, t.MatchedClaimId, t.MatchedApplicationId }),
                bookings = bookings.Select(e => new { e.Date, e.Amount, e.Category, e.Counterparty, e.Text, e.FeeClaimId, e.ApplicationId }),
            },
            expenseApprovals = approvals,
            enteredBookings = entered,
            changedCategories = recategorized,
            decidedWriteOffs,
            loans,
            motions = motions.Select(m => new { m.MeetingId, m.Title, m.Text, m.SubmittedAt }),
            meetingsAttended = meetings.Select(m => new { m.Id, Body = m.Body.ToString(), m.StartsAt, m.Location }),
            // Notices about the member to the Präsidium: the address of the recipient is not the member's data.
            sentMails = mails.Select(m => new { m.At, To = ownAddresses.Contains(m.To) ? m.To : "andere Adresse", m.Subject, m.Kind, failed = m.Error != null }),
            history = history.Select(a => new { a.At, Actor = Who(a.Actor), a.Entity, a.Action, changes = WithoutLogins(a.Changes, Who) }),
        };
    }

    /// <summary>The recorded changes; logins in fields such as RecordedBy are treated like the actor.</summary>
    private static System.Text.Json.Nodes.JsonNode? WithoutLogins(string changes, Func<string?, string?> who)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(changes);
        if (node is not System.Text.Json.Nodes.JsonObject fields) return node;
        foreach (var (name, value) in fields.Where(f => f.Key.EndsWith("By", StringComparison.Ordinal)).ToList())
            if (value is System.Text.Json.Nodes.JsonArray pair)
                for (var i = 0; i < pair.Count; i++)
                    if (pair[i] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var login)) pair[i] = who(login);
        return node;
    }
}
