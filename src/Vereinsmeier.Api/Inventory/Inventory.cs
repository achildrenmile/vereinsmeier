using Microsoft.EntityFrameworkCore;
using QRCoder;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Inventory;

public enum ItemCondition { Good, Worn, Defective, Retired }

public sealed class InventoryItem : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Short inventory number printed on the label, e.g. "INV-0007".</summary>
    public int Number { get; set; }
    public string Name { get; set; } = "";
    public string? Category { get; set; }
    public string? SerialNumber { get; set; }
    public string? Location { get; set; }
    public decimal? Value { get; set; }
    public DateOnly? PurchaseDate { get; set; }
    public ItemCondition Condition { get; set; } = ItemCondition.Good;
    public Guid? ResponsibleMemberId { get; set; }
    public string? Notes { get; set; }
    public DateOnly? NextCheckDue { get; set; }
    /// <summary>Item photo in the file store (UC-I-01); see InventoryPhotoService.</summary>
    public string? PhotoKey { get; set; }
    public string? PhotoContentType { get; set; }
    /// <summary>Small JPEG/PNG/WebP preview made by the browser; missing if the browser cannot decode the photo (HEIC).</summary>
    public string? ThumbnailKey { get; set; }
    public DateTimeOffset? PhotoUpdatedAt { get; set; }

    public string Label => $"INV-{Number:0000}";
}

public sealed class Loan : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ItemId { get; set; }
    public Guid MemberId { get; set; }
    public DateOnly LentOn { get; set; }
    public DateOnly DueOn { get; set; }
    public DateOnly? ReturnedOn { get; set; }
    public ItemCondition? ReturnCondition { get; set; }
    public DateOnly? LastReminderOn { get; set; }
}

public sealed class MaintenanceRecord : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ItemId { get; set; }
    public DateOnly Date { get; set; }
    public string Text { get; set; } = "";
    public string By { get; set; } = "";
    public DateOnly? NextCheckDue { get; set; }
}

public sealed record ItemInput(string Name, string? Category, string? SerialNumber, string? Location, decimal? Value, DateOnly? PurchaseDate,
    Guid? ResponsibleMemberId, string? Notes, DateOnly? NextCheckDue);

public sealed record LoanInput(Guid MemberId, DateOnly DueOn);

public sealed record ReturnInput(ItemCondition Condition);

public sealed record MaintenanceInput(DateOnly Date, string Text, DateOnly? NextCheckDue);

public sealed class InventoryService(VereinsDb db, TimeProvider clock, ICurrentActor actor)
{
    private DateOnly Today => ClubTime.Today(clock);

    public async Task<InventoryItem> AddAsync(ItemInput input, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) throw new DomainException("Bezeichnung ist Pflicht.");
        if (input.Value < 0) throw new DomainException("Wert darf nicht negativ sein.");
        InputRules.RequireAmount(input.Value ?? 0, "Wert");
        InputRules.RequireDate(input.PurchaseDate, "Kaufdatum");
        InputRules.RequireDate(input.NextCheckDue, "Nächste Prüfung");
        var item = new InventoryItem
        {
            Number = (await db.InventoryItems.MaxAsync(i => (int?)i.Number, ct) ?? 0) + 1,
            Name = input.Name.Trim(), Category = input.Category, SerialNumber = input.SerialNumber, Location = input.Location,
            Value = input.Value, PurchaseDate = input.PurchaseDate, ResponsibleMemberId = input.ResponsibleMemberId,
            Notes = input.Notes, NextCheckDue = input.NextCheckDue,
        };
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync(ct);
        return item;
    }

    public async Task<Loan> LendAsync(Guid itemId, LoanInput input, CancellationToken ct = default)
    {
        var item = await db.InventoryItems.FindAsync([itemId], ct) ?? throw new DomainException("Gegenstand nicht gefunden.");
        if (item.Condition is ItemCondition.Defective or ItemCondition.Retired) throw new DomainException("Defekte oder ausgemusterte Gegenstände können nicht verliehen werden.");
        if (await db.Loans.AnyAsync(l => l.ItemId == itemId && l.ReturnedOn == null, ct)) throw new DomainException("Der Gegenstand ist bereits verliehen.");
        var member = await db.Members.FindAsync([input.MemberId], ct) ?? throw new DomainException("Mitglied nicht gefunden.");
        if (member.Status != MemberStatus.Active) throw new DomainException("Nur aktive Mitglieder können ausleihen.");
        if (input.DueOn < Today) throw new DomainException("Das Rückgabedatum liegt in der Vergangenheit.");
        InputRules.RequireDate(input.DueOn, "Rückgabedatum");
        var loan = new Loan { ItemId = itemId, MemberId = member.Id, LentOn = Today, DueOn = input.DueOn };
        db.Loans.Add(loan);
        await db.SaveChangesAsync(ct);
        return loan;
    }

    public async Task<Loan> ReturnAsync(Guid itemId, ReturnInput input, CancellationToken ct = default)
    {
        var loan = await db.Loans.FirstOrDefaultAsync(l => l.ItemId == itemId && l.ReturnedOn == null, ct)
            ?? throw new DomainException("Der Gegenstand ist nicht verliehen.");
        var item = await db.InventoryItems.FindAsync([itemId], ct);
        loan.ReturnedOn = Today;
        loan.ReturnCondition = input.Condition;
        item!.Condition = input.Condition;
        await db.SaveChangesAsync(ct);
        return loan;
    }

    public async Task<MaintenanceRecord> RecordMaintenanceAsync(Guid itemId, MaintenanceInput input, CancellationToken ct = default)
    {
        var item = await db.InventoryItems.FindAsync([itemId], ct) ?? throw new DomainException("Gegenstand nicht gefunden.");
        if (string.IsNullOrWhiteSpace(input.Text)) throw new DomainException("Beschreibung ist Pflicht.");
        InputRules.RequireDate(input.Date);
        InputRules.RequireDate(input.NextCheckDue, "Nächste Prüfung");
        var rec = new MaintenanceRecord { ItemId = itemId, Date = input.Date, Text = input.Text, By = actor.Name, NextCheckDue = input.NextCheckDue };
        item.NextCheckDue = input.NextCheckDue;
        db.MaintenanceRecords.Add(rec);
        await db.SaveChangesAsync(ct);
        return rec;
    }

    /// <summary>Open loans past their due date, for reminder mails.</summary>
    public Task<List<Loan>> OverdueAsync(CancellationToken ct = default)
    {
        var today = Today;
        return db.Loans.Where(l => l.ReturnedOn == null && l.DueOn < today).OrderBy(l => l.DueOn).ToListAsync(ct);
    }

    public Task<List<InventoryItem>> ChecksDueAsync(int withinDays, CancellationToken ct = default)
    {
        var limit = Today.AddDays(Math.Clamp(withinDays, 0, 3650));
        return db.InventoryItems.Where(i => i.NextCheckDue != null && i.NextCheckDue <= limit && i.Condition != ItemCondition.Retired)
            .OrderBy(i => i.NextCheckDue).ToListAsync(ct);
    }

    /// <summary>QR label content: the item's URL in the web app.</summary>
    public static byte[] LabelQr(string baseUrl, InventoryItem item)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode($"{baseUrl.TrimEnd('/')}/inventar/{item.Id}", QRCodeGenerator.ECCLevel.M);
        return new PngByteQRCode(data).GetGraphic(8);
    }
}
