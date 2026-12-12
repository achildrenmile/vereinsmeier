using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public sealed record OnboardingItemDto(Guid Id, OnboardingKind Kind, bool Blocked, DateTimeOffset CreatedAt, DateTimeOffset? DoneAt, string? DoneBy);

public sealed record OnboardingDto(Guid MemberId, string MemberName, string? CallSign, string? CourseName, IReadOnlyList<OnboardingItemDto> Items, LoginState Login);

/// <summary>UC-M-10: checklist after admission, ticked by hand.</summary>
public sealed class OnboardingService(VereinsDb db, LoginInvitations invitations, ICurrentActor actor, TimeProvider clock)
{
    private const int DoneVisibleDays = 30;

    public static bool IsCourse(OnboardingKind kind) => kind is OnboardingKind.CourseTelegram or OnboardingKind.CourseWebsite;

    /// <summary>Course access is granted only after the course fee is paid (UC-M-09).</summary>
    public static bool Blocked(OnboardingItem item, MembershipApplication? application) => IsCourse(item.Kind) && application?.CoursePaid != true;

    public static string Label(OnboardingKind kind, string? course) => kind switch
    {
        OnboardingKind.TelegramGroup => "Telegram-Gruppe des Vereins",
        OnboardingKind.CourseTelegram => $"Telegram-Kanal zum Kurs „{course}“",
        OnboardingKind.CourseWebsite => $"Zugang zum Kurs „{course}“ auf der Website",
        _ => kind.ToString(),
    };

    /// <summary>Members with open items, and those finished within the last 30 days.</summary>
    public async Task<List<OnboardingDto>> ListAsync(CancellationToken ct = default)
    {
        var since = clock.GetUtcNow().AddDays(-DoneVisibleDays);
        var members = await db.Members.AsNoTracking()
            .Where(m => m.Status == MemberStatus.Active && db.OnboardingItems.Any(i => i.MemberId == m.Id && (i.DoneAt == null || i.DoneAt >= since)))
            .OrderByDescending(m => m.EntryDate).ThenByDescending(m => m.Number).ToListAsync(ct);
        var ids = members.Select(m => m.Id).ToList();
        var items = (await db.OnboardingItems.AsNoTracking().Where(i => ids.Contains(i.MemberId)).ToListAsync(ct)).ToLookup(i => i.MemberId);
        var applications = (await db.MembershipApplications.AsNoTracking().Where(a => a.MemberId != null && ids.Contains(a.MemberId.Value)).ToListAsync(ct))
            .ToLookup(a => a.MemberId!.Value);
        var logins = await invitations.StatesAsync(ids, ct);
        return members.Select(m =>
        {
            var application = applications[m.Id].FirstOrDefault();
            return new OnboardingDto(m.Id, m.FullName, m.CallSign, application?.CourseName,
                items[m.Id].OrderBy(i => i.Kind).Select(i => new OnboardingItemDto(i.Id, i.Kind, Blocked(i, application), i.CreatedAt, i.DoneAt, i.DoneBy)).ToList(),
                logins[m.Id]);
        }).ToList();
    }

    public async Task DoneAsync(Guid id, CancellationToken ct = default)
    {
        var item = await FindAsync(id, ct);
        if (item.DoneAt is not null) return;
        var application = await db.MembershipApplications.AsNoTracking().FirstOrDefaultAsync(a => a.MemberId == item.MemberId, ct);
        if (Blocked(item, application)) throw new DomainException("Der Kursbeitrag ist noch nicht bezahlt. Der Punkt ist bis dahin gesperrt.");
        item.DoneAt = clock.GetUtcNow();
        item.DoneBy = actor.Name;
        await db.SaveChangesAsync(ct);
    }

    public async Task ReopenAsync(Guid id, CancellationToken ct = default)
    {
        var item = await FindAsync(id, ct);
        item.DoneAt = null;
        item.DoneBy = null;
        await db.SaveChangesAsync(ct);
    }

    private async Task<OnboardingItem> FindAsync(Guid id, CancellationToken ct) =>
        await db.OnboardingItems.FindAsync([id], ct) ?? throw new DomainException("Eintrag nicht gefunden.");
}

/// <summary>Creates the checklist during the admission and sends it to the deciding person.</summary>
public sealed class OnboardingFollowUp(VereinsDb db, PraesidiumMail mail, TimeProvider clock) : IAdmissionFollowUp
{
    public const string ListKind = "onboarding-list";

