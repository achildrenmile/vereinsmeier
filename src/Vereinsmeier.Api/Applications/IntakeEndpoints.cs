using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

public sealed record TokenInput(string? Token);

/// <summary>UC-M-01: public form, confirmation, paper entry, application list and documents.</summary>
public static class IntakeEndpoints
{
    public static IServiceCollection AddApplicationIntake(this IServiceCollection services) => services
        .AddSingleton<ApplicationChallenge>()
        .AddSingleton<ApplicationLimits>()
        .AddScoped<ApplicationIntake>()
        .AddScoped<ApplicationQueries>()
        .AddScoped<ApplicationDeletionJob>()
        .AddScoped<IDailyMemberJob>(sp => sp.GetRequiredService<ApplicationDeletionJob>());

    public static RouteGroupBuilder MapApplicationIntake(this RouteGroupBuilder api)
    {
        var open = api.MapGroup("/applications").AllowAnonymous();
        open.AddEndpointFilter(async (ctx, next) =>
        {
            try
            {
                return await next(ctx);
            }
            catch (ApplicationLimitException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode);
            }
        });
        open.MapGet("/form", async (IOptions<ClubOptions> club, VereinsDb db, CancellationToken ct) =>
            FormDto.From(club.Value, await Privacy.PrivacyInformationService.CurrentNumberAsync(db, ct)));
        open.MapGet("/challenge", (ApplicationChallenge c, IOptions<ClubOptions> club) =>
        {
            ApplicationIntake.EnsureOpen(club.Value);
            return c.Issue();
        });
        open.MapPost("/", async (ApplicationForm form, ApplicationChallenge challenge, ApplicationIntake intake, IOptions<ClubOptions> club, CancellationToken ct) =>
        {
            ApplicationIntake.EnsureOpen(club.Value);
            // Honeypot: the hidden "website" field is only filled in by bots; answer as if saved.
            if (string.IsNullOrEmpty(form.Website))
            {
                var ticket = challenge.Verify(form.Challenge, form.Nonce);
                var draft = intake.Validate(form);
                challenge.Consume(ticket);
                await intake.SubmitAsync(draft, ct);
            }
            return Results.Created("", new { });
        }).RequireRateLimiting(RateLimits.Applications).WithMetadata(new RequestSizeLimitAttribute(ApplicationRules.MaxRequestBytes));
        open.MapPost("/confirmation", (TokenInput input, ApplicationIntake intake, CancellationToken ct) => intake.DescribeAsync(input.Token, ct))
            .RequireRateLimiting(RateLimits.Confirmations).WithMetadata(new RequestSizeLimitAttribute(RequestLimits.Token));
        open.MapPost("/confirm", (TokenInput input, ApplicationIntake intake, CancellationToken ct) => intake.ConfirmAsync(input.Token, ct))
            .RequireRateLimiting(RateLimits.Confirmations).WithMetadata(new RequestSizeLimitAttribute(RequestLimits.Token));

        var applications = api.MapGroup("/membership-applications").RequireAuthorization(Policies.Praesidium);
        applications.MapGet("/", (ApplicationStatus? status, ApplicationQueries q, CancellationToken ct) => q.ListAsync(status, ct));
        applications.MapPost("/", async (ApplicationForm form, ApplicationIntake intake, CancellationToken ct) =>
            Results.Created("", new { id = await intake.EnterPaperAsync(intake.Validate(form, paper: true), ct) }))
            .WithMetadata(new RequestSizeLimitAttribute(ApplicationRules.MaxRequestBytes));
        applications.MapGet("/{id:guid}", async (Guid id, ApplicationQueries q, CancellationToken ct) =>
            await q.GetAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());
        applications.MapGet("/{id:guid}/application.pdf", async (Guid id, ApplicationQueries q, CancellationToken ct) =>
            await q.PdfAsync(id, ct) is { } pdf ? Results.File(pdf, "application/pdf", "Mitgliedsantrag.pdf") : Results.NotFound());
        // A file name makes it an attachment: an uploaded file is never shown inside the app's origin.
        applications.MapGet("/{id:guid}/proof", async (Guid id, ApplicationQueries q, CancellationToken ct) =>
            await q.ProofAsync(id, ct) is var (content, type, name) ? Results.File(content, type, name) : Results.NotFound());
        return api;
    }
}
