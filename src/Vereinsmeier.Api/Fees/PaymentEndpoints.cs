using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Fees;

public sealed record CsvPreviewTransaction(DateOnly BookingDate, decimal Amount, string? CounterpartyName, string? CounterpartyIban,
    string? RemittanceInfo, bool Known);

public sealed record CsvPreview(IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows,
    IReadOnlyList<CsvPreviewTransaction> Transactions, int Total, int Credits, int Known, IReadOnlyList<CsvRowError> Errors);

public sealed record CsvImportResult(ImportResult Import, int Skipped, IReadOnlyList<CsvRowError> Errors) : ImportResult(Import)
{
    [JsonIgnore] public ImportResult Import { get; init; } = Import;
}

public sealed record LinkPaymentInput(Guid PaymentId);

/// <summary>Bank CSV import (UC-F-02) and manual/cash payments (UC-F-04).</summary>
public static class PaymentEndpoints
{
    private const int MaxCsvBytes = 5 * 1024 * 1024;
    private const int PreviewRows = 10;

    public static RouteGroupBuilder MapPaymentEndpoints(this RouteGroupBuilder api)
    {
        var fees = api.MapGroup("/fees").RequireAuthorization(Policies.Finance);

        fees.MapGet("/bank-import/csv-formats", (IOptions<ClubOptions> club) =>
            club.Value.BankCsvFormats.Count > 0 ? club.Value.BankCsvFormats : BankCsvFormat.Defaults);

        fees.MapPost("/bank-import/csv/preview", async (HttpRequest req, VereinsDb db, CancellationToken ct) =>
        {
            var (data, format, _) = await ReadUploadAsync(req, ct);
            var parsed = BankCsv.Parse(data, format);
            var ids = parsed.Transactions.Select(t => t.ExternalId).ToList();
            var known = (await db.BankTransactions.Where(t => ids.Contains(t.ExternalId)).Select(t => t.ExternalId).ToListAsync(ct)).ToHashSet();
            return new CsvPreview(parsed.Headers, parsed.Rows.Take(PreviewRows).ToList(),
                parsed.Transactions.Take(PreviewRows).Select(t => new CsvPreviewTransaction(t.BookingDate, t.Amount, t.CounterpartyName,
                    t.CounterpartyIban, t.RemittanceInfo, known.Contains(t.ExternalId))).ToList(),
                parsed.Transactions.Count, parsed.Transactions.Count(t => t.Amount > 0), known.Count, parsed.Errors.Take(20).ToList());
        }).DisableAntiforgery().WithMetadata(RequestLimits.File(MaxCsvBytes));

        fees.MapPost("/bank-import/csv", async (HttpRequest req, SimilarLines? similar, FeeService s, CancellationToken ct) =>
        {
            var (data, format, skipInvalid) = await ReadUploadAsync(req, ct);
            var parsed = BankCsv.Parse(data, format);
            if (parsed.Errors.Count > 0 && !skipInvalid)
                throw new DomainException($"{parsed.Errors.Count} Zeile(n) nicht lesbar, z. B. Zeile {parsed.Errors[0].Line}: {parsed.Errors[0].Message} "
                    + "Zuordnung prüfen oder fehlerhafte Zeilen bewusst überspringen.");
            var r = await s.ImportAsync(parsed.Transactions, similar, ct);
            return new CsvImportResult(r, parsed.Errors.Count, parsed.Errors.Take(20).ToList());
        }).DisableAntiforgery().WithMetadata(RequestLimits.File(MaxCsvBytes));

        fees.MapGet("/claims/{id:guid}/payments", async (Guid id, VereinsDb db, CancellationToken ct) =>
            await db.FeePayments.Where(p => p.ClaimId == id).OrderBy(p => p.RecordedAt).ToListAsync(ct));

        fees.MapPost("/claims/{id:guid}/payments", async (Guid id, ManualPaymentInput input, HttpContext ctx, CancellationToken ct) =>
            await Service(ctx).RecordAsync(id, input, ct));

        // Manual bank payments not yet linked to an imported bank line (for the unmatched queue).
        fees.MapGet("/payments/unlinked", async (VereinsDb db, CancellationToken ct) =>
            await db.FeePayments.Where(p => p.Kind == PaymentKind.Bank && p.BankTransactionId == null && p.VoidedAt == null).OrderBy(p => p.PaymentDate).ToListAsync(ct));

        fees.MapPost("/bank-transactions/{id:guid}/link-payment", async (Guid id, LinkPaymentInput input, HttpContext ctx, CancellationToken ct) =>
        {
            await Service(ctx).LinkBankTransactionAsync(id, input.PaymentId, ct);
            return Results.NoContent();
        });

        return api;
    }

    // Created per request instead of registered in Program.cs, to keep this feature self-contained.
    private static PaymentService Service(HttpContext ctx) => ActivatorUtilities.CreateInstance<PaymentService>(ctx.RequestServices);

    private static async Task<(byte[] Data, BankCsvFormat Format, bool SkipInvalid)> ReadUploadAsync(HttpRequest req, CancellationToken ct)
    {
        if (!req.HasFormContentType) throw new DomainException("Bitte eine CSV-Datei hochladen.");
        var form = await req.ReadFormAsync(ct);
        var file = form.Files["file"] ?? throw new DomainException("Bitte eine CSV-Datei hochladen.");
        if (file.Length > MaxCsvBytes) throw new DomainException("Die Datei ist zu groß (max. 5 MB).");
        BankCsvFormat? format;
        try { format = JsonSerializer.Deserialize<BankCsvFormat>(form["format"].ToString(), JsonSerializerOptions.Web); }
        catch (JsonException) { format = null; }
        if (format is null) throw new DomainException("Spaltenzuordnung fehlt oder ist ungültig.");
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        return (ms.ToArray(), format, bool.TryParse(form["skipInvalid"], out var skip) && skip);
    }
}
