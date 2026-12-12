using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Auditors;

/// <summary>UC-K-05: auditor terms, Präsidium only.</summary>
public static class AuditorEndpoints
{
    public static IServiceCollection AddAuditors(this IServiceCollection services) => services
        .AddScoped<AuditorDirectory>()
        .AddScoped<AuditorIndependence>()
        .AddScoped<AuditorService>()
        .AddScoped<IDailyMemberJob, AuditorReminderJob>();

    public static RouteGroupBuilder MapAuditors(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/auditors").RequireAuthorization(Policies.Praesidium);
        g.MapGet("/", (AuditorService s, CancellationToken ct) => s.OverviewAsync(ct));
        g.MapPost("/check", (AuditorTermInput input, AuditorService s, CancellationToken ct) => s.CheckAsync(input, ct));
        g.MapPost("/", async (AuditorTermInput input, AuditorService s, CancellationToken ct) => Results.Ok(new { id = (await s.CreateAsync(input, ct)).Id }));
        g.MapPost("/{id:guid}/end", async (Guid id, AuditorEndInput input, AuditorService s, CancellationToken ct) => { await s.EndAsync(id, input, ct); return Results.NoContent(); });
        g.MapPost("/{id:guid}/role-granted", async (Guid id, AuditorService s, CancellationToken ct) => { await s.NoteRoleAsync(id, true, ct); return Results.NoContent(); });
        g.MapPost("/{id:guid}/role-withdrawn", async (Guid id, AuditorService s, CancellationToken ct) => { await s.NoteRoleAsync(id, false, ct); return Results.NoContent(); });
        g.MapPut("/{id:guid}/contact", async (Guid id, AuditorContactInput input, AuditorService s, CancellationToken ct) => { await s.ChangeContactAsync(id, input, ct); return Results.NoContent(); });
        g.MapDelete("/{id:guid}", async (Guid id, AuditorService s, CancellationToken ct) => { await s.DeleteAsync(id, ct); return Results.NoContent(); });
        g.MapGet("/{id:guid}/export", (Guid id, AuditorService s, CancellationToken ct) => s.ExportAsync(id, ct));
        return api;
    }
}
