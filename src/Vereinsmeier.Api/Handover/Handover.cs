using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Handover;

public enum EntrustedKind { BankAuthority, Account, Domain, Key, Device, Document, SocialMedia, ChatGroup, Other }

/// <summary>
/// Something the club entrusts to people (UC-G-03): who holds it, who stands in, where the access is kept. It never holds a
/// password, PIN or recovery code; there is no field for them and <see cref="HandoverRules.RejectSecrets"/> refuses what looks like one.
/// </summary>
public sealed class EntrustedEntry : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public EntrustedKind Kind { get; set; }
    public string Name { get; set; } = "";
    public List<Guid> HolderIds { get; set; } = [];
    public Guid? DeputyId { get; set; }
    /// <summary>Where the access is kept, e.g. "Passwortmanager des Vereins". Never the secret itself.</summary>
    [AuditRedacted] public string KeptAt { get; set; } = "";
    /// <summary>An important access with a single holder is a warning.</summary>
    public bool Important { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

public enum HandoverReason { FunctionEnded, ResignationDeclared, MemberLeft, Manual }

public enum HandoverStatus { Open, Closed }

/// <summary>The handover of one person, started by a person of the Präsidium and closed by another one.</summary>
public sealed class HandoverChecklist : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>The departing person; null after the member was anonymised.</summary>
    public Guid? MemberId { get; set; }
    public HandoverReason Reason { get; set; }
    public Guid? OfficeTermId { get; set; }
    /// <summary>All functions the list covers, separated by a comma; that of <see cref="OfficeTermId"/> comes first.</summary>
    public string? Function { get; set; }
    /// <summary>The real end of the function or membership if it is known when the list is started; otherwise it is read from the term.</summary>
    public DateOnly? EndsOn { get; set; }
    public DateOnly StartedOn { get; set; }
    public string StartedBy { get; set; } = "";
    public HandoverStatus Status { get; set; }
    public DateOnly? ClosedOn { get; set; }
    public string? ClosedBy { get; set; }
    public Guid? ClosedByMemberId { get; set; }
    /// <summary>The day the weekly reminder was served last; saved together with the mail.</summary>
    public DateOnly? LastReminderOn { get; set; }
    public List<HandoverItem> Items { get; set; } = [];
}

/// <summary>Where an item comes from. Loans and tasks stay in their own module and are only shown here.</summary>
public enum HandoverItemKind { Entry, Loan, Task, Role, Standard, Manual }

public sealed class HandoverItem : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ChecklistId { get; set; }
    public int Sort { get; set; }
    public HandoverItemKind Kind { get; set; }
    /// <summary>Entry, loan, task or term the item was made from.</summary>
    public Guid? SourceId { get; set; }
    [AuditRedacted] public string Title { get; set; } = "";
    /// <summary>What the person has to do outside the app, e.g. at the bank or at the provider.</summary>
    [AuditRedacted] public string? Hint { get; set; }
    public Guid? SuccessorId { get; set; }
    /// <summary>The real day, set by the server; never chosen.</summary>
    public DateOnly? DoneOn { get; set; }
    public string? DoneBy { get; set; }
    /// <summary>Why an item cannot be handed over. May name people, so the audit log does not keep the text.</summary>
    [AuditRedacted] public string? Note { get; set; }
}

public sealed class StandardHandoverItem
{
    public string Text { get; set; } = "";
    /// <summary>Only for people with this function; empty: for everybody.</summary>
    public string? Function { get; set; }
}

/// <summary>Settings of the handover (UC-G-03). Stored as JSON in the club settings.</summary>
public sealed class HandoverOptions
{
    /// <summary>Closed checklists are deleted after this time.</summary>
    public int RetentionMonths { get; set; } = 36;
    /// <summary>While items are open after the real end, the Präsidium is reminded this often.</summary>
    public int ReminderDays { get; set; } = 7;
    /// <summary>A function that ended or a member who left is suggested for this long.</summary>
    public int SuggestMonths { get; set; } = 6;
    public List<StandardHandoverItem> StandardItems { get; set; } =
    [
        new() { Text = "Unterlagen und Dokumente des Vereins übergeben" },
        new() { Text = "Schlüssel, Zugangskarten und Geräte des Vereins zurückgeben" },
        new() { Text = "Zugang zu E-Mail-Postfächern, Chatgruppen und Konten des Vereins an die Nachfolge übergeben oder beenden" },
    ];

