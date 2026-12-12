using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

public sealed class DomainException(string message) : Exception(message);

public sealed record ApplicationInput(
    string FirstName, string LastName, string Email, string? Phone, string? CallSign, DateOnly? BirthDate,
    string? Street, string? PostalCode, string? City, string FeeCategory, bool PrivacyConsent, Guid? HouseholdHeadId, string? Website = null);

/// <param name="notifier">Sends the application notice and the welcome mail; optional so the rules can run without mail.</param>
public sealed class MemberService(VereinsDb db, TimeProvider clock, Microsoft.Extensions.Options.IOptions<ClubOptions> club, MemberNotifier? notifier = null)
{
    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    public async Task<Member> ApplyAsync(ApplicationInput input, CancellationToken ct = default)
    {
        if (!input.PrivacyConsent) throw new DomainException("Die Datenschutzerklärung muss bestätigt werden.");
        if (string.IsNullOrWhiteSpace(input.FirstName) || string.IsNullOrWhiteSpace(input.LastName))
            throw new DomainException("Vor- und Nachname sind Pflicht.");
        if (string.IsNullOrWhiteSpace(input.Email) || !input.Email.Contains('@'))
            throw new DomainException("Eine gültige E-Mail-Adresse ist Pflicht.");
        if (club.Value.FeeCategories.All(c => c.Key != input.FeeCategory))
            throw new DomainException($"Unbekannte Beitragskategorie '{input.FeeCategory}'.");
        var email = input.Email.Trim().ToLowerInvariant();
        if (await db.Members.AnyAsync(m => m.Email == email && m.Status != MemberStatus.Left && m.Status != MemberStatus.Rejected, ct))
            throw new DomainException("Für diese E-Mail-Adresse gibt es bereits einen Antrag oder eine Mitgliedschaft.");

        var member = new Member
        {
            FirstName = input.FirstName.Trim(), LastName = input.LastName.Trim(), Email = email,
            Phone = input.Phone, CallSign = input.CallSign?.Trim().ToUpperInvariant(), BirthDate = input.BirthDate,
            Street = input.Street, PostalCode = input.PostalCode, City = input.City,
            FeeCategory = input.FeeCategory, HouseholdHeadId = input.HouseholdHeadId,
            AppliedOn = Today, PrivacyConsentAt = clock.GetUtcNow(),
        };
        db.Members.Add(member);
        await db.SaveChangesAsync(ct);
        if (notifier is not null) await notifier.ApplicationReceivedAsync(member, ct);
        return member;
    }

    /// <summary>Admission needs an adopted Präsidium resolution (statutes § 6). Assigns the next member number.</summary>
    public async Task<Member> AdmitAsync(Guid memberId, Guid resolutionId, MemberType type, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var number = await MemberNumbers.NextAsync(db, ct);
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (member.Status != MemberStatus.Applied) throw new DomainException("Nur offene Anträge können aufgenommen werden.");
        var resolution = await db.Resolutions.FindAsync([resolutionId], ct) ?? throw new DomainException("Beschluss nicht gefunden.");
        if (resolution.Body != ResolutionBody.Praesidium || resolution.Outcome != ResolutionOutcome.Adopted)
            throw new DomainException("Die Aufnahme braucht einen angenommenen Präsidiumsbeschluss.");

        member.Number = number;
        member.Status = MemberStatus.Active;
        member.Type = type;
        member.EntryDate = resolution.Date;
        member.AdmissionResolutionId = resolution.Id;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (notifier is not null) await notifier.WelcomeAsync(member, ct);
        return member;
    }

    public async Task<Member> RejectAsync(Guid memberId, Guid resolutionId, CancellationToken ct = default)
    {
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (member.Status != MemberStatus.Applied) throw new DomainException("Nur offene Anträge können abgelehnt werden.");
        _ = await db.Resolutions.FindAsync([resolutionId], ct) ?? throw new DomainException("Beschluss nicht gefunden.");
        member.Status = MemberStatus.Rejected;
        member.ExitResolutionId = resolutionId;
        await db.SaveChangesAsync(ct);
        return member;
    }

    /// <summary>Voluntary exit needs no resolution; arrears and expulsion do (statutes § 9).</summary>
    public async Task<Member> ExitAsync(Guid memberId, ExitReason reason, DateOnly date, Guid? resolutionId, CancellationToken ct = default)
    {
        var member = await db.Members.FindAsync([memberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (member.Status != MemberStatus.Active) throw new DomainException("Nur aktive Mitglieder können austreten.");
        if (reason is ExitReason.Arrears or ExitReason.Expelled && resolutionId is null)
            throw new DomainException("Ein Ausschluss oder eine Beendigung wegen Rückstand braucht einen Beschluss.");
        if (resolutionId is not null)
            MemberLifecycleRules.RequireAdoptedPraesidiumResolution(await db.Resolutions.FindAsync([resolutionId.Value], ct), "Die Beendigung");
        member.Status = MemberStatus.Left;
        member.ExitReason = reason;
        member.ExitDate = date;
        member.ExitResolutionId = resolutionId;
        await db.SaveChangesAsync(ct);
        return member;
    }
}
