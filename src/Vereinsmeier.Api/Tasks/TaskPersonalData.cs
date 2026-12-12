using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Tasks;

/// <summary>What the tasks hold about a person, for the GDPR export, the erasure and the anonymisation (ADR 0011, ADR 0014).</summary>
public static class TaskPersonalData
{
    public const string OtherPerson = "[andere Person]";

    public const string TextsOnRequest = "Zu deinen Aufgaben gibt es weitere Texte (Notiz, Ergebnis), die auch andere Personen betreffen können. Du bekommst sie auf Anfrage vom Präsidium, das sie vorher durchliest.";

    /// <summary>
    /// The tasks the member is responsible for or closed. The self-service export goes out unread, so it holds only title, dates
    /// and status and says where to get the rest. Other people the app knows are masked in them,
    /// see <see cref="MaskAsync"/>. The note belongs to the responsible person; whoever closed the task wrote the closing text.
    /// </summary>
    public static async Task<object> ExportAsync(VereinsDb db, Member member, bool withTexts, CancellationToken ct)
    {
        var id = member.Id;
        var tasks = await db.Tasks.AsNoTracking().Where(t => t.ResponsibleId == id || t.ClosedByMemberId == id).OrderBy(t => t.CreatedOn).ToListAsync(ct);
        if (tasks.Count == 0) return Array.Empty<object>();
        var mask = await MaskAsync(db, member, ct);
        if (!withTexts)
            return tasks.Select(t => new
            {
                title = mask(t.Title), responsible = t.ResponsibleId == id, assignedOn = t.ResponsibleId == id ? t.AssignedOn : (DateOnly?)null, t.DueOn, status = t.Status.ToString(),
                t.ClosedOn, closedByYou = t.ClosedByMemberId == id,
                furtherTexts = t.ClosingText is not null || t.AgendaItem is not null || (t.ResponsibleId == id && t.Note is not null) ? TextsOnRequest : null,
            }).ToList();
        return tasks.Select(t => new
        {
            title = mask(t.Title), responsible = t.ResponsibleId == id, assignedOn = t.ResponsibleId == id ? t.AssignedOn : (DateOnly?)null, t.DueOn, status = t.Status.ToString(),
            agendaItem = mask(t.AgendaItem), note = t.ResponsibleId == id ? mask(t.Note) : null, t.ClosedOn, closedByYou = t.ClosedByMemberId == id, closingText = mask(t.ClosingText),
        }).ToList();
    }

    /// <summary>
    /// Replaces other people in a free text: the names of everybody the app knows (also a first or last name on its own and the
    /// genitive), their call signs, and every address, phone number and IBAN that is not the member's own. Somebody the app
    /// does not know cannot be found; the person handling a request is told to read the texts.
    /// </summary>
    private static async Task<Func<string?, string?>> MaskAsync(VereinsDb db, Member member, CancellationToken ct)
    {
        var people = (await db.Members.AsNoTracking().Where(m => m.Id != member.Id && m.AnonymisedAt == null).Select(m => new { m.FirstName, m.LastName, m.CallSign }).ToListAsync(ct))
            .Concat(await db.MembershipApplications.AsNoTracking().Where(a => a.MemberId != member.Id).Select(a => new { a.FirstName, a.LastName, a.CallSign }).ToListAsync(ct))
            .Concat(await db.ApplicationPersons.AsNoTracking().Where(p => p.MemberId != member.Id).Select(p => new { p.FirstName, p.LastName, p.CallSign }).ToListAsync(ct)).ToList();
        var names = people.Select(p => $"{p.FirstName} {p.LastName}")
            .Concat(await db.MembershipApplications.AsNoTracking().Where(a => a.GuardianName != null).Select(a => a.GuardianName!).ToListAsync(ct))
            .Concat(await db.AuditorTerms.AsNoTracking().Where(t => t.Name != null).Select(t => t.Name!).ToListAsync(ct));
        return Masker(member, names, people.Select(p => p.CallSign).OfType<string>());
    }

