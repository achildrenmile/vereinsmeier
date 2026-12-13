using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

/// <param name="EndingFrom">First day on which the statutes allow ending the membership; null: the periods have not started.</param>
/// <param name="Unreached">Why the member could not be reached; null: the last reminder went out.</param>
/// <param name="NotSent">The notice itself was never sent: to be made up for by the Kassier, nothing to decide yet.</param>
public sealed record ArrearsCaseDto(Guid ClaimId, Guid MemberId, int? Number, string Name, int Year, string Reference, decimal Outstanding, DateOnly DueDate,
    DateOnly? EndingFrom, string? Unreached, bool NotSent);

/// <param name="Text">The agenda item; it is kept together with the claim, so that a payment shows there.</param>
public sealed record ArrearsAgendaSuggestion(Guid ClaimId, string Text, string Reason);

/// <summary>Claims that are still open after the reminders (UC-F-03). For the Präsidium only; it decides what happens.</summary>
public sealed class ArrearsService(VereinsDb db, TimeProvider clock, IOptions<ClubOptions> club)
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-AT");
    private DateOnly Today => ClubTime.Today(clock);

    public const string NotSentText = "Vorschreibung nicht versendet";

    /// <summary>
    /// Cases for the Präsidium: the configured days after the last reminder, or at the time that would have been
    /// if the member could not be reached. A claim whose notice was never sent shows from the day after the due date.
    /// Nobody with a pause, nobody who has left.
    /// </summary>

    public async Task<List<ArrearsCaseDto>> CasesAsync(CancellationToken ct = default)
    {
        var options = club.Value;
        var levels = Dunning.Levels(options);
        if (levels.Count == 0) return [];
        var last = levels[^1];
        var today = Today;
        var skip = await Dunning.SkipAsync(db, today, ct);
        var claims = (await db.FeeClaims.AsNoTracking().Where(c => c.Status == ClaimStatus.Open).ToListAsync(ct)).Where(c => c.Outstanding > 0 && !skip.Contains(c.MemberId)).ToList();
        var memberIds = claims.Select(c => c.MemberId).ToList();
        var members = await db.Members.AsNoTracking().Where(m => memberIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        var failed = await FailedAsync(claims.Select(c => c.Id).ToList(), ct);

        var result = new List<ArrearsCaseDto>();
        foreach (var c in claims.OrderBy(c => c.DueDate).ThenBy(c => c.Reference))
        {
            var m = members[c.MemberId];
            var noEmail = string.IsNullOrWhiteSpace(m.Email);
            if (c.NotifiedOn is null)
            {
                if (today > c.DueDate) result.Add(new(c.Id, m.Id, m.Number, m.FullName, c.Year, c.Reference, c.Outstanding, c.DueDate, null, NotSentText + (noEmail ? " (Brief)." : "."), true));
                continue;
            }
            var reminded = c.DunningLevel >= last.Level && c.LastDunningOn is not null;
            // Until when a reminder can still be on its way: the plan, or the last one that went out and the time after it.
            var planned = Dunning.After(Dunning.Start(c), last);
            var expected = reminded ? c.LastDunningOn!.Value : c.LastDunningOn is { } sent && sent.AddDays(Dunning.MinimumGapDays) > planned ? sent.AddDays(Dunning.MinimumGapDays) : planned;
            if (today < expected.AddDays(options.ArrearsReportDays)) continue;
            var unreached = failed.Contains(c.Id) ? "Die letzte E-Mail konnte nicht zugestellt werden."
                : reminded ? null
                : noEmail ? "Keine E-Mail-Adresse, und für den Erinnerungsbrief ist keine Zustellung vermerkt." : null;
            if (!reminded && unreached is null) continue;
            result.Add(new(c.Id, m.Id, m.Number, m.FullName, c.Year, c.Reference, c.Outstanding, c.DueDate, Dunning.EndingFrom(c, options), unreached, false));
        }
        return result;
    }

    /// <summary>Claims whose latest notice or reminder failed finally.</summary>
    private async Task<HashSet<Guid>> FailedAsync(List<Guid> claimIds, CancellationToken ct) =>
        (await db.SentMails.AsNoTracking().Where(s => s.RelatedId != null && claimIds.Contains(s.RelatedId.Value) && (s.Kind == "fee-notice" || s.Kind.StartsWith("dunning-")))
            .Select(s => new { s.Id, s.RelatedId, s.Error }).ToListAsync(ct))
        .GroupBy(s => s.RelatedId!.Value).Where(g => g.MaxBy(s => s.Id)!.Error is not null).Select(g => g.Key).ToHashSet();

    /// <summary>Agenda items for the next Präsidium meeting, without those that are already on the agenda of an open meeting. A notice that was never sent is nothing to decide about.</summary>
    public async Task<List<ArrearsAgendaSuggestion>> AgendaAsync(CancellationToken ct = default)
    {
        var planned = await (from a in db.MeetingAgendaClaims join m in db.Meetings on a.MeetingId equals m.Id where m.ClosedAt == null select a.ClaimId).ToListAsync(ct);
        return (await CasesAsync(ct)).Where(c => !c.NotSent && !planned.Contains(c.ClaimId)).Select(c => new ArrearsAgendaSuggestion(c.ClaimId, $"Beitragsrückstand {c.Name} ({c.Year})",
            $"{Eur(c.Outstanding)} offen. {c.Unreached ?? EndingText(c.EndingFrom)}")).ToList();
    }

    /// <summary>The facts for the reason of an ending because of arrears: every claim that is open, with its reminders.</summary>
    public async Task<string> FactsAsync(Guid memberId, CancellationToken ct = default)
    {
        var claims = (await db.FeeClaims.AsNoTracking().Where(c => c.MemberId == memberId && c.Status == ClaimStatus.Open).OrderBy(c => c.Year).ToListAsync(ct)).Where(c => c.Outstanding > 0).ToList();
        var ids = claims.Select(c => c.Id).ToList();
        var reminders = (await db.FeeReminders.AsNoTracking().Where(r => ids.Contains(r.ClaimId)).OrderBy(r => r.SentOn).ThenBy(r => r.Level).ToListAsync(ct)).ToLookup(r => r.ClaimId);
        return string.Join("\n", claims.Select(c => $"Mitgliedsbeitrag {c.Year}: {Eur(c.Outstanding)} offen, fällig am {Day(c.DueDate)}. {(c.NotifiedOn is null ? NotSentText + ". " : "")}"
            + (reminders[c.Id].Any() ? $"Erinnerungen: {string.Join(", ", reminders[c.Id].Select(r => $"{r.Label} am {Day(r.SentOn)}{(r.ByLetter ? " (Brief)" : "")}"))}." : "Es ist keine Erinnerung vermerkt.")));
    }

    public string EndingText(DateOnly? from) => from is not { } d ? "Die Frist für eine Beendigung hat noch nicht begonnen."
        : d > Today ? $"Eine Beendigung ist laut Statuten ab {Day(d)} möglich." : $"Eine Beendigung ist laut Statuten seit {Day(d)} möglich.";

    public static string Eur(decimal amount) => amount.ToString("0.00", De) + " €";
    private static string Day(DateOnly d) => d.ToString("dd.MM.yyyy", De);
}

