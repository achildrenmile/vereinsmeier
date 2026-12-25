using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;
using Vereinsmeier.Api.Receipts;

namespace Vereinsmeier.Api.Fees;

public enum PaymentKind { Cash, Bank }

/// <summary>
/// A fee payment recorded by hand (UC-F-04): cash handed to the Kassier, or a bank payment that is not
/// (yet) in an imported statement. <see cref="PaymentDate"/> is the real date of payment and may lie in
/// the past; <see cref="RecordedAt"/> is always the time of recording.
/// </summary>
public sealed class FeePayment : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ClaimId { get; set; }
    public PaymentKind Kind { get; set; }
    public DateOnly PaymentDate { get; set; }
    public decimal Amount { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public string RecordedBy { get; set; } = "";
    /// <summary>Cash book line (cash payments only).</summary>
    public Guid? CashEntryId { get; set; }
    public Guid? ReceiptId { get; set; }
    /// <summary>Bank line linked later from the import queue (bank payments only).</summary>
    public Guid? BankTransactionId { get; set; }
    /// <summary>Recorded by mistake: it stays visible but does not count.</summary>
    public DateTimeOffset? VoidedAt { get; set; }
    public string? VoidedBy { get; set; }
    [AuditRedacted] public string? VoidReason { get; set; }
}

/// <param name="WrittenOff">The person knows that the claim was written off and decides that the payment still belongs to it.</param>
public sealed record ManualPaymentInput(PaymentKind Kind, DateOnly Date, decimal Amount, string? Note, Guid? AccountId, Guid? ReceiptId, bool WrittenOff = false);

/// <summary>Manual and cash payments of fee claims. Partial payments keep the claim open with the remaining amount.</summary>
public sealed class PaymentService(VereinsDb db, CashService cash, ICurrentActor actor, TimeProvider clock)
{
    public async Task<FeePayment> RecordAsync(Guid claimId, ManualPaymentInput input, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await BookingLock.SharedAsync(db, ct);
        if (input.ReceiptId is { } used) await ReceiptLinks.RequireFreeAsync(db, used, ct);
        var claim = await db.FeeClaims.LockAsync(claimId, ct) ?? throw new DomainException("Beitrag nicht gefunden.");
        if (claim.Status == ClaimStatus.Cancelled && !input.WrittenOff)
            throw new DomainException("Dieser Beitrag wurde abgeschrieben. Bitte bestätigen, dass die Zahlung trotzdem dazu gehört.");
        if (claim.Status != ClaimStatus.Open && !(claim.Status == ClaimStatus.Cancelled && input.WrittenOff)) throw new DomainException("Der Beitrag ist nicht mehr offen.");
        if (input.Amount <= 0) throw new DomainException("Betrag muss größer als 0 sein.");
        InputRules.RequireAmount(input.Amount);
        InputRules.RequireDate(input.Date, "Zahlungsdatum");
        // After a write-off nothing is owed any more, but the rest can still be paid; the write-off itself stays as it was.
        var rest = claim.Amount - claim.PaidAmount;
        if (input.Amount > rest) throw new DomainException($"Betrag übersteigt den offenen Betrag von {rest:0.00} €.");
        var today = ClubTime.Today(clock);
        if (input.Date > today) throw new DomainException("Das Zahlungsdatum darf nicht in der Zukunft liegen.");
        var note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim();
        if (note?.Length > 500) throw new DomainException("Notiz ist zu lang (max. 500 Zeichen).");
        if (input.ReceiptId is { } rid && await db.Receipts.FindAsync([rid], ct) is not { Status: not ReceiptStatus.Rejected })
            throw new DomainException("Beleg nicht gefunden.");
        if (input.Kind == PaymentKind.Bank && input.AccountId is not null)
            throw new DomainException("Bankzahlungen werden über den Kontoauszug ins Kassabuch gebucht; kein Konto angeben.");

        var payment = new FeePayment
        {
            ClaimId = claim.Id, Kind = input.Kind, PaymentDate = input.Date, Amount = input.Amount, Note = note,
            RecordedAt = clock.GetUtcNow(), RecordedBy = actor.Name, ReceiptId = input.ReceiptId,
        };

        if (input.Kind == PaymentKind.Cash)
        {
            var account = await CashAccountAsync(db, input.AccountId, ct);
            var member = await db.Members.FindAsync([claim.MemberId], ct);
            var entry = await cash.AddAsync(new EntryInput(account.Id, input.Date, input.Amount, CashCategories.Fees,
                member?.FullName, $"Mitgliedsbeitrag {claim.Year} {claim.Reference} (bar)" + (note is null ? "" : $" – {note}"), input.ReceiptId), ct);
            entry.FeeClaimId = claim.Id;
            payment.CashEntryId = entry.Id;
        }
        claim.PaidAmount += input.Amount;
        if (claim.PaidAmount >= claim.Amount) claim.Status = ClaimStatus.Paid;
        db.FeePayments.Add(payment);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return payment;
    }

