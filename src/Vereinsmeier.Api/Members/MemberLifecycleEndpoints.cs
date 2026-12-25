using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

/// <param name="Date">The real date; null: unknown.</param>
public sealed record EntryDateInput(DateOnly? Date);

public sealed record TypeChangeInput(MemberType Type, Guid ResolutionId, bool ConfirmWarnings = false);

/// <summary>Member lifecycle (UC-M-01..05): notifications, type change by resolution, termination letter.</summary>
public static class MemberLifecycleEndpoints
{
    public static IServiceCollection AddMemberLifecycle(this IServiceCollection services, bool runWorker)
    {
        services.AddScoped<MemberNotifier>();
        services.AddScoped<MemberLifecycleService>().AddScoped<FeeCategoryService>().AddScoped<MembershipEndingService>().AddScoped<MemberCorrectionService>();
        if (runWorker) services.AddHostedService<ExitWorker>().AddHostedService<MemberDailyJobWorker>();
        return services;
    }

    public static RouteGroupBuilder MapMemberLifecycle(this RouteGroupBuilder api)
    {
        var members = api.MapGroup("/members").RequireAuthorization(Policies.Praesidium);
        members.MapGet("/{id:guid}/lifecycle", async (Guid id, MemberLifecycleService s, CancellationToken ct) =>
            await s.GetAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound());
        members.MapPost("/{id:guid}/type", async (Guid id, TypeChangeInput input, MemberLifecycleService s, CancellationToken ct) =>
        {
            await s.ChangeTypeAsync(id, input.Type, input.ResolutionId, input.ConfirmWarnings, ct);
            return Results.Ok(await s.GetAsync(id, ct));
        });
        members.MapPut("/{id:guid}/entry-date", async (Guid id, EntryDateInput input, MemberLifecycleService s, CancellationToken ct) =>
            MemberDto.From(await s.SetEntryDateAsync(id, input.Date, ct)));
        // The person in the address pays for the household from now on (UC-M-08, UC-M-11).
        members.MapPost("/{id:guid}/household-payer", async (Guid id, MemberLifecycleService s, CancellationToken ct) =>
        {
            await s.ChangePayerAsync(id, ct);
            return Results.Ok(await s.GetAsync(id, ct));
        });
        // A voluntary exit that has not taken effect yet (UC-M-05).
        members.MapPost("/{id:guid}/exit/withdraw", async (Guid id, MemberService s, CancellationToken ct) => MemberDto.From(await s.WithdrawExitAsync(id, ct)));
        members.MapGet("/export.csv", async (VereinsDb db, MemberStatus? status, MemberType? type, string? q, CancellationToken ct) =>
            Results.File(MemberCsv.Render((await db.Members.AsNoTracking()
                .Where(m => m.AnonymisedAt == null && (status == null || m.Status == status) && (type == null || m.Type == type))
                .OrderBy(m => m.Number).ThenBy(m => m.LastName).ToListAsync(ct)).Where(m => MemberCsv.Matches(m, q))), "text/csv; charset=utf-8", "mitglieder.csv"));
        api.MapGet("/member-types", (IOptions<ClubOptions> club) => MemberTypeDto.AllFrom(club.Value)).RequireAuthorization(Policies.Praesidium);
        members.MapGet("/{id:guid}/termination-letter.pdf", async (Guid id, MemberLifecycleService s, CancellationToken ct) =>
            await s.TerminationLetterAsync(id, ct) is { } letter
                ? Results.File(letter.Pdf, "application/pdf", letter.FileName)
                : Results.NotFound());
        return api.MapMemberCorrections().MapFeeCategories().MapMembershipEndings();
    }
}
