using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

public enum SecurityCheckKind { SecurityTest, Hardening }

/// <summary>
/// A person notes when the app was last tested for security or the server checked for hardening; the app cannot see either
/// (UC-P-06). Notes stay as they are: a wrong date is corrected by a new note, and the latest note per kind counts.
/// </summary>
public sealed class SecurityCheck : IAudited, IImmutableRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public SecurityCheckKind Kind { get; set; }
    public DateOnly DoneOn { get; set; }
    [AuditRedacted] public string? Note { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public string RecordedBy { get; set; } = "";
}

public sealed record SecurityCheckInput(SecurityCheckKind Kind, DateOnly? DoneOn, string? Note);

/// <param name="ValidUntil">Twelve months after the check.</param>
/// <param name="Overdue">Never noted, or older than twelve months.</param>
public sealed record SecurityCheckDto(string Kind, string Label, DateOnly? DoneOn, DateOnly? ValidUntil, bool Overdue, string? Note, DateTimeOffset? RecordedAt, string? RecordedBy, string Message);

public static class SecurityChecks
{
    public static string Label(SecurityCheckKind kind) => kind == SecurityCheckKind.SecurityTest ? "Sicherheitstest" : "Härtungscheck";

    /// <summary>The latest note per kind, always for both kinds.</summary>
    public static async Task<List<SecurityCheckDto>> ListAsync(VereinsDb db, DateOnly today, CancellationToken ct = default)
    {
        var all = await db.SecurityChecks.AsNoTracking().ToListAsync(ct);
        return Enum.GetValues<SecurityCheckKind>().Select(k => Describe(k, all.Where(c => c.Kind == k).OrderBy(c => c.RecordedAt).ThenBy(c => c.DoneOn).LastOrDefault(), today)).ToList();
    }

    public static SecurityCheckDto Describe(SecurityCheckKind kind, SecurityCheck? last, DateOnly today)
    {
        var label = Label(kind);
        if (last is null) return new(kind.ToString(), label, null, null, true, null, null, null, $"{label}: noch nie vermerkt.");
        var until = ReviewRules.ValidUntil(last.DoneOn);
        var overdue = today > until;
        return new(kind.ToString(), label, last.DoneOn, until, overdue, last.Note, last.RecordedAt, last.RecordedBy,
            $"{label}: zuletzt am {ClubTime.Text(last.DoneOn)}, {(overdue ? $"seit {ClubTime.Text(until)} überfällig" : $"der nächste ist bis {ClubTime.Text(until)} zu machen")}.");
    }

    public static async Task<List<SecurityCheckDto>> RecordAsync(VereinsDb db, SecurityCheckInput input, string by, DateTimeOffset now, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(input.Kind)) throw new DomainException("Unbekannte Art der Prüfung.");
        var today = ClubTime.Date(now);
        if (input.DoneOn is not { } on) throw new DomainException("Das Datum fehlt.");
        if (on > today) throw new DomainException("Das Datum liegt in der Zukunft.");
        if (on < today.AddYears(-10)) throw new DomainException("Das Datum liegt mehr als zehn Jahre zurück. Bitte das Jahr prüfen.");
        db.SecurityChecks.Add(new SecurityCheck { Kind = input.Kind, DoneOn = on, Note = Input.Optional(input.Note, "Notiz", 1000), RecordedAt = now, RecordedBy = by });
        await db.SaveChangesAsync(ct);
        return await ListAsync(db, today, ct);
    }
}
