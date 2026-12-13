using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Documents;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

public sealed record ReviewedInput(string? Periods);

/// <summary>UC-P-01 to UC-P-05. Präsidium only; the breach register is also open to the Kassier, who belongs to the Präsidium.</summary>
public static class PrivacyEndpoints
{
    public const string BreachPolicy = "privacy-breaches";

    public static IServiceCollection AddPrivacy(this IServiceCollection services)
    {
        services.AddAuthorizationBuilder().AddPolicy(BreachPolicy, p => p
            .RequireRole(Roles.Praesident, Roles.Vizepraesident, Roles.Kassier).AddRequirements(new MfaRequirement()));
        return services
            .AddScoped<PrivacySettingsService>()
            .AddScoped<ProcessingRecord>()
            .AddScoped<ExternalServiceGate>()
            .AddScoped<ProcessorService>()
            .AddScoped<DataRequestService>()
            .AddScoped<RequestFulfilment>()
            .AddScoped<BreachService>()
            .AddScoped<PrivacyInformationService>()
            .AddScoped<PrivacyReviewService>()
            .AddScoped<IDailyMemberJob, ReviewReminderJob>()
            .AddScoped<IDailyMemberJob, DataRequestReminderJob>()
            .AddScoped<IDailyMemberJob, DataRequestDeletionJob>();
    }

    /// <summary>Full name from the token if there is one, with the user name.</summary>
    internal static string Approver(ClaimsPrincipal user, ICurrentActor actor) =>
        user.FindFirst("name")?.Value is { Length: > 0 and <= 200 } name && name != actor.Name ? $"{name} ({actor.Name})" : actor.Name;

    public static RouteGroupBuilder MapPrivacy(this RouteGroupBuilder api)
    {
        // Public: the privacy information has to be readable without login (UC-D-02).
        api.MapGet("/privacy-information", async (PrivacyInformationService s, CancellationToken ct) =>
            await s.GetAsync(null, ct) is { } i ? Results.Ok(i) : Results.NotFound(new { error = "Es ist noch keine Datenschutzinformation veröffentlicht." })).AllowAnonymous();
        // For the footer of every page: where the published information is, without its text.
        api.MapGet("/privacy-information/link", async (VereinsDb db, CancellationToken ct) =>
            new { url = await PrivacyInformationService.CurrentNumberAsync(db, ct) is null ? null : PrivacyInformationService.Path }).AllowAnonymous();
        api.MapGet("/privacy-information/{number:int}", async (int number, PrivacyInformationService s, CancellationToken ct) =>
            await s.GetAsync(number, ct) is { } i ? Results.Ok(i) : Results.NotFound(new { error = "Diese Version gibt es nicht." })).AllowAnonymous();

        var p = api.MapGroup("/privacy").RequireAuthorization(Policies.Praesidium);
        p.MapGet("/settings", (PrivacySettingsService s, CancellationToken ct) => s.GetAsync(ct));
        p.MapPut("/settings", (PrivacySettingsInput input, PrivacySettingsService s, CancellationToken ct) => s.SaveAsync(input, ct));
        p.MapGet("/photo-consents", (VereinsDb db, CancellationToken ct) => PhotoConsents.ListAsync(db, ct));

        // UC-P-01
        var r = p.MapGroup("/record");
        r.MapGet("/", (ProcessingRecord s, CancellationToken ct) => s.GetAsync(ct));
        r.MapPost("/templates", async (ProcessingRecord s, CancellationToken ct) => new { added = await s.AddTemplatesAsync(ct) });
        r.MapPost("/entries", (ActivityInput input, ProcessingRecord s, CancellationToken ct) => s.AddAsync(input, ct));
        r.MapPut("/entries/{id:guid}", (Guid id, ActivityInput input, ProcessingRecord s, CancellationToken ct) => s.UpdateAsync(id, input, ct));
        r.MapPost("/entries/{id:guid}/reviewed", async (Guid id, ReviewedInput input, ProcessingRecord s, CancellationToken ct) =>
        {
            await s.ReviewedAsync(id, input.Periods, ct);
            return Results.NoContent();
        });
        r.MapDelete("/entries/{id:guid}", async (Guid id, ProcessingRecord s, CancellationToken ct) =>
        {
            await s.DeleteAsync(id, ct);
            return Results.NoContent();
        });
        r.MapPost("/approve", (ApproveInput input, ClaimsPrincipal user, ICurrentActor actor, ProcessingRecord s, CancellationToken ct) =>
            s.ApproveAsync(input, Approver(user, actor), ct));
        r.MapGet("/versions/{number:int}", async (int number, ProcessingRecord s, CancellationToken ct) =>
            await s.VersionAsync(number, ct) is var (v, content) ? Results.Ok(new { version = RecordVersionDto.From(v), content }) : Results.NotFound());
        r.MapGet("/versions/{number:int}/record.pdf", async (int number, ProcessingRecord s, IOptions<ClubOptions> club, CancellationToken ct) =>
            await s.VersionAsync(number, ct) is var (v, content)
                ? Results.File(ProcessingRecordPdf.Render(club.Value, v, content), "application/pdf", $"Verarbeitungsverzeichnis-{number}.pdf") : Results.NotFound());

        // UC-P-02
        p.MapGet("/services", (ProcessorService s, CancellationToken ct) => s.ServicesAsync(ct));
        var processors = p.MapGroup("/processors");
        processors.MapGet("/", (ProcessorService s, CancellationToken ct) => s.ListAsync(ct));
        processors.MapPost("/", (ProcessorInput input, ProcessorService s, CancellationToken ct) => s.SaveAsync(null, input, ct));
        processors.MapPut("/{id:guid}", (Guid id, ProcessorInput input, ProcessorService s, CancellationToken ct) => s.SaveAsync(id, input, ct));
        processors.MapDelete("/{id:guid}", async (Guid id, ProcessorService s, CancellationToken ct) =>
        {
            await s.DeleteAsync(id, ct);
            return Results.NoContent();
        });
        processors.MapPost("/{id:guid}/release", (Guid id, ReleaseInput input, ProcessorService s, CancellationToken ct) => s.ReleaseAsync(id, input.UpdatedAt, ct));
        processors.MapPost("/{id:guid}/withdraw-release", (Guid id, ProcessorService s, CancellationToken ct) => s.WithdrawAsync(id, ct));
        processors.MapPost("/{id:guid}/agreement", async (Guid id, IFormFile file, ProcessorService s, CancellationToken ct) =>
        {
            if (file.Length > ProcessorService.MaxFileBytes) throw new DomainException("Die Datei ist größer als 10 MB.");
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            return await s.SetFileAsync(id, ms.ToArray(), ct);
        }).DisableAntiforgery().WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(ProcessorService.MaxFileBytes + 64 * 1024));
        processors.MapGet("/{id:guid}/agreement", async (Guid id, ProcessorService s, CancellationToken ct) =>
            await s.FileAsync(id, ct) is var (content, type, name) ? Results.File(content, type, name) : Results.NotFound());

