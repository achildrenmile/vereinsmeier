using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

public sealed record TypeChangeInput(MemberType Type, Guid ResolutionId);

/// <summary>Member lifecycle (UC-M-01..05): notifications, type change by resolution, termination letter.</summary>
public static class MemberLifecycleEndpoints
{
    public static IServiceCollection AddMemberLifecycle(this IServiceCollection services, bool runWorker)
    {
        services.AddScoped<MemberNotifier>();
        services.AddScoped<MemberLifecycleService>();
        if (runWorker) services.AddHostedService<MemberDailyJobWorker>();
        return services;
    }

    public static RouteGroupBuilder MapMemberLifecycle(this RouteGroupBuilder api)
    {
        var members = api.MapGroup("/members").RequireAuthorization(Policies.Praesidium);
        members.MapGet("/{id:guid}/lifecycle", async (Guid id, MemberLifecycleService s, CancellationToken ct) =>
            await s.GetAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());
        members.MapPost("/{id:guid}/type", async (Guid id, TypeChangeInput input, MemberLifecycleService s, CancellationToken ct) =>
        {
            await s.ChangeTypeAsync(id, input.Type, input.ResolutionId, ct);
            return Results.Ok(await s.GetAsync(id, ct));
        });
        members.MapGet("/{id:guid}/termination-letter.pdf", async (Guid id, MemberLifecycleService s, CancellationToken ct) =>
            await s.TerminationLetterAsync(id, ct) is { } letter
                ? Results.File(letter.Pdf, "application/pdf", letter.FileName)
                : Results.NotFound());
        return api;
    }
}
