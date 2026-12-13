using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Privacy;

namespace Vereinsmeier.Api.Inventory;

public sealed record ItemUpdateInput(string Name, string? Category, string? SerialNumber, string? Location, decimal? Value, DateOnly? PurchaseDate,
    Guid? ResponsibleMemberId, string? Notes, DateOnly? NextCheckDue, ItemCondition Condition);

public sealed record OverdueLoanDto(Guid ItemId, string Label, string Item, string Member, DateOnly DueOn);

/// <param name="ResponsibleLeft">The responsible person is no longer an active member; somebody else has to take over.</param>
public sealed record DueCheckDto(Guid ItemId, string Label, string Item, DateOnly DueOn, bool Overdue, string? Responsible, bool ResponsibleLeft);

public sealed record InventoryAttentionDto(List<OverdueLoanDto> OverdueLoans, List<DueCheckDto> Checks);

/// <summary>UC-I-01 to UC-I-03: changes to an item and what needs attention.</summary>
public sealed class InventoryEditing(VereinsDb db, TimeProvider clock)
{
    private const int CheckNoticeDays = 30;

    /// <summary>The rules for new and changed items; returns the cleaned texts.</summary>
    public static async Task<ItemInput> CheckAsync(VereinsDb db, ItemInput i, DateOnly today, Guid? currentResponsible, CancellationToken ct)
    {
        if (i.Value < 0) throw new DomainException("Wert darf nicht negativ sein.");
        InputRules.RequireAmount(i.Value ?? 0, "Wert");
        InputRules.RequireDate(i.PurchaseDate, "Kaufdatum");
        InputRules.RequireDate(i.NextCheckDue, "Nächste Prüfung");
        if (i.PurchaseDate > today) throw new DomainException("Das Kaufdatum liegt in der Zukunft.");
        if (i.ResponsibleMemberId is { } id && id != currentResponsible && !await db.Members.AnyAsync(m => m.Id == id && m.Status == MemberStatus.Active, ct))
            throw new DomainException("Verantwortlich kann nur ein aktives Mitglied sein.");
        return i with
        {
            Name = Input.Required(i.Name, "Bezeichnung", 200), Category = Input.Optional(i.Category, "Kategorie", 100), SerialNumber = Input.Optional(i.SerialNumber, "Seriennummer", 100),
            Location = Input.Optional(i.Location, "Standort", 200), Notes = Input.Optional(i.Notes, "Notizen"),
        };
    }

    public async Task<InventoryItem> UpdateAsync(Guid id, ItemUpdateInput input, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(input.Condition)) throw new DomainException("Unbekannter Zustand.");
        var item = await db.InventoryItems.FindAsync([id], ct) ?? throw new DomainException("Gegenstand nicht gefunden.");
        var i = await CheckAsync(db, new(input.Name, input.Category, input.SerialNumber, input.Location, input.Value, input.PurchaseDate, input.ResponsibleMemberId, input.Notes, input.NextCheckDue),
            ClubTime.Today(clock), item.ResponsibleMemberId, ct);
        if (input.Condition == ItemCondition.Retired && item.Condition != ItemCondition.Retired && await db.Loans.AnyAsync(l => l.ItemId == id && l.ReturnedOn == null, ct))
            throw new DomainException("Der Gegenstand ist noch verliehen. Bitte zuerst die Rückgabe eintragen.");
        (item.Name, item.Category, item.SerialNumber, item.Location, item.Value) = (i.Name, i.Category, i.SerialNumber, i.Location, i.Value);
        (item.PurchaseDate, item.ResponsibleMemberId, item.Notes, item.NextCheckDue, item.Condition) = (i.PurchaseDate, i.ResponsibleMemberId, i.Notes, i.NextCheckDue, input.Condition);
        await db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>Loans past their return date, and checks that are due or will be within 30 days.</summary>
    public async Task<InventoryAttentionDto> AttentionAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        var limit = today.AddDays(CheckNoticeDays);
        var loans = await (
            from l in db.Loans.AsNoTracking()
            join i in db.InventoryItems.AsNoTracking() on l.ItemId equals i.Id
            join m in db.Members.AsNoTracking() on l.MemberId equals m.Id
            where l.ReturnedOn == null && l.DueOn < today
            orderby l.DueOn
            select new { l, i, m }).ToListAsync(ct);
        var checks = await (
            from i in db.InventoryItems.AsNoTracking()
            join m in db.Members.AsNoTracking() on i.ResponsibleMemberId equals m.Id into ms
            from m in ms.DefaultIfEmpty()
            where i.NextCheckDue != null && i.NextCheckDue <= limit && i.Condition != ItemCondition.Retired
            orderby i.NextCheckDue
            select new { i, m }).ToListAsync(ct);
        return new(loans.Select(x => new OverdueLoanDto(x.i.Id, x.i.Label, x.i.Name, x.m.FullName, x.l.DueOn)).ToList(),
            checks.Select(x => new DueCheckDto(x.i.Id, x.i.Label, x.i.Name, x.i.NextCheckDue!.Value, x.i.NextCheckDue < today, x.m?.FullName, x.m is not null && x.m.Status != MemberStatus.Active)).ToList());
    }
}