        // UC-P-03
        var requests = p.MapGroup("/requests");
        requests.MapGet("/", (DataRequestService s, CancellationToken ct) => s.ListAsync(ct));
        requests.MapPost("/", (RequestInput input, DataRequestService s, CancellationToken ct) => s.AddAsync(input, ct));
        requests.MapGet("/{id:guid}", async (Guid id, DataRequestService s, CancellationToken ct) =>
            await s.GetAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());
        requests.MapPut("/{id:guid}", (Guid id, RequestInput input, DataRequestService s, CancellationToken ct) => s.UpdateAsync(id, input, ct));
        requests.MapPost("/{id:guid}/identity", (Guid id, IdentityInput input, DataRequestService s, CancellationToken ct) => s.CheckIdentityAsync(id, input, ct));
        requests.MapGet("/{id:guid}/hints", (Guid id, RequestFulfilment f, CancellationToken ct) => f.HintsAsync(id, ct));
        requests.MapPost("/{id:guid}/extension", (Guid id, ExtensionInput input, DataRequestService s, CancellationToken ct) => s.ExtendAsync(id, input, ct));
        requests.MapPost("/{id:guid}/answer", (Guid id, AnswerInput input, DataRequestService s, CancellationToken ct) => s.AnswerAsync(id, input, ct));
        requests.MapPost("/{id:guid}/withdraw-photo-consent", async (Guid id, DataRequestService s, CancellationToken ct) =>
            new { withdrawn = await s.WithdrawPhotoConsentAsync(id, ct) });
        requests.MapPost("/{id:guid}/stop-mails", async (Guid id, DataRequestService s, CancellationToken ct) =>
        {
            await s.StopMailsAsync(id, ct);
            return Results.NoContent();
        });
        requests.MapGet("/{id:guid}/export", async (Guid id, RequestFulfilment s, TimeProvider clock, IOptions<JsonOptions> json, CancellationToken ct) =>
        {
            var data = await s.ExportAsync(id, ct);
            var options = new JsonSerializerOptions(json.Value.SerializerOptions) { WriteIndented = true };
            return Results.File(JsonSerializer.SerializeToUtf8Bytes(data, options), "application/json", $"datenauskunft-{ClubTime.Today(clock):yyyy-MM-dd}.json");
        });
        requests.MapGet("/{id:guid}/erasure", (Guid id, RequestFulfilment s, CancellationToken ct) => s.PreviewAsync(id, ct));
        requests.MapPost("/{id:guid}/erasure", async (Guid id, EraseInput input, RequestFulfilment s, CancellationToken ct) => new { answerText = await s.EraseAsync(id, input, ct) });