    public static Func<string?, string?> Masker(Member member, IEnumerable<string> names, IEnumerable<string> callSigns)
    {
        static string[] Words(string s) => s.Split([' ', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        static Regex? Any(IEnumerable<string> words, RegexOptions options) =>
            words.Where(w => w.Trim().Length > 0).Select(w => w.Trim()).Distinct().OrderByDescending(w => w.Length).Select(Regex.Escape).ToList() is { Count: > 0 } list
                ? new($@"(?<!\w)(?:{string.Join('|', list)})(?:['’]?s)?(?!\w)", options | RegexOptions.CultureInvariant) : null;

        var all = names.Select(n => n.Trim()).Where(n => n != "" && !string.Equals(n, member.FullName, StringComparison.OrdinalIgnoreCase)).ToList();
        var own = Words(member.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var full = Any(all.Concat(callSigns.Where(c => !string.Equals(c, member.CallSign, StringComparison.OrdinalIgnoreCase))), RegexOptions.IgnoreCase);
        // Single names only as written, so "ernst" in a sentence stays. Prefixes like "von" are no names.
        var single = Any(all.SelectMany(Words).Where(w => w.Length > 2 && char.IsUpper(w[0]) && !own.Contains(w)), RegexOptions.None);
        var ownContacts = new[] { member.Email, member.Phone }.OfType<string>().Select(Compact).ToHashSet();
        return text =>
        {
            if (string.IsNullOrEmpty(text)) return text;
            text = Contact.Replace(text, m => ownContacts.Contains(Compact(m.Value)) ? m.Value : OtherPerson);
            text = full?.Replace(text, OtherPerson) ?? text;
            return single?.Replace(text, OtherPerson) ?? text;
        };
    }

    private static string Compact(string s) => Regex.Replace(s, @"[\s/()-]", "").ToLowerInvariant();

    /// <summary>Email address, IBAN, or phone number starting with + or 0.</summary>
    private static readonly Regex Contact = new(@"[^\s@<>,;:()]+@[^\s@<>,;:()]+\.\w+|\b[A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,3})?\b|(?<![\w.-])(?:\+|0)\d(?:[ /()-]*\d){5,}(?![\w.])", RegexOptions.CultureInvariant);

    public static Task<bool> InvolvedAsync(VereinsDb db, Guid memberId, CancellationToken ct) =>
        db.Tasks.AnyAsync(t => t.ResponsibleId == memberId || t.ClosedByMemberId == memberId, ct);

    /// <summary>Tasks whose texts contain one of the full names, for the person handling a request: the app cannot tell who is meant.</summary>
    public static async Task<List<string>> MentionsAsync(VereinsDb db, IEnumerable<string> names, CancellationToken ct)
    {
        var found = new Dictionary<Guid, ClubTask>();
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var t in await NamingAsync(db.Tasks.AsNoTracking(), name.Trim(), ct)) found[t.Id] = t;
        return found.Values.OrderBy(t => t.CreatedOn).Select(t => $"Aufgabe „{t.Title}“ (angelegt am {ClubTime.Text(t.CreatedOn)})").ToList();
    }

    private static async Task<List<ClubTask>> NamingAsync(IQueryable<ClubTask> tasks, string name, CancellationToken ct)
    {
        var n = name.ToLowerInvariant();
        return (await tasks.Where(t => t.Title.ToLower().Contains(n) || t.Note!.ToLower().Contains(n) || t.AgendaItem!.ToLower().Contains(n) || t.ClosingText!.ToLower().Contains(n)).ToListAsync(ct))
            .Where(t => new[] { t.Title, t.Note, t.AgendaItem, t.ClosingText }.Any(x => x is not null && Name(name).IsMatch(x))).ToList();
    }

    private static Regex Name(string name) => new($@"(?<!\w){Regex.Escape(name)}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Part of the anonymisation of a member, in the same save and before the mails and the account link are removed. The
    /// tasks stay without the person; an open one is then listed as "neu zuweisen". The full name is removed from the texts.
    /// </summary>
    public static async Task AnonymiseAsync(VereinsDb db, Guid memberId, string firstName, string lastName, string email, CancellationToken ct)
    {
        // Nobody saves a text with the name meanwhile.
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM tasks ORDER BY id FOR UPDATE", ct);
        var logins = await db.AccountLinks.AsNoTracking().Where(l => l.MemberId == memberId && l.Status == LinkStatus.Confirmed).Select(l => l.Username).ToListAsync(ct);
        foreach (var t in await db.Tasks.Where(t => t.ResponsibleId == memberId || t.ClosedByMemberId == memberId || (t.ClosedBy != null && logins.Contains(t.ClosedBy))).ToListAsync(ct))
        {
            AuditRedaction.Mark(t);
            if (t.ResponsibleId == memberId) t.ResponsibleId = null;
            if (t.ClosedByMemberId != memberId && (t.ClosedBy is null || !logins.Contains(t.ClosedBy))) continue;
            t.ClosedBy = RetentionService.AnonymisedName;
            t.ClosedByMemberId = null;
        }

        var fullName = $"{firstName} {lastName}".Trim();
        var naming = fullName == "" ? [] : await NamingAsync(db.Tasks, fullName, ct);
        foreach (var t in naming)
        {
            AuditRedaction.Mark(t);
            t.Title = Without(t.Title)!;
            t.Note = Without(t.Note);
            t.AgendaItem = Without(t.AgendaItem);
            t.ClosingText = Without(t.ClosingText);
        }
        string? Without(string? text) => text is null ? null : Name(fullName).Replace(text, RetentionService.AnonymisedName);

        // Mails to the person, also at an address the family shares, and mails with the name in the text of a task.
        var (address, greeting, ids) = (email.ToLowerInvariant(), TaskMails.Greeting(firstName), naming.Select(t => t.Id).ToList());
        var mails = await db.OutboxMails.Where(o => o.Kind != null && TaskMails.Kinds.Contains(o.Kind)
            && ((address != "" && o.To.ToLower() == address && o.Body.StartsWith(greeting)) || (o.RelatedId != null && ids.Contains(o.RelatedId.Value)))).Select(o => o.Id).ToListAsync(ct);
        foreach (var s in await db.SentMails.Where(s => s.OutboxMailId != null && mails.Contains(s.OutboxMailId.Value)).ToListAsync(ct))
            if (string.Equals(s.To, email, StringComparison.OrdinalIgnoreCase)) s.To = "";
        await db.OutboxMails.Where(o => mails.Contains(o.Id)).ExecuteDeleteAsync(ct);
    }
}