    /// <summary>The cash box for a cash payment: the given one, or the only one.</summary>
    internal static async Task<CashAccount> CashAccountAsync(VereinsDb db, Guid? id, CancellationToken ct)
    {
        if (id is { } given)
        {
            var a = await db.CashAccounts.FindAsync([given], ct) ?? throw new DomainException("Konto nicht gefunden.");
            if (a.Kind != AccountKind.Cash) throw new DomainException("Barzahlungen werden in eine Kassa gebucht, nicht auf ein Bankkonto.");
            return a;
        }
        var cashAccounts = await db.CashAccounts.Where(a => a.Kind == AccountKind.Cash).OrderBy(a => a.Id).Take(2).ToListAsync(ct);
        return cashAccounts.Count switch
        {
            1 => cashAccounts[0],
            0 => throw new DomainException("Es gibt keine Kassa. Bitte zuerst im Kassabuch eine Handkassa anlegen."),
            _ => throw new DomainException("Bitte die Kassa auswählen."),
        };
    }

    /// <summary>
    /// Links an imported bank credit to a bank payment that was already recorded by hand,
    /// so the claim is not paid twice; the bank line gets the fee category in the cash book.
    /// </summary>
    public async Task LinkBankTransactionAsync(Guid transactionId, Guid paymentId, CancellationToken ct = default)
    {
        await using var dbTx = await db.Database.BeginTransactionAsync(ct);
        // Same locks in the same order as the payment of an application (AdmissionService): admission, bookings, bank line, audit.
        // Both can link the recorded payment, and only the lock in front keeps them from doing it twice.
        await MemberNumbers.LockAsync(db, ct);
        await BookingLock.SharedAsync(db, ct);
        var tx = await db.BankTransactions.LockAsync(transactionId, ct) ?? throw new DomainException("Buchung nicht gefunden.");
        var payment = await db.FeePayments.FindAsync([paymentId], ct) ?? throw new DomainException("Zahlung nicht gefunden.");
        await db.Entry(payment).ReloadAsync(ct);
        if (tx.IsAssigned()) throw new DomainException("Buchung ist bereits zugeordnet.");
        if (payment.Kind != PaymentKind.Bank) throw new DomainException("Nur Bankzahlungen können mit einer Kontobuchung verknüpft werden.");
        if (payment.VoidedAt is not null) throw new DomainException("Diese Zahlung wurde storniert.");
        if (payment.BankTransactionId is not null) throw new DomainException("Die Zahlung ist bereits mit einer Kontobuchung verknüpft.");
        if (tx.Amount != payment.Amount) throw new DomainException("Beträge von Buchung und Zahlung stimmen nicht überein.");
        tx.MatchedClaimId = payment.ClaimId;
        payment.BankTransactionId = tx.Id;
        if (await db.CashEntries.FirstOrDefaultAsync(e => e.BankTransactionId == tx.Id, ct) is { } entry)
        {
            if (await db.FiscalYears.AnyAsync(f => f.Year == entry.Date.Year, ct))
                throw new DomainException($"Das Jahr {entry.Date.Year} ist abgeschlossen und kann nicht mehr geändert werden.");
            entry.MarkFee(payment.ClaimId);
        }
        await db.SaveChangesAsync(ct);
        await dbTx.CommitAsync(ct);
    }
}