        // UC-P-05
        var information = p.MapGroup("/information");
        information.MapGet("/", (PrivacyInformationService s, CancellationToken ct) => s.ListAsync(ct));
        information.MapGet("/draft", async (PrivacyInformationService s, CancellationToken ct) => new { text = await s.DraftAsync(ct) });
        information.MapPost("/", (PublishInput input, ClaimsPrincipal user, ICurrentActor actor, PrivacyInformationService s, CancellationToken ct) =>
            s.PublishAsync(input, Approver(user, actor), ct));
        p.MapGet("/consent-texts", async (VereinsDb db, CancellationToken ct) =>
            await db.ConsentTextVersions.AsNoTracking().OrderByDescending(v => v.RecordedAt).ToListAsync(ct));

        // UC-P-06
        var reviews = p.MapGroup("/reviews");
        reviews.MapGet("/", (PrivacyReviewService s, CancellationToken ct) => s.ListAsync(ct));
        reviews.MapGet("/status", (PrivacyReviewService s, CancellationToken ct) => s.StatusAsync(ct));
        p.MapPost("/security-checks", (SecurityCheckInput input, VereinsDb db, ICurrentActor actor, TimeProvider clock, CancellationToken ct) =>
            SecurityChecks.RecordAsync(db, input, actor.Name, clock.GetUtcNow(), ct));
        reviews.MapPost("/", (PrivacyReviewService s, CancellationToken ct) => s.StartAsync(ct));
        reviews.MapGet("/{id:guid}", async (Guid id, PrivacyReviewService s, CancellationToken ct) => await s.GetAsync(id, ct) is { } r ? Results.Ok(r) : Results.NotFound());
        reviews.MapDelete("/{id:guid}", async (Guid id, PrivacyReviewService s, CancellationToken ct) =>
        {
            await s.DiscardAsync(id, ct);
            return Results.NoContent();
        });
        reviews.MapPut("/{id:guid}/items/{key}", (Guid id, string key, ReviewItemInput input, PrivacyReviewService s, CancellationToken ct) => s.SetItemAsync(id, key, input, ct));
        reviews.MapPut("/{id:guid}/backup-test", (Guid id, BackupTestInput input, PrivacyReviewService s, CancellationToken ct) => s.SetBackupAsync(id, input, ct));
        reviews.MapPut("/{id:guid}/assessments", (Guid id, AssessmentInput input, PrivacyReviewService s, CancellationToken ct) => s.SetAssessmentAsync(id, input, ct));
        reviews.MapDelete("/{id:guid}/assessments/{assessmentId:guid}", (Guid id, Guid assessmentId, PrivacyReviewService s, CancellationToken ct) => s.DeleteAssessmentAsync(id, assessmentId, ct));
        reviews.MapPost("/{id:guid}/complete", (Guid id, CompleteReviewInput input, ClaimsPrincipal user, ICurrentActor actor, PrivacyReviewService s, CancellationToken ct) =>
            s.CompleteAsync(id, input, Approver(user, actor), ct));
        reviews.MapGet("/{id:guid}/review.pdf", async (Guid id, PrivacyReviewService s, IOptions<ClubOptions> club, CancellationToken ct) =>
        {
            if (await s.GetAsync(id, ct) is not { } r) return Results.NotFound();
            if (!r.Completed) throw new DomainException("Das PDF gibt es erst, wenn die Prüfung abgeschlossen ist.");
            return Results.File(PrivacyReviewPdf.Render(club.Value, r), "application/pdf", $"Jahrespruefung-Datenschutz-{r.Number}.pdf");
        });

        // UC-P-04
        var breaches = api.MapGroup("/privacy/breaches").RequireAuthorization(BreachPolicy);
        breaches.MapGet("/", (BreachService s, CancellationToken ct) => s.ListAsync(ct));
        breaches.MapPost("/", (BreachInput input, BreachService s, CancellationToken ct) => s.AddAsync(input, ct));
        breaches.MapPut("/{id:guid}", (Guid id, BreachInput input, BreachService s, CancellationToken ct) => s.UpdateAsync(id, input, ct));
        breaches.MapPost("/{id:guid}/risk", (Guid id, RiskInput input, BreachService s, CancellationToken ct) => s.AssessAsync(id, input, ct));
        breaches.MapPost("/{id:guid}/report", (Guid id, ReportDecisionInput input, BreachService s, CancellationToken ct) => s.DecideReportAsync(id, input, ct));
        breaches.MapPost("/{id:guid}/persons", (Guid id, PersonsInput input, BreachService s, CancellationToken ct) => s.PersonsAsync(id, input, ct));
        breaches.MapPost("/{id:guid}/close", (Guid id, BreachService s, CancellationToken ct) => s.CloseAsync(id, ct));
        breaches.MapGet("/{id:guid}/notification-text", async (Guid id, BreachService s, CancellationToken ct) => new { text = await s.NotificationTextAsync(id, ct) });
        breaches.MapGet("/{id:guid}/history", (Guid id, BreachService s, CancellationToken ct) => s.HistoryAsync(id, ct));
        return api;
    }
}
