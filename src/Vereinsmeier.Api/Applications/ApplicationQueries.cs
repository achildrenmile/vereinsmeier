using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Fees;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public sealed record FormCategoryDto(string Key, string Label, decimal Amount, int? MaxAge, bool RequiresProof);
public sealed record FormDeclarationDto(DeclarationKind Kind, string Text, bool Required, string? Url);
public sealed record FormCourseDto(string Name, decimal Fee, DateOnly? StartsOn);
public sealed record FormDto(List<FormCategoryDto> FeeCategories, List<FormDeclarationDto> Declarations, string TextVersion, FormCourseDto? Course)
{
    public static FormDto From(ClubOptions club)
    {
        var o = club.Application;
        return new(
            club.FeeCategories.Select(c => new FormCategoryDto(c.Key, c.Label, c.Amount, c.MaxAge, c.RequiresProof)).ToList(),
            [
                new(DeclarationKind.Statutes, o.StatutesText, true, o.StatutesUrl),
                new(DeclarationKind.Privacy, o.PrivacyText, true, o.PrivacyUrl),
                new(DeclarationKind.Photo, o.PhotoText, false, null),
            ],
            o.TextVersion,
            club.Course is { } c ? new(c.Name, c.Fee, c.StartsOn) : null);
    }
}

public sealed record ApplicationListItem(Guid Id, ApplicationStatus Status, string Name, string? CallSign, string FeeCategory, string? CourseName,
    DateTimeOffset SubmittedAt, DateTimeOffset? DecidedAt, decimal Total, int SuggestedPayments);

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
    List<ApplicationPersonDto> Household, List<ApplicationDeclarationDto> Declarations);

/// <summary>Read side for the Präsidium: list, detail, PDF and proof.</summary>
public sealed class ApplicationQueries(VereinsDb db, IOptions<ClubOptions> club, IFileStore files, TimeProvider clock)
{
    public async Task<List<ApplicationListItem>> ListAsync(ApplicationStatus? status, CancellationToken ct = default)
    {
        var apps = await db.MembershipApplications.AsNoTracking().Where(a => status == null || a.Status == status)
            .OrderByDescending(a => a.SubmittedAt).ToListAsync(ct);
        var open = apps.Any(a => AmountDue(a) > 0)
            ? await db.BankTransactions.AsNoTracking()
                .Where(t => t.Amount > 0 && t.MatchedClaimId == null && t.MatchedApplicationId == null && !t.Ignored).ToListAsync(ct)
            : [];
        return apps.Select(a => new ApplicationListItem(a.Id, a.Status, a.FullName, a.CallSign, a.FeeCategory, a.CourseName,
            a.SubmittedAt, a.DecidedAt, a.Total, open.Count(t => IsSuggested(a, t)))).ToList();
    }

    public async Task<ApplicationDetailDto?> GetAsync(Guid id, CancellationToken ct = default)
    {
        if (await LoadAsync(id, ct) is not { } x) return null;
        var (a, declarations) = x;
        return new(a.Id, a.Status, a.FirstName, a.LastName, a.Email, a.Phone, a.CallSign, a.BirthDate,
            FeeRules.Age(a.BirthDate, DateOnly.FromDateTime(clock.GetLocalNow().DateTime)),
            a.Street, a.PostalCode, a.City, a.FeeCategory, a.ProofStorageKey is not null,
            club.Value.FeeCategories.Any(c => c.Key == a.FeeCategory && c.RequiresProof), a.Paper,
            a.SubmittedAt, a.ConfirmedAt, a.GuardianName, a.GuardianEmail, a.GuardianConfirmedAt,
            a.DecidedAt, a.DecidedBy, a.DecidedByEmail, a.FrameworkResolution, a.InternalNote,
            a.MemberType, a.ExemptionProofUntil, a.Reference, a.FeeYear, a.MembershipFee,
            a.PaymentMailSentAt, a.PaymentReminderSentAt, a.MembershipFeePaidOn,
            a.CourseName, a.CourseFee, a.CourseFeeReason, a.CourseFeePaidOn, a.CoursePaid, a.Total, a.MemberId, a.OnboardingReminderSentAt,
            a.Household.Select(p => new ApplicationPersonDto(p.Id, p.FirstName, p.LastName, p.BirthDate, p.Email, p.Phone, p.CallSign, p.MemberId)).ToList(),
            declarations.Select(d => new ApplicationDeclarationDto(d.Kind, d.Text, d.TextVersion, d.GivenAt, d.RevokedAt)).ToList());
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

    private static decimal AmountDue(MembershipApplication a) => a.Status switch
    {
        ApplicationStatus.Accepted => a.Total,
        ApplicationStatus.Completed when a.CourseName is not null && !a.CoursePaid => a.CourseFee,
        _ => 0,
    };

    /// <summary>Same rule as <see cref="PaymentMatcher"/>: the payment reference, or the exact amount together with the last name.</summary>
    public static bool IsSuggested(MembershipApplication a, BankTransaction t)
    {
        var due = AmountDue(a);
        if (due <= 0) return false;
        var text = FeeRules.Normalize(t.RemittanceInfo);
        if (a.Reference is not null && text.Contains(FeeRules.Normalize(a.Reference))) return true;
        var name = FeeRules.Normalize(a.LastName);
        return t.Amount == due && name.Length > 1 && (FeeRules.Normalize(t.CounterpartyName) + " " + text).Contains(name);
    }
}
