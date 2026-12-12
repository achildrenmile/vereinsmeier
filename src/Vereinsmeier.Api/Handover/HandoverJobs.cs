using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Handover;

/// <summary>
/// Weekly reminder to the Präsidium while items are open after the real end of the function or membership. Each checklist
/// has its own transaction: it holds the lock, judges again, queues the mail and stores the day in one save, so two workers
/// or a restart send nothing twice. The mail names nobody, because mails stay in mailboxes.
/// </summary>
public sealed class HandoverReminderJob(IServiceScopeFactory scopes, TimeProvider clock, ILogger<HandoverReminderJob> log) : IDailyMemberJob
{
    public const string Kind = "handover-reminder";

    public string Name => "handover-reminder";

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        List<Guid> ids;
        await using (var scope = scopes.CreateAsyncScope())
            ids = await scope.ServiceProvider.GetRequiredService<VereinsDb>().HandoverChecklists.AsNoTracking()
                .Where(c => c.Status == HandoverStatus.Open).Select(c => c.Id).ToListAsync(ct);
        var sent = 0;
        foreach (var id in ids)
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (await RemindAsync(scope.ServiceProvider, id, ct)) sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Handover reminder for one checklist failed");
            }
        return sent;
    }

    private async Task<bool> RemindAsync(IServiceProvider sp, Guid id, CancellationToken ct)
    {
        var db = sp.GetRequiredService<VereinsDb>();
        var mail = sp.GetRequiredService<PraesidiumMail>();
        var options = sp.GetRequiredService<IOptions<ClubOptions>>().Value.Handover;
        var today = ClubTime.Today(clock);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await HandoverService.LockAsync(db, ct);
        var c = await db.HandoverChecklists.Include(x => x.Items).AsSplitQuery().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c is null || c.Status != HandoverStatus.Open) return false;
        DateOnly? termEnd = c.OfficeTermId is { } t ? await db.OfficeTerms.Where(x => x.Id == t).Select(x => x.EndedOn).FirstOrDefaultAsync(ct) : null;
        var open = c.Items.Count(i => i.DoneOn is null && string.IsNullOrWhiteSpace(i.Note));
        // Loans and roles that were handled elsewhere are done, so they do not count.
        open -= await DerivedDoneAsync(db, c, ct);
        if (!HandoverRules.ReminderDue(c, HandoverRules.EffectiveEnd(c, termEnd), open, today, options.ReminderDays)) return false;
        var own = c.MemberId is { } mid ? await db.Members.Where(m => m.Id == mid).Select(m => m.Email).FirstOrDefaultAsync(ct) : null;
        var recipients = (await mail.AllAsync(ct)).Where(a => !string.Equals(a, own, StringComparison.OrdinalIgnoreCase)).ToList();
        if (recipients.Count == 0)
        {
            log.LogWarning("Handover reminder: no member with a Präsidium function and an address");
            return false;
        }
        var body = $"Hallo,\n\neine Übergabe hat nach dem Ende der Funktion oder Mitgliedschaft noch {open} offene{(open == 1 ? "n Punkt" : " Punkte")}.\n\n"
            + "vereinsmeier entzieht nichts selbst. Bitte erledigt die Punkte bei der Bank, bei den Anbietern und im Anmeldedienst, hakt sie ab oder vermerkt, warum sie nicht übergeben werden können.\n\n"
            + $"Übergabe:\n{mail.Link("/uebergabe")}\n\nvereinsmeier";
        foreach (var to in recipients) await mail.QueueAsync(to, "Erinnerung: Übergabe offen", body, Kind, c.Id, ct: ct);
        c.LastReminderOn = today;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private static async Task<int> DerivedDoneAsync(VereinsDb db, HandoverChecklist c, CancellationToken ct)
    {
        var pending = c.Items.Where(i => i.DoneOn is null && string.IsNullOrWhiteSpace(i.Note) && i.SourceId is not null).ToList();
        var loans = pending.Where(i => i.Kind == HandoverItemKind.Loan).Select(i => i.SourceId!.Value).ToList();
        var terms = pending.Where(i => i.Kind == HandoverItemKind.Role).Select(i => i.SourceId!.Value).ToList();
        return await db.Loans.CountAsync(l => loans.Contains(l.Id) && l.ReturnedOn != null, ct)
            + await db.OfficeTerms.CountAsync(t => terms.Contains(t.Id) && t.RoleWithdrawnAt != null && (t.RoleGrantedAt == null || t.RoleWithdrawnAt >= t.RoleGrantedAt), ct);
    }
}

/// <summary>Deletes closed checklists after the configured time (default 36 months), with the mails that belong to them.</summary>
public sealed class HandoverRetentionJob(VereinsDb db, IOptions<ClubOptions> club, TimeProvider clock) : IDailyMemberJob
{
    public string Name => "handover-retention";

    public static DateOnly DeleteOn(HandoverChecklist c, HandoverOptions o) => c.ClosedOn!.Value.AddMonths(Math.Max(1, o.RetentionMonths));

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await HandoverService.LockAsync(db, ct);
        var due = (await db.HandoverChecklists.Include(c => c.Items).AsSplitQuery().Where(c => c.Status == HandoverStatus.Closed && c.ClosedOn != null).ToListAsync(ct))
            .Where(c => DeleteOn(c, club.Value.Handover) <= today).ToList();
        if (due.Count == 0) return 0;
        var ids = due.Select(c => c.Id).ToList();
        await db.OutboxMails.Where(o => o.RelatedId != null && ids.Contains(o.RelatedId.Value)).ExecuteDeleteAsync(ct);
        foreach (var c in due)
        {
            AuditRedaction.Mark(c);
            foreach (var i in c.Items) AuditRedaction.Mark(i);
        }
        db.HandoverChecklists.RemoveRange(due);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return due.Count;
    }
}