    public async Task AdmittedAsync(MembershipApplication application, IReadOnlyList<Member> members, CancellationToken ct = default)
    {
        if (members.Count == 0) return;
        var now = clock.GetUtcNow();
        var items = members.Select(m => new OnboardingItem { MemberId = m.Id, Kind = OnboardingKind.TelegramGroup, CreatedAt = now }).ToList();
        if (application.CourseName is not null)
        {
            items.Add(new OnboardingItem { MemberId = members[0].Id, Kind = OnboardingKind.CourseTelegram, CreatedAt = now });
            items.Add(new OnboardingItem { MemberId = members[0].Id, Kind = OnboardingKind.CourseWebsite, CreatedAt = now });
        }
        db.OnboardingItems.AddRange(items);

        var recipients = string.IsNullOrWhiteSpace(application.DecidedByEmail) ? await mail.DecidersAsync(ct) : [application.DecidedByEmail];
        var body = $"Hallo,\n\n{members[0].FullName} ist jetzt Mitglied. Bitte erledige noch:\n\n"
            + OnboardingText.List(members, items, application)
            + $"\nAbhaken kannst du die Punkte hier:\n{mail.Link("/onboarding")}\n\nvereinsmeier";
        foreach (var to in recipients)
            await mail.QueueAsync(to, $"Checkliste für {members[0].FullName}", body, ListKind, application.Id, ct: ct);
    }
}

internal static class OnboardingText
{
    public static string List(IEnumerable<Member> members, IReadOnlyCollection<OnboardingItem> items, MembershipApplication application)
    {
        var text = new System.Text.StringBuilder();
        foreach (var m in members)
        {
            var own = items.Where(i => i.MemberId == m.Id).OrderBy(i => i.Kind).ToList();
            if (own.Count == 0) continue;
            text.Append(m.FullName).Append(string.IsNullOrWhiteSpace(m.CallSign) ? "" : $" ({m.CallSign})").Append('\n');
            foreach (var i in own)
                text.Append("- ").Append(OnboardingService.Label(i.Kind, application.CourseName))
                    .Append(OnboardingService.Blocked(i, application) ? " (erst nach Zahlung des Kursbeitrags)" : "").Append('\n');
        }
        return text.ToString();
    }
}

/// <summary>
/// Reminds once about open items. Course items that were still blocked then get one reminder of their own after
/// the course fee is paid; the kind of the logged mail tells whether the course was already covered.
/// </summary>
public sealed class OnboardingReminderJob(VereinsDb db, PraesidiumMail mail, IOptions<ClubOptions> club, TimeProvider clock, ILogger<OnboardingReminderJob> log) : IDailyMemberJob
{
    public const string ReminderKind = "onboarding-reminder";
    public const string CourseReminderKind = "onboarding-reminder-course";
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");

    public string Name => "onboarding-reminder";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var days = club.Value.Application.OnboardingReminderDays;
        var open = await db.OnboardingItems.AsNoTracking()
            .Where(i => i.DoneAt == null && db.Members.Any(m => m.Id == i.MemberId && m.Status == MemberStatus.Active)).ToListAsync(ct);
        var ids = open.Select(i => i.MemberId).Distinct().ToList();
        var applications = await db.MembershipApplications.Include(a => a.Household)
            .Where(a => a.Status == ApplicationStatus.Completed
                && ((a.MemberId != null && ids.Contains(a.MemberId.Value)) || a.Household.Any(p => p.MemberId != null && ids.Contains(p.MemberId.Value))))
            .ToListAsync(ct);

        var reminded = 0;
        foreach (var a in applications)
        {
            var memberIds = a.Household.Select(p => p.MemberId).Prepend(a.MemberId).OfType<Guid>().ToList();
            var items = open.Where(i => memberIds.Contains(i.MemberId) && !OnboardingService.Blocked(i, a)).ToList();
            bool Old(OnboardingItem i, DateOnly? unblocked = null)
            {
                var from = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(i.CreatedAt, clock.LocalTimeZone).DateTime);
                return (unblocked > from ? unblocked.Value : from).AddDays(days) <= today;
            }
            var course = items.Where(i => OnboardingService.IsCourse(i.Kind)).ToList();
            var due = a.OnboardingReminderSentAt is null && items.Except(course).Any(i => Old(i));
            if (!due && course.Any(i => Old(i, a.CourseFeePaidOn)))
                due = !await db.SentMails.AnyAsync(s => s.RelatedId == a.Id && s.Kind == CourseReminderKind, ct);
            if (!due) continue;

            var recipients = (await mail.DecidersAsync(ct)).Prepend(a.DecidedByEmail).OfType<string>().Where(x => x.Trim() != "")
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (recipients.Count == 0)
            {
                log.LogWarning("Onboarding reminder: no address of the Präsident or the deciding person");
                continue;
            }
            var members = await db.Members.AsNoTracking().Where(m => memberIds.Contains(m.Id)).OrderBy(m => m.Number).ToListAsync(ct);
            var body = $"Hallo,\n\ndie Checkliste für {a.FullName} ist noch nicht erledigt (Mitglied seit "
                + $"{members.FirstOrDefault(m => m.Id == a.MemberId)?.EntryDate?.ToString("dd.MM.yyyy", De) ?? "kurzem"}). Offen:\n\n"
                + OnboardingText.List(members, items, a)
                + $"\nAbhaken kannst du die Punkte hier:\n{mail.Link("/onboarding")}\n\nvereinsmeier";
            foreach (var to in recipients)
                await mail.QueueAsync(to, $"Erinnerung: Checkliste für {a.FullName}", body, course.Count > 0 ? CourseReminderKind : ReminderKind, a.Id, ct: ct);
            a.OnboardingReminderSentAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
            reminded++;
        }
        return reminded;
    }
}
