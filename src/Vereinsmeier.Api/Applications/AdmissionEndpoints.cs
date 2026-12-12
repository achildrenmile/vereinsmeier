using System.Security.Claims;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

/// <summary>UC-M-02, M-02a, M-08, M-09: decision, payment, admission, course fee.</summary>
public static class AdmissionEndpoints
{
    public static IServiceCollection AddAdmission(this IServiceCollection services) => services
        .AddScoped<AdmissionMails>()
        .AddScoped<PaymentSuggestions>()
        .AddScoped<AdmissionService>()
        .AddScoped<IDailyMemberJob, ApplicationPaymentJob>();

    public static RouteGroupBuilder MapAdmission(this RouteGroupBuilder api)
    {
        var application = api.MapGroup("/membership-applications/{id:guid}").RequireAuthorization(Policies.Praesidium);
        application.MapPost("/acceptance-preview", async (Guid id, AcceptancePreviewInput input, AdmissionService s, CancellationToken ct) =>
            await s.PreviewAcceptanceAsync(id, input, ct));
        application.MapPost("/accept", async (Guid id, AcceptInput input, ClaimsPrincipal user, AdmissionService s, CancellationToken ct) =>
        {
            await s.AcceptAsync(id, input, Members.AccountIdentity.VerifiedEmail(user), ct);
            return Results.NoContent();
        });
        application.MapGet("/rejection-preview", async (Guid id, AdmissionService s, CancellationToken ct) => await s.PreviewRejectionAsync(id, ct));
        application.MapPost("/reject", async (Guid id, RejectInput input, ClaimsPrincipal user, AdmissionService s, CancellationToken ct) =>
        {
            await s.RejectAsync(id, input, Members.AccountIdentity.VerifiedEmail(user), ct);
            return Results.NoContent();
        });
        application.MapPost("/close", async (Guid id, CloseInput input, AdmissionService s, CancellationToken ct) =>
        {
            await s.CloseAsync(id, input.InternalNote, ct);
            return Results.NoContent();
        });
        application.MapGet("/payment-suggestions", async (Guid id, AdmissionService s, CancellationToken ct) => await s.SuggestPaymentsAsync(id, ct));
        application.MapPost("/confirm-payment", async (Guid id, ConfirmPaymentInput input, AdmissionService s, CancellationToken ct) =>
        {
            await s.ConfirmPaymentAsync(id, input, ct);
            return Results.NoContent();
        });
        return api;
    }
}
