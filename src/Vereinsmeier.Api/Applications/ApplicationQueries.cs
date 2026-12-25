using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public sealed record FormCategoryDto(string Key, string Label, decimal Amount, int? MaxAge, bool RequiresProof);
public sealed record FormDeclarationDto(DeclarationKind Kind, string Text, bool Required, string? Url);
public sealed record FormCourseDto(string Name, decimal Fee, DateOnly? StartsOn);
public sealed record FormDto(List<FormCategoryDto> FeeCategories, List<FormDeclarationDto> Declarations, string TextVersion, FormCourseDto? Course,
    int ConfirmationDays, int? PrivacyInformation, bool Open = true)
{
    /// <param name="privacyInformation">Published version shown with the form; it replaces the configured link, because its number is stored with the declaration.</param>
    public static FormDto From(ClubOptions club, int? privacyInformation = null)
    {
        var o = club.Application;
        return new(
            club.FeeCategories.Select(c => new FormCategoryDto(c.Key, c.Label, c.Amount, c.MaxAge, c.RequiresProof)).ToList(),
            [
                new(DeclarationKind.Statutes, o.StatutesText, true, o.StatutesUrl),
                new(DeclarationKind.Privacy, o.PrivacyText, true, privacyInformation is { } n ? $"{Privacy.PrivacyInformationService.Path}/{n}" : o.PrivacyUrl),
                new(DeclarationKind.Photo, o.PhotoText, false, null),
            ],
            o.TextVersion,
            club.Course is { } c ? new(c.Name, c.Fee, c.StartsOn) : null,
            o.ConfirmationDays, privacyInformation, o.OnlineOpen);
    }
}

public sealed record ApplicationListItem(Guid Id, ApplicationStatus Status, string Name, string? CallSign, string FeeCategory, string? CourseName,
    DateTimeOffset SubmittedAt, DateTimeOffset? DecidedAt, decimal? Total, int SuggestedPayments);

public sealed record ApplicationPersonDto(Guid Id, string FirstName, string LastName, DateOnly BirthDate, string? Email, string? Phone, string? CallSign, Guid? MemberId);
public sealed record ApplicationDeclarationDto(DeclarationKind Kind, string Text, string TextVersion, DateTimeOffset GivenAt, DateTimeOffset? RevokedAt);

public sealed record ApplicationDetailDto(
    Guid Id, ApplicationStatus Status, string FirstName, string LastName, string Email, string Phone, string? CallSign, DateOnly BirthDate, int Age,
    string Street, string PostalCode, string City, string FeeCategory, bool HasProof, bool RequiresProof, bool Paper,
    DateTimeOffset SubmittedAt, DateTimeOffset? ConfirmedAt, string? GuardianName, string? GuardianEmail, DateTimeOffset? GuardianConfirmedAt,
    DateTimeOffset? DecidedAt, string? DecidedBy, string? DecidedByEmail, string? FrameworkResolution, string? InternalNote,
    MemberType MemberType, DateOnly? ExemptionProofUntil, string? Reference, int? FeeYear, decimal MembershipFee,
    DateTimeOffset? PaymentMailSentAt, DateTimeOffset? PaymentReminderSentAt, DateOnly? MembershipFeePaidOn,
    string? CourseName, decimal CourseFee, string? CourseFeeReason, DateOnly? CourseFeePaidOn, bool CoursePaid, decimal Total,
    Guid? MemberId, DateTimeOffset? OnboardingReminderSentAt,
    List<ApplicationPersonDto> Household, List<ApplicationDeclarationDto> Declarations, List<string> HouseholdHints);

/// <summary>Read side for the Präsidium: list, detail, PDF and proof.</summary>
public sealed class ApplicationQueries(VereinsDb db, IOptions<ClubOptions> club, IFileStore files, TimeProvider clock, PaymentSuggestions suggestions)
{
    public async Task<List<ApplicationListItem>> ListAsync(ApplicationStatus? status, CancellationToken ct = default)
    {
        var apps = await db.MembershipApplications.AsNoTracking().Where(a => status == null || a.Status == status)
            .OrderByDescending(a => a.SubmittedAt).ToListAsync(ct);
        var suggested = await suggestions.CountSuggestionsAsync(ct);
        var today = ClubTime.Today(clock);
        return apps.Select(a => new ApplicationListItem(a.Id, a.Status, a.FullName, a.CallSign, a.FeeCategory, a.CourseName,
            a.SubmittedAt, a.DecidedAt, AdmissionRules.ListTotal(a, today, club.Value), suggested.GetValueOrDefault(a.Id))).ToList();
    }

