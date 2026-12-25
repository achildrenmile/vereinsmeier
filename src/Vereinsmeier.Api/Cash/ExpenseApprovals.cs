using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Offices;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Cash;

/// <summary>Who has to stand behind an expense above the limit (UC-K-02).</summary>
public sealed class ExpenseApprovalOptions
{
    /// <summary>
    /// Functions that the person who entered the expense and the persons who approve it must cover together, each person
    /// one. Written as the role of the function in the office settings. Empty: the Präsident and one Vizepräsident.
    /// </summary>
    public List<string> RequiredFunctions { get; set; } = [];

    public IReadOnlyList<string> Required()
    {
        if (RequiredFunctions.Count == 0) return [Roles.Praesident, Roles.Vizepraesident];
        return RequiredFunctions.All(ExpenseApprovalRules.Functions.Contains) ? RequiredFunctions
            : throw new DomainException("Die Einstellung „Club:ExpenseApproval:RequiredFunctions“ enthält eine unbekannte Funktion.");
    }
}

/// <summary>One person's approval of an expense. Function, account and time are those of that moment and never change.</summary>
public sealed class ExpenseApproval : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EntryId { get; set; }
    /// <summary>See <see cref="CashEntry.ApprovalRound"/>.</summary>
    public int Round { get; set; }
    /// <summary>From the term of that day, written as the role of the function, e.g. "praesident".</summary>
    public string Function { get; set; } = "";
    /// <summary>The member the account was linked to.</summary>
    public Guid MemberId { get; set; }
    /// <summary>Account id from the login (sub).</summary>
    [AuditRedacted]
    public string Account { get; set; } = "";
    public string By { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

public static class ExpenseApprovalRules
{
    /// <summary>Functions that can approve, the higher one first: with several terms it is the one that counts.</summary>
    public static readonly IReadOnlyList<string> Functions = [Roles.Praesident, Roles.Vizepraesident];

    public static string? FunctionOf(Func<string, bool> holds) => Functions.FirstOrDefault(holds);

    public static string Label(string function) => function == Roles.Praesident ? "Präsident" : "Vizepräsident";

    /// <summary>What is still missing once everybody in <paramref name="present"/> has been counted; each person covers one function.</summary>
    public static List<string> Missing(IEnumerable<string> required, IEnumerable<string?> present)
    {
        var missing = required.ToList();
        foreach (var f in present) if (f is not null) missing.Remove(f);
        return missing;
    }

    /// <summary>Exactly the limit needs no approval.</summary>
    public static bool AboveLimit(decimal amount, decimal limit) => amount < 0 && -amount > limit;
}

public sealed record ApprovalPersonDto(string Function, string By, DateTimeOffset At);

/// <param name="State">"Approval": a draft that waits; "Review": booked by the bank import, to be checked afterwards; "Void": the line is to be voided; "Done".</param>
/// <param name="EnteredAs">Function of the person who entered it, if it counts.</param>
/// <param name="Missing">Plain text: whose approval is missing.</param>
/// <param name="CategoryChanged">The approvals are needed again because the category was changed; EnteredBy is the person who changed it.</param>
/// <param name="CanState">The signed-in person entered this draft without a recorded function and can add their own now.</param>
public sealed record ApprovalDto(Guid EntryId, DateOnly Date, decimal Amount, string? Counterparty, string Text, string State, string EnteredBy, string? EnteredAs,
    List<ApprovalPersonDto> Approvals, string? Missing, bool CanApprove, bool CanState, bool CategoryChanged, string? VoidReason = null);

/// <param name="Notice">Why the signed-in person cannot approve anything at the moment; only of interest to the Präsidium.</param>
public sealed record ApprovalsDto(string? Notice, List<ApprovalDto> Items);

/// <summary>
/// Approval of expenses above the limit by the Präsident together with one Vizepräsident, and the later check of bank
/// debits above the limit. The person who entered the expense covers their own function, but never approves it. After a
/// change from or to a transfer this is the person who made the change, and the approvals start again.
/// Functions come from the terms of that day through the confirmed account link, not from the login role.
/// </summary>
public sealed class ExpenseApprovalService(VereinsDb db, ICurrentActor actor, TimeProvider clock, IOptions<ClubOptions> club)
{
    private string Account => actor.Account ?? actor.Name;

    private sealed record Person(Guid? MemberId, string? Function, string? Notice);

    private async Task<Person> MeAsync(CancellationToken ct)
    {
        var holder = await OfficeHolder.FindAsync(db, club.Value.Offices, actor.Account, ClubTime.Today(clock), ct);
        var function = ExpenseApprovalRules.FunctionOf(holder.Functions.Contains);
        return new(holder.MemberId, function, function is not null ? null
            : "Du kannst gerade keine Ausgaben freigeben. " + (holder.Notice ?? "Freigeben können nur der Präsident und die Vizepräsidenten."));
    }

    /// <summary>The person whose step waits for approval: who changed the category, else who entered the expense.</summary>
    private sealed record Starter(string By, string? Account, Guid? MemberId, string? Function);

    private static Starter StarterOf(CashEntry e) => e.VoidPending ? new(e.VoidedBy!, e.VoidedByAccount, e.VoidedByMemberId, e.VoidedByFunction)
        : e.CategoryChangedBy is { } by
        ? new(by, e.CategoryChangedByAccount, e.CategoryChangedByMemberId, e.CategoryChangedByFunction)
        : new(e.CreatedBy, e.CreatedByAccount, e.CreatedByMemberId, e.CreatedByFunction);

    /// <summary>By member, so a second account of the same person changes nothing, else by account; entries from before accounts were stored by user name.</summary>
    private bool IsStarter(CashEntry e, Person me)
    {
        var s = StarterOf(e);
        return (s.MemberId is { } member && member == me.MemberId) || (s.Account is { } account ? account == Account : string.Equals(s.By, actor.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool LacksFunction(CashEntry e) => e.Status == EntryStatus.Draft && !e.VoidPending && StarterOf(e).Function is null;

    private bool HasApproved(ExpenseApproval a, Person me) => a.Account == Account || a.MemberId == me.MemberId;

    private List<string> Missing(CashEntry e, IReadOnlyCollection<ExpenseApproval> approvals) =>
        ExpenseApprovalRules.Missing(club.Value.ExpenseApproval.Required(), approvals.Select(a => (string?)a.Function).Prepend(StarterOf(e).Function));

    /// <summary>Empty once the rule is met. One other person is needed in any case.</summary>
    private string? MissingText(CashEntry e, IReadOnlyCollection<ExpenseApproval> approvals)
    {
        var missing = Missing(e, approvals);
        if (missing.Count == 0) return approvals.Count > 0 ? null : "eine zweite Person aus dem Präsidium";
        return string.Join(" und ", missing.Select(f => f == Roles.Praesident ? "der Präsident" : "ein Vizepräsident"));
    }

    /// <summary>Approves a draft or confirms a bank debit, whichever the entry waits for.</summary>
    public async Task<CashEntry> ApproveAsync(Guid entryId, CancellationToken ct = default)
    {
        var me = await MeAsync(ct);
        if (me is not { Function: { } function, MemberId: { } member }) throw new DomainException(me.Notice!);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await BookingLock.SharedAsync(db, ct);
        var (e, approvals) = await LoadAsync(entryId, ct);
        if (IsStarter(e, me)) throw new DomainException($"Vier-Augen-Prinzip: {(e.VoidPending ? "Den eigenen Storno" : e.CategoryChangedBy is null ? "Die eigene Buchung" : "Die eigene Änderung der Kategorie")} kannst du nicht selbst freigeben.");
        if (approvals.Any(a => HasApproved(a, me))) throw new DomainException("Du hast diese Buchung bereits freigegeben. Es fehlt noch: " + MissingText(e, approvals) + ".");
        var missing = Missing(e, approvals);
        if (missing.Count > 0 && !missing.Contains(function)) throw new DomainException($"Deine Freigabe ist hier nicht nötig. Es fehlt noch: {MissingText(e, approvals)}.");

        var approval = new ExpenseApproval { EntryId = e.Id, Round = e.CurrentRound, Function = function, MemberId = member, Account = Account, By = actor.Name, At = clock.GetUtcNow() };
        db.ExpenseApprovals.Add(approval);
        approvals.Add(approval);
        if (MissingText(e, approvals) is null)
        {
            if (e.VoidPending) await EntryVoids.ApplyAsync(db, e, clock.GetUtcNow(), ct);
            else if (e.Status == EntryStatus.Draft) (e.Status, e.ApprovedBy) = (EntryStatus.Approved, actor.Name);
            e.ReviewPending = false;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return e;
    }

    /// <summary>
    /// For a draft without a function, entered before functions were recorded or before link and term were in order: the
    /// person who entered it adds the own function. This is no approval. Without it, an expense entered by the only
    /// Präsident could never be approved.
    /// </summary>
    public async Task<CashEntry> StateFunctionAsync(Guid entryId, CancellationToken ct = default)
    {
        var me = await MeAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await BookingLock.SharedAsync(db, ct);
        var (e, _) = await LoadAsync(entryId, ct);
        if (!LacksFunction(e) || !IsStarter(e, me)) throw new DomainException("Das geht nur bei einem eigenen Entwurf, zu dem noch keine Funktion gespeichert ist.");
        if (me.Function is null) throw new DomainException(me.Notice!);
        if (e.CategoryChangedBy is null) (e.CreatedByAccount, e.CreatedByMemberId, e.CreatedByFunction) = (Account, me.MemberId, me.Function);
        else (e.CategoryChangedByAccount, e.CategoryChangedByMemberId, e.CategoryChangedByFunction) = (Account, me.MemberId, me.Function);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return e;
    }

    private async Task<(CashEntry Entry, List<ExpenseApproval> Approvals)> LoadAsync(Guid entryId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM cash_entries WHERE id = {entryId} FOR UPDATE", ct);
        var e = await db.CashEntries.FindAsync([entryId], ct) ?? throw new DomainException("Buchung nicht gefunden.");
        await db.Entry(e).ReloadAsync(ct);
        if (e.Status == EntryStatus.Voided) throw new DomainException("Diese Buchung ist storniert.");
        if (e.Status == EntryStatus.Approved && !e.ReviewPending && !e.VoidPending) throw new DomainException("Buchung ist bereits freigegeben.");
        // A confirmation changes nothing in the accounts, so it stays possible after the year was closed.
        if ((e.Status == EntryStatus.Draft || e.VoidPending) && await ReceiptLinks.ClosedAsync(db, e.Date.Year, ct))
            throw new DomainException($"Das Jahr {e.Date.Year} ist abgeschlossen und kann nicht mehr geändert werden.");
        return (e, await db.ExpenseApprovals.Where(a => a.EntryId == entryId && a.Round == e.CurrentRound).ToListAsync(ct));
    }

    /// <summary>Without a year everything that is open; with a year also what is done.</summary>
    public async Task<ApprovalsDto> ListAsync(int? year, CancellationToken ct = default)
    {
        if (year is < 1 or > 9998) throw new DomainException("Ungültiges Jahr.");
        var me = await MeAsync(ct);
        var query = db.CashEntries.AsNoTracking().Where(e => e.Status != EntryStatus.Voided);
        if (year is { } y)
        {
            var (from, to) = (new DateOnly(y, 1, 1), new DateOnly(y, 12, 31));
            query = query.Where(e => e.Date >= from && e.Date <= to && (e.Status == EntryStatus.Draft || e.ReviewPending || e.VoidReason != null || db.ExpenseApprovals.Any(a => a.EntryId == e.Id)));
        }
        else query = query.Where(e => e.Status == EntryStatus.Draft || e.ReviewPending || e.VoidReason != null);
        var entries = await query.OrderBy(e => e.Date).ToListAsync(ct);
        var ids = entries.Select(e => e.Id).ToList();
        var approvals = (await db.ExpenseApprovals.AsNoTracking().Where(a => ids.Contains(a.EntryId)).OrderBy(a => a.At).ToListAsync(ct)).ToLookup(a => (a.EntryId, a.Round));
        return new(me.Notice, entries.Select(e =>
        {
            var given = approvals[(e.Id, e.CurrentRound)].ToList();
            var open = e.Status == EntryStatus.Draft || e.ReviewPending || e.VoidPending;
            var starter = StarterOf(e);
            var missing = open ? Missing(e, given) : [];
            return new ApprovalDto(e.Id, e.Date, e.Amount, e.Counterparty, e.Text, !open ? "Done" : e.VoidPending ? "Void" : e.Status == EntryStatus.Draft ? "Approval" : "Review",
                starter.By, starter.Function is { } f ? ExpenseApprovalRules.Label(f) : null,
                given.Select(a => new ApprovalPersonDto(ExpenseApprovalRules.Label(a.Function), a.By, a.At)).ToList(), open ? MissingText(e, given) : null,
                open && me.Function is { } mine && !IsStarter(e, me) && !given.Any(a => HasApproved(a, me)) && (missing.Count == 0 || missing.Contains(mine)),
                open && LacksFunction(e) && me.Function is not null && IsStarter(e, me), e.CategoryChangedBy is not null && !e.VoidPending, e.VoidPending ? e.VoidReason : null);
        }).ToList());
    }
}

public static class ExpenseApprovalEndpoints
{
    public static RouteGroupBuilder MapExpenseApprovals(this RouteGroupBuilder api)
    {
        api.MapGet("/cash/approvals", (int? year, ExpenseApprovalService s, CancellationToken ct) => s.ListAsync(year, ct)).RequireAuthorization(Policies.Finance);
        var entries = api.MapGroup("/cash/entries").RequireAuthorization(Policies.Praesidium);
        entries.MapPost("/{id:guid}/approve", (Guid id, ExpenseApprovalService s, CancellationToken ct) => s.ApproveAsync(id, ct));
        entries.MapPost("/{id:guid}/state-function", (Guid id, ExpenseApprovalService s, CancellationToken ct) => s.StateFunctionAsync(id, ct));
        return api;
    }
}
