using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Tasks;

/// <summary>What the tasks hold about a person, for the GDPR export, the erasure and the anonymisation (ADR 0011, ADR 0014).</summary>
public static class TaskPersonalData
{
    /// <summary>Note and result are left out: they are free text and name other people.</summary>
    public static async Task<object> ExportAsync(VereinsDb db, Guid memberId, CancellationToken ct) =>
        (await db.Tasks.AsNoTracking().Where(t => t.ResponsibleId == memberId || t.ClosedByMemberId == memberId).OrderBy(t => t.CreatedOn).ToListAsync(ct)).Select(t => new
        {
            t.Title, responsible = t.ResponsibleId == memberId, assignedOn = t.ResponsibleId == memberId ? t.AssignedOn : (DateOnly?)null, t.DueOn, Status = t.Status.ToString(),
            t.ClosedOn, closedByYou = t.ClosedByMemberId == memberId, hasNote = t.Note is not null, hasClosingText = t.ClosingText is not null,
        }).ToList();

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