/// <summary>Reminds the responsible person once when a check is due. Without a responsible active member only the dashboard shows it.</summary>
public sealed class InventoryCheckReminderJob(VereinsDb db, PraesidiumMail mail, TimeProvider clock) : IDailyMemberJob
{
    public const string Kind = "inventory-check-reminder";

    public string Name => Kind;

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        var today = ClubTime.Today(clock);
        var due = await (
            from i in db.InventoryItems
            join m in db.Members on i.ResponsibleMemberId equals m.Id
            where i.NextCheckDue != null && i.NextCheckDue <= today && i.CheckReminderFor != i.NextCheckDue && i.Condition != ItemCondition.Retired && m.Status == MemberStatus.Active
            orderby i.Number
            select new { i, m }).ToListAsync(ct);
        var sent = 0;
        foreach (var x in due)
        {
            if (mail.Valid([x.m.Email]) is not [var to]) continue;
            var body = $"Hallo {x.m.FirstName},\n\nfür „{x.i.Name}“ ({x.i.Label}) ist am {ClubTime.Text(x.i.NextCheckDue!.Value)} eine Prüfung fällig. Du bist für diesen Gegenstand verantwortlich.\n\n"
                + (string.IsNullOrWhiteSpace(x.i.Location) ? "" : $"Standort: {x.i.Location}\n\n")
                + "Bitte prüfe ihn und sag dem Präsidium Bescheid, damit es die Prüfung im Inventar einträgt.\n\nvereinsmeier";
            // Related to the person, so that the mail is deleted with the personal data.
            await mail.QueueAsync(to, $"Prüfung fällig: {x.i.Name} ({x.i.Label})", body, Kind, x.m.Id, ct: ct);
            x.i.CheckReminderFor = x.i.NextCheckDue;
            await db.SaveChangesAsync(ct);
            sent++;
        }
        return sent;
    }
}

public static class InventoryEditingEndpoints
{
    public static IServiceCollection AddInventoryEditing(this IServiceCollection services) =>
        services.AddScoped<InventoryEditing>().AddScoped<IDailyMemberJob, InventoryCheckReminderJob>();

    public static RouteGroupBuilder MapInventoryEditing(this RouteGroupBuilder api)
    {
        var inventory = api.MapGroup("/inventory").RequireAuthorization(Policies.Praesidium);
        inventory.MapPut("/{id:guid}", (Guid id, ItemUpdateInput input, InventoryEditing s, CancellationToken ct) => s.UpdateAsync(id, input, ct));
        inventory.MapGet("/attention", (InventoryEditing s, CancellationToken ct) => s.AttentionAsync(ct));
        return api;
    }
}