    public static List<string> Validate(HandoverOptions o)
    {
        var errors = new List<string>();
        if (o.RetentionMonths is < 1 or > 120) errors.Add("Abgeschlossene Übergaben müssen nach 1 bis 120 Monaten gelöscht werden.");
        if (o.ReminderDays is < 1 or > 60) errors.Add("Die Erinnerung an eine offene Übergabe muss zwischen 1 und 60 Tagen liegen.");
        if (o.SuggestMonths is < 1 or > 36) errors.Add("Eine Übergabe wird für 1 bis 36 Monate nach dem Ende vorgeschlagen.");
        var items = o.StandardItems ?? [];
        if (items.Count > 50) errors.Add("Die Standardliste hat höchstens 50 Punkte.");
        if (items.Any(i => string.IsNullOrWhiteSpace(i.Text) || i.Text.Trim().Length > 200)) errors.Add("Jeder Punkt der Standardliste braucht einen Text mit höchstens 200 Zeichen.");
        if (items.Any(i => i.Function is { Length: > 100 })) errors.Add("Die Funktion bei einem Punkt der Standardliste ist zu lang.");
        foreach (var i in items.Where(i => !string.IsNullOrWhiteSpace(i.Text))) if (HandoverRules.LooksLikeSecret(i.Text)) errors.Add(HandoverRules.SecretMessage);
        return errors.Distinct().ToList();
    }

    public static HandoverOptions Clean(HandoverOptions o) => new()
    {
        RetentionMonths = o.RetentionMonths, ReminderDays = o.ReminderDays, SuggestMonths = o.SuggestMonths,
        StandardItems = (o.StandardItems ?? []).Select(i => new StandardHandoverItem { Text = i.Text.Trim(), Function = string.IsNullOrWhiteSpace(i.Function) ? null : i.Function.Trim() }).ToList(),
    };
}

/// <summary>Pure rules of the handover.</summary>
public static partial class HandoverRules
{
    public const int WeeklyDays = 7;
    public const string SecretMessage = "Bitte keine Passwörter, PINs oder Wiederherstellungscodes eintragen. Nenne nur, wo der Zugang verwahrt wird, zum Beispiel „Passwortmanager des Vereins“.";