/// <summary>Tells the whole Präsidium about open claims after the last reminder: one mail for all new cases, once per claim.</summary>
public sealed class ArrearsReportJob(VereinsDb db, ArrearsService arrears, PraesidiumMail mail, TimeProvider clock, ILogger<ArrearsReportJob> log) : IDailyMemberJob
{
    public const string Kind = "arrears-report";
    private const long Lock = 7300822;

    public string Name => "arrears-report";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Two workers at the same time: the second one waits and then sees what was sent.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({Lock})", ct);
        var cases = await arrears.CasesAsync(ct);
        var ids = cases.Select(c => c.ClaimId).ToList();
        var claims = await db.FeeClaims.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var open = cases.Where(c => c.Unreached is null && claims[c.ClaimId].ArrearsReportedAt is null).ToList();
        var notSent = cases.Where(c => c.NotSent && claims[c.ClaimId].UnreachedReportedAt is null).ToList();
        var unreached = cases.Where(c => !c.NotSent && c.Unreached is not null && claims[c.ClaimId].UnreachedReportedAt is null).ToList();
        if (open.Count + unreached.Count + notSent.Count == 0) return 0;
        var recipients = await mail.AllAsync(ct);
        if (recipients.Count == 0)
        {
            log.LogWarning("Arrears report: no member with a Präsidium function and an address");
            return 0;
        }

        string Line(ArrearsCaseDto c) => $"- {c.Name}: {ArrearsService.Eur(c.Outstanding)} offen. {arrears.EndingText(c.EndingFrom)}";
        var body = "Hallo,\n\n"
            + (open.Count == 0 ? "" : "trotz aller Erinnerungen ist der Mitgliedsbeitrag noch offen:\n\n" + string.Join("\n", open.Select(Line)) + "\n\n")
            + (unreached.Count == 0 ? "" : "Nicht erreicht, bitte persönlich klären:\n\n" + string.Join("\n", unreached.Select(c => $"{Line(c)} {c.Unreached}")) + "\n\n")
            + (open.Count + unreached.Count == 0 ? "" : "Bitte setzt das auf die Tagesordnung der nächsten Präsidiumssitzung. Nichts endet von selbst: Eine Beendigung braucht einen Beschluss in einer Sitzung.\n\n")
            + (notSent.Count == 0 ? "" : $"{ArrearsService.NotSentText}, das Zahlungsziel ist schon vorbei. Es laufen keine Fristen, und es gehen keine Erinnerungen hinaus, bis die Vorschreibung versendet ist:\n\n"
                + string.Join("\n", notSent.Select(c => $"- {c.Name}: {ArrearsService.Eur(c.Outstanding)} für {c.Year}")) + $"\n\nVorschreibungen versenden:\n{mail.Link("/beitraege?jahr=" + notSent.Min(c => c.Year))}\n\n")
            + $"Übersicht:\n{mail.Link("/")}\n\nvereinsmeier";
        foreach (var to in recipients) await mail.QueueAsync(to, open.Count + unreached.Count == 0 ? "Vorschreibungen nicht versendet" : "Offene Mitgliedsbeiträge nach der letzten Mahnung", body, Kind, ClubSettings.SingletonId, ct: ct);
        foreach (var c in open) claims[c.ClaimId].ArrearsReportedAt = clock.GetUtcNow();
        foreach (var c in unreached.Concat(notSent)) claims[c.ClaimId].UnreachedReportedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return open.Count + unreached.Count + notSent.Count;
    }
}
