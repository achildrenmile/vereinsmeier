using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Takeover;

public sealed record SourceInput(TakeoverSourceKind Kind, string? Name);
public sealed record SplitInput(Guid PersonId);
public sealed record ReviewInput(bool Accept);

/// <summary>UC-T-01 to UC-T-04. Everything is for the Präsidium, except the personal link.</summary>
public static class TakeoverEndpoints
{
    /// <summary>The file plus the mapping.</summary>
    private const int MaxRequestBytes = TabularFile.MaxBytes + 256 * 1024;

    public static IServiceCollection AddTakeover(this IServiceCollection services) => services
        .AddScoped<TakeoverImport>()
        .AddScoped<TakeoverQueries>()
        .AddScoped<TakeoverClarification>()
        .AddScoped<TakeoverCompletion>()
        .AddScoped<TakeoverExecution>()
        .AddScoped<TakeoverCleanup>()
        .AddScoped<IDailyMemberJob, TakeoverDeletionJob>();

    public static RouteGroupBuilder MapTakeover(this RouteGroupBuilder api)
    {
        var t = api.MapGroup("/takeover").RequireAuthorization(Policies.Praesidium);
        t.MapGet("/", (TakeoverQueries q, CancellationToken ct) => q.OverviewAsync(ct));
        t.MapDelete("/", async (TakeoverCleanup c, CancellationToken ct) => new { deleted = await c.DeleteAllAsync(ct) });
        t.MapGet("/members", (TakeoverQueries q, CancellationToken ct) => q.TakenOverAsync(ct));

        t.MapPost("/sources", async (SourceInput input, TakeoverImport s, CancellationToken ct) => Results.Created("", new { id = await s.CreateSourceAsync(input.Kind, input.Name, ct) }));
        t.MapDelete("/sources/{id:guid}", (Guid id, TakeoverCleanup c, CancellationToken ct) => Done(c.DeleteSourceAsync(id, ct)));
        t.MapPost("/sources/{id:guid}/preview", async (Guid id, IFormFile file, [FromForm] string? layout, TakeoverImport s, CancellationToken ct) =>
            await s.PreviewAsync(id, await BytesAsync(file, ct), Layout(layout), ct)).AcceptsFile();
        t.MapPost("/sources/{id:guid}/import", async (Guid id, IFormFile file, [FromForm] string? layout, TakeoverImport s, CancellationToken ct) =>
            await s.ImportAsync(id, await BytesAsync(file, ct), Layout(layout), ct)).AcceptsFile();
        t.MapPost("/sources/{id:guid}/bank-preview", (Guid id, BankImportInput input, TakeoverImport s, CancellationToken ct) => s.PreviewBankAsync(id, input, ct));
        t.MapPost("/sources/{id:guid}/bank-import", (Guid id, BankImportInput input, TakeoverImport s, CancellationToken ct) => s.ImportBankAsync(id, input, ct));

        t.MapGet("/duplicates", (TakeoverQueries q, CancellationToken ct) => q.DuplicatesAsync(ct));
        t.MapPost("/duplicates/confirm", (PairInput input, TakeoverClarification s, CancellationToken ct) => Done(s.ConfirmPairAsync(input, ct)));
        t.MapPost("/duplicates/reject", (PairInput input, TakeoverClarification s, CancellationToken ct) => Done(s.RejectPairAsync(input, ct)));
        t.MapPost("/duplicates/reopen", (PairInput input, TakeoverClarification s, CancellationToken ct) => Done(s.ReopenPairAsync(input, ct)));

        t.MapGet("/persons", (TakeoverQueries q, CancellationToken ct) => q.PersonsAsync(ct));
        var p = t.MapGroup("/persons/{id:guid}");
        p.MapGet("/", async (Guid id, TakeoverQueries q, CancellationToken ct) => await q.PersonAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());
        p.MapPut("/decision", (Guid id, DecisionInput input, TakeoverClarification s, CancellationToken ct) => Done(s.DecideAsync(id, input, ct)));
        p.MapPut("/choices/{field}", (Guid id, TakeoverField field, ChoiceInput input, TakeoverClarification s, CancellationToken ct) => Done(s.ChooseAsync(id, field, input, ct)));
        p.MapDelete("/choices/{field}", (Guid id, TakeoverField field, TakeoverClarification s, CancellationToken ct) => Done(s.ResetChoiceAsync(id, field, ct)));
        p.MapPut("/membership", (Guid id, MembershipInput input, TakeoverClarification s, CancellationToken ct) => Done(s.SetMembershipAsync(id, input, ct)));
        p.MapPost("/split", (Guid id, SplitInput input, TakeoverClarification s, CancellationToken ct) => Done(s.SplitAsync(id, input.PersonId, ct)));
        p.MapPost("/unlink", (Guid id, TakeoverClarification s, CancellationToken ct) => Done(s.UnlinkAsync(id, ct)));
        p.MapGet("/link-preview", (Guid id, TakeoverCompletion s, CancellationToken ct) => s.PreviewAsync(id, ct));
        p.MapPost("/link", (Guid id, TakeoverCompletion s, CancellationToken ct) => Done(s.SendAsync(id, ct)));
        p.MapDelete("/link", (Guid id, TakeoverCompletion s, CancellationToken ct) => Done(s.RevokeAsync(id, ct)));
        p.MapPost("/review", (Guid id, ReviewInput input, TakeoverClarification s, CancellationToken ct) => Done(s.ReviewAsync(id, input.Accept, ct)));

        t.MapPost("/preview", (TakeoverInput input, TakeoverExecution s, CancellationToken ct) => s.PreviewAsync(input, ct));
        t.MapPost("/execute", (TakeoverInput input, TakeoverExecution s, CancellationToken ct) => s.ExecuteAsync(input, ct));

        var open = api.MapGroup("/takeover-completion").AllowAnonymous().RequireRateLimiting(RateLimits.Confirmations).WithMetadata(new RequestSizeLimitAttribute(64 * 1024));
        open.MapPost("/open", (TokenInput input, TakeoverCompletion s, CancellationToken ct) => s.OpenAsync(input.Token, ct));
        open.MapPost("/submit", async (CompletionForm form, TakeoverCompletion s, CancellationToken ct) =>
        {
            try { return Results.Ok(await s.SubmitAsync(form, ct)); }
            catch (ApplicationLimitException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode); }
        });
        open.MapPost("/confirm", (TokenInput input, TakeoverCompletion s, CancellationToken ct) => Done(s.ConfirmAsync(input.Token, ct)));
        return api;
    }

    private static async Task<IResult> Done(Task work)
    {
        await work;
        return Results.NoContent();
    }

    /// <summary>The upload stays in memory: it can contain columns that must not be stored, so it is not buffered on disk either.</summary>
    private static void AcceptsFile(this RouteHandlerBuilder b) => b.DisableAntiforgery()
        .WithMetadata(new RequestSizeLimitAttribute(MaxRequestBytes))
        .WithFormOptions(memoryBufferThreshold: MaxRequestBytes, multipartBodyLengthLimit: MaxRequestBytes);

    private static async Task<byte[]> BytesAsync(IFormFile file, CancellationToken ct)
    {
        if (file.Length > TabularFile.MaxBytes) throw new DomainException("Die Datei darf höchstens 5 MB groß sein.");
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    private static ImportLayout? Layout(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ImportLayout>(json, TakeoverValues.Json); }
        catch (JsonException) { throw new DomainException("Die Zuordnung der Spalten ist ungültig."); }
    }
}