    // A word that names a secret. "Passwortmanager" and "Passwort-Liste" are no keyword: they continue as one word.
    [GeneratedRegex(@"(?<![\p{L}\d])(passw[oö]rt(?:er|e)?|kennw[oö]rt(?:er|e)?|password|passwd|pw|pin|puk|tan|recovery(?:[- ]?codes?)?|wiederherstellungs\p{L}*|backup-?codes?|geheimzahl|zugangscodes?)(?![\p{L}\d]|-\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretWord();

    [GeneratedRegex(@"^[\s:=\-–—,;.]*(?:(?:ist|lautet|is)(?![\p{L}\d])[\s:=\-–—,;.]*)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Separator();

    // What may follow the word: nothing, another word of the list, or a place ("PIN: im Tresor des Vereinsheims").
    [GeneratedRegex(@"^(?:und|oder|sowie|bzw|&|/|im|in|am|an|auf|bei|beim|vom|von|aus|liegt|liegen|verwahrt|hinterlegt|gespeichert|siehe|steht|stehen|beim|nicht|keine?|werden|wird)(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlaceOrLink();

    /// <summary>
    /// "Passwort: abc", "Passwort geheim123", "PW - abc", "PIN 4711": a word for a secret followed by something that is not a place.
    /// "PIN: im Tresor des Vereinsheims" is fine. This is a safety net next to the missing field, not a guarantee.
    /// </summary>
    public static bool LooksLikeSecret(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (Match m in SecretWord().Matches(text))
        {
            var rest = text[(m.Index + m.Length)..];
            rest = rest[Separator().Match(rest).Length..];
            if (rest.Length == 0 || PlaceOrLink().IsMatch(rest) || SecretWord().Match(rest) is { Success: true, Index: 0 }) continue;
            return true;
        }
        return false;
    }

    public static void RejectSecrets(params string?[] texts)
    {
        if (texts.Any(LooksLikeSecret)) throw new DomainException(SecretMessage);
    }

    /// <summary>Fewer than two holders: the access is lost with one person.</summary>
    public static bool SingleHolder(EntrustedEntry e) => e.HolderIds.Distinct().Count() < 2;

    /// <summary>The term ended or was resigned from by the day, or it ends on the same day as the other one.</summary>
    public static bool EndsTogether(OfficeTerm t, DateOnly? otherEnd, DateOnly day) =>
        t.EndedOn <= day || t.ResignationReceivedOn <= day || (t.EndedOn is not null && t.EndedOn == otherEnd);

    /// <summary>
    /// The checklist was started for this term, or for another one of the person that ended together with it. A later term
    /// with the same function is not covered.
    /// </summary>
    /// <param name="end">End of the term the checklist is tied to.</param>
    public static bool Covers(HandoverChecklist c, OfficeTerm t, DateOnly? end) => c.OfficeTermId is { } id
        && (id == t.Id || (c.MemberId == t.MemberId && OfficeFunctions.Has(c.Function, t.Function) && EndsTogether(t, end, c.StartedOn)));

    /// <summary>
    /// Terms that ended since the day or were resigned from, and that no checklist covers yet; the earliest end first.
    /// A re-election ends one term and starts the next one on the same day: nothing to hand over.
    /// </summary>
    public static List<OfficeTerm> EndingTerms(IReadOnlyCollection<OfficeTerm> terms, IReadOnlyCollection<HandoverChecklist> lists, DateOnly since) => terms
        .Where(t => t.EndedOn is { } end ? end >= since && !terms.Any(o => o.Id != t.Id && o.MemberId == t.MemberId && OfficeFunctions.Same(o.Function, t.Function) && OfficeRules.HoldsOn(o, end))
            : t.ResignationReceivedOn is not null)
        .Where(t => !lists.Any(c => Covers(c, t, terms.FirstOrDefault(x => x.Id == c.OfficeTermId)?.EndedOn)))
        .OrderBy(t => t.EndedOn ?? DateOnly.MaxValue).ThenBy(t => t.StartsOn).ThenBy(t => t.Function, StringComparer.Ordinal).ToList();

    /// <summary>The term with the others that end together with it: they share one checklist.</summary>
    public static List<OfficeTerm> Together(OfficeTerm first, IEnumerable<OfficeTerm> ending, DateOnly today) =>
        first.EndedOn is null && first.ResignationReceivedOn is null ? [first] : [first, .. ending.Where(t => t.Id != first.Id && EndsTogether(t, first.EndedOn, today))];

    public static string? FunctionsOf(IEnumerable<OfficeTerm> terms) => OfficeFunctions.Join(terms.Select(t => t.Function).Distinct(StringComparer.OrdinalIgnoreCase));

    /// <summary>The last day on which the checklist can be about "after the real end": the end itself counts as the first day.</summary>
    public static DateOnly? EffectiveEnd(HandoverChecklist c, DateOnly? termEnded) => c.EndsOn ?? termEnded
        ?? (c.Reason is HandoverReason.Manual or HandoverReason.MemberLeft ? c.StartedOn : null);

    /// <summary>
    /// A weekly reminder is due while items are open after the real end and none was sent in the last <paramref name="days"/> days.
    /// After a pause only one is due, never one per missed week.
    /// </summary>
    public static bool ReminderDue(HandoverChecklist c, DateOnly? end, int openItems, DateOnly today, int days) =>
        c.Status == HandoverStatus.Open && openItems > 0 && end is { } e && e <= today
        && (c.LastReminderOn is not { } last || today >= last.AddDays(Math.Max(1, days)));
}

public static class HandoverMapping
{
    public static void AddHandover(this ModelBuilder b)
    {
        b.Entity<EntrustedEntry>(e =>
        {
            e.Property(x => x.Kind).HasConversion<string>();
        });
        b.Entity<HandoverChecklist>(e =>
        {
            e.HasIndex(c => c.OfficeTermId);
            // One open checklist per person.
            e.HasIndex(c => c.MemberId).IsUnique().HasFilter("status = 'Open'").HasDatabaseName("ix_handover_checklists_open_member");
            e.Property(c => c.Reason).HasConversion<string>();
            e.Property(c => c.Status).HasConversion<string>();
            e.HasMany(c => c.Items).WithOne().HasForeignKey(i => i.ChecklistId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<HandoverItem>(e =>
        {
            e.HasIndex(i => i.ChecklistId);
            e.Property(i => i.Kind).HasConversion<string>();
        });
    }
}