    public async Task<ApplicationDetailDto?> GetAsync(Guid id, CancellationToken ct = default)
    {
        if (await LoadAsync(id, ct) is not { } x) return null;
        var (a, declarations) = x;
        return new(a.Id, a.Status, a.FirstName, a.LastName, a.Email, a.Phone, a.CallSign, a.BirthDate,
            FeeRules.Age(a.BirthDate, ClubTime.Today(clock)),
            a.Street, a.PostalCode, a.City, a.FeeCategory, a.ProofStorageKey is not null,
            club.Value.FeeCategories.Any(c => c.Key == a.FeeCategory && c.RequiresProof), a.Paper,
            a.SubmittedAt, a.ConfirmedAt, a.GuardianName, a.GuardianEmail, a.GuardianConfirmedAt,
            a.DecidedAt, a.DecidedBy, a.DecidedByEmail, a.FrameworkResolution, a.InternalNote,
            a.MemberType, a.ExemptionProofUntil, a.Reference, a.FeeYear, a.MembershipFee,
            a.PaymentMailSentAt, a.PaymentReminderSentAt, a.MembershipFeePaidOn,
            a.CourseName, a.CourseFee, a.CourseFeeReason, a.CourseFeePaidOn, a.CoursePaid, a.Total, a.MemberId, a.OnboardingReminderSentAt,
            a.Household.Select(p => new ApplicationPersonDto(p.Id, p.FirstName, p.LastName, p.BirthDate, p.Email, p.Phone, p.CallSign, p.MemberId)).ToList(),
            declarations.Select(d => new ApplicationDeclarationDto(d.Kind, d.Text, d.TextVersion, d.GivenAt, d.RevokedAt)).ToList(),
            await HouseholdHintsAsync(a, ct));
    }

    /// <summary>
    /// People of the household whose own address already belongs to a member or to another application (UC-M-01). Only a hint before the
    /// decision: a member may join a family membership, and the applicant is not told who is a member.
    /// </summary>
    private async Task<List<string>> HouseholdHintsAsync(MembershipApplication a, CancellationToken ct)
    {
        var result = new List<string>();
        if (a.Status is not (ApplicationStatus.Unconfirmed or ApplicationStatus.Applied)) return result;
        foreach (var p in a.Household.Where(p => !string.IsNullOrWhiteSpace(p.Email) && !string.Equals(p.Email, a.Email, StringComparison.OrdinalIgnoreCase)))
        {
            var email = p.Email!.ToLowerInvariant();
            if (await db.Members.AsNoTracking().Where(m => m.Email.ToLower() == email && m.AnonymisedAt == null && m.Status != MemberStatus.Left && m.Status != MemberStatus.Rejected)
                .OrderBy(m => m.Number).FirstOrDefaultAsync(ct) is { } member)
                result.Add($"Die E-Mail-Adresse von {p.FirstName} {p.LastName} gehört schon zu {member.FullName}{(member.Number is { } n ? $" (Mitglied Nr. {n})" : "")}. Bitte vor der Annahme prüfen, ob es dieselbe Person ist.");
            else if (await db.MembershipApplications.AsNoTracking().AnyAsync(o => o.Id != a.Id && (o.Status == ApplicationStatus.Applied || o.Status == ApplicationStatus.Accepted)
                && (o.Email == email || o.Household.Any(h => h.Email == email)), ct))
                result.Add($"Mit der E-Mail-Adresse von {p.FirstName} {p.LastName} gibt es schon einen anderen offenen Antrag. Bitte vor der Annahme prüfen, ob es dieselbe Person ist.");
        }
        return result;
    }

    public async Task<byte[]?> PdfAsync(Guid id, CancellationToken ct = default) =>
        await LoadAsync(id, ct) is var (app, declarations) ? ApplicationPdf.Render(club.Value, app, declarations) : null;

    public async Task<(Stream Content, string ContentType, string FileName)?> ProofAsync(Guid id, CancellationToken ct = default)
    {
        var a = await db.MembershipApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (a?.ProofStorageKey is not { } key || await files.OpenAsync(key, ct) is not { } stream) return null;
        var type = a.ProofContentType is "application/pdf" or "image/jpeg" or "image/png" ? a.ProofContentType : "application/octet-stream";
        return (stream, type, "Nachweis" + Path.GetExtension(key));
    }

    /// <summary>After the admission the declarations belong to the member.</summary>
    private async Task<(MembershipApplication Application, List<Declaration> Declarations)?> LoadAsync(Guid id, CancellationToken ct)
    {
        var app = await db.MembershipApplications.AsNoTracking().Include(a => a.Household).SingleOrDefaultAsync(a => a.Id == id, ct);
        if (app is null) return null;
        var declarations = await db.Declarations.AsNoTracking()
            .Where(d => d.ApplicationId == id || (app.MemberId != null && d.MemberId == app.MemberId)).OrderBy(d => d.GivenAt).ToListAsync(ct);
        return (app, declarations.OrderBy(d => d.Kind).ToList());
    }
}
