using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Auditors;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Cash;

/// <summary>Year-end (UC-K-03: statement PDF, balance check) and audit (UC-K-04: findings, audit report).</summary>
public static class AuditEndpoints
{
    public static RouteGroupBuilder MapCashAudit(this RouteGroupBuilder api)
    {
        var read = api.MapGroup("/cash/years/{year:int}").RequireAuthorization(Policies.FinanceRead);
        var write = api.MapGroup("/cash/years/{year:int}").RequireAuthorization(Policies.Finance);

        read.MapGet("/statement", async (int year, YearEndService s, CancellationToken ct) => await s.StatementAsync(year, ct));
        read.MapGet("/statement.pdf", async (int year, YearEndService s, IOptions<ClubOptions> club, TimeProvider clock, CancellationToken ct) =>
        {
            var statement = await s.StatementAsync(year, ct);
            var checks = await s.BalanceCheckAsync(statement, ct);
            return Results.File(YearStatementPdf.Render(club.Value, statement, checks, ClubTime.Now(clock)), "application/pdf",
                $"einnahmen-ausgaben-{year}.pdf");
        });
        read.MapGet("/balance-check", async (int year, YearEndService s, CancellationToken ct) => await s.BalanceCheckAsync(year, ct));
        write.MapPut("/balance-check/{accountId:guid}", async (int year, Guid accountId, BalanceInput input, YearEndService s, CancellationToken ct) =>
            await s.RecordAsync(year, accountId, input, ct));
        write.MapPost("/balance-check/{accountId:guid}/acknowledge", async (int year, Guid accountId, AcknowledgeInput input, YearEndService s, CancellationToken ct) =>
            await s.AcknowledgeAsync(year, accountId, input.Note, ct));

        var audit = api.MapGroup("/audit").RequireAuthorization(Policies.FinanceRead);
        // Auditors write findings and the report; Kassier and Präsidium only answer.
        audit.MapGet("/years/{year:int}/findings", async (int year, AuditService s, CancellationToken ct) => await s.FindingsAsync(year, ct));
        audit.MapPost("/years/{year:int}/findings", async (int year, FindingInput input, AuditService s, CancellationToken ct) =>
            await s.AddFindingAsync(year, input, ct)).RequireAuthorization(Policies.Audit);
        audit.MapPut("/findings/{id:guid}", async (Guid id, FindingInput input, AuditService s, CancellationToken ct) =>
            await s.EditFindingAsync(id, input, ct)).RequireAuthorization(Policies.Audit).FiscalYear(FiscalYearFrom.Finding);
        audit.MapPost("/findings/{id:guid}/resolve", async (Guid id, AuditService s, CancellationToken ct) =>
            await s.SetStatusAsync(id, FindingStatus.Resolved, ct)).RequireAuthorization(Policies.Audit).FiscalYear(FiscalYearFrom.Finding);
        audit.MapPost("/findings/{id:guid}/reopen", async (Guid id, AuditService s, CancellationToken ct) =>
            await s.SetStatusAsync(id, FindingStatus.Open, ct)).RequireAuthorization(Policies.Audit).FiscalYear(FiscalYearFrom.Finding);
        audit.MapPost("/findings/{id:guid}/respond", async (Guid id, FindingResponseInput input, AuditService s, CancellationToken ct) =>
            await s.RespondAsync(id, input.Response, ct)).RequireAuthorization(Policies.Finance).FiscalYear(FiscalYearFrom.Finding);

        audit.MapGet("/years/{year:int}/overview", async (int year, AuditService s, HttpContext http, CancellationToken ct) =>
            await s.OverviewAsync(year, ct) with { WriteRefusal = AuditorAuthorization.WriteRefusal(http, year) });
        audit.MapGet("/years/{year:int}/report", async (int year, AuditService s, CancellationToken ct) =>
            await s.ReportAsync(year, ct) is { } r ? Results.Ok(r) : Results.NoContent());
        audit.MapPut("/years/{year:int}/report", async (int year, AuditReportInput input, AuditService s, CancellationToken ct) =>
            await s.SaveReportAsync(year, input, ct)).RequireAuthorization(Policies.Audit);
        audit.MapGet("/years/{year:int}/report.pdf", async (int year, AuditService s, YearEndService y, IOptions<ClubOptions> club, CancellationToken ct) =>
        {
            if (await s.ReportAsync(year, ct) is not { } report) return Results.NotFound();
            var pdf = AuditReportPdf.Render(club.Value, report, await y.StatementAsync(year, ct), await s.FindingsAsync(year, ct),
                await s.ReportNoteAsync(year, ct));
            return Results.File(pdf, "application/pdf", $"pruefbericht-{year}.pdf");
        });

        // Auditors read everything for the year, including the receipts booked in it.
        audit.MapGet("/years/{year:int}/receipts", async (int year, VereinsDb db, CancellationToken ct) =>
        {
            var ids = await db.CashEntries.Where(e => e.Date.Year == year && e.ReceiptId != null).Select(e => e.ReceiptId!.Value).ToListAsync(ct);
            return await db.Receipts.Where(r => ids.Contains(r.Id)).OrderBy(r => r.Date)
                .Select(r => new { r.Id, r.Date, r.Amount, r.Supplier, r.Category, r.FiledName, r.OriginalFileName, r.ContentType })
                .ToListAsync(ct);
        });
        audit.MapGet("/receipts/{id:guid}/file", async (Guid id, VereinsDb db, IFileStore store, CancellationToken ct) =>
        {
            if (!await db.CashEntries.AnyAsync(e => e.ReceiptId == id, ct)) return Results.NotFound();
            var r = await db.Receipts.FindAsync([id], ct);
            if (r is null || await store.OpenAsync(r.StorageKey, ct) is not { } stream) return Results.NotFound();
            return Results.File(stream, r.ContentType, r.FiledName is null ? r.OriginalFileName : Path.GetFileName(r.FiledName));
        }).FiscalYear(FiscalYearFrom.Receipt);
        return api;
    }
}
