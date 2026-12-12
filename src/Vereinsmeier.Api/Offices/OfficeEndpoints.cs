using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Offices;

/// <summary>UC-G-01 and UC-G-02: Präsidium only, except the current functions with their names for every member.</summary>
public static class OfficeEndpoints
{
    public static IServiceCollection AddOffices(this IServiceCollection services, bool runWorker)
    {
        if (runWorker) services.AddHostedService<OfficeSyncWorker>();
        return services
        .AddScoped<OfficeDirectory>()
        .AddScoped<OfficeService>()
        .AddScoped<AuthorityReportService>()
        .AddScoped<OfficeSync>()
        .AddScoped<IDailyMemberJob, ReportDetailDeletionJob>()
        .AddScoped<IDailyMemberJob, OfficeReminderJob>()
        .AddScoped<IDailyMemberJob, AuthorityReportReminderJob>();
    }

    /// <summary>Configured functions replace the defaults; binding would append them.</summary>
    public static void BindFunctions(OfficeOptions o, IConfigurationSection club)
    {
        var section = club.GetSection("Offices:Functions");
        if (section.Exists()) o.Functions = section.Get<List<OfficeFunctionOption>>()!;
    }

    public static RouteGroupBuilder MapOffices(this RouteGroupBuilder api)
    {
        api.MapGet("/offices/current", (OfficeDirectory d, CancellationToken ct) => d.CurrentAsync(ct)).RequireAuthorization(Policies.LinkedMember);

        var g = api.MapGroup("/offices").RequireAuthorization(Policies.Praesidium);
        g.MapGet("/", (OfficeService s, CancellationToken ct) => s.OverviewAsync(ct));
        g.MapGet("/changes", (VereinsDb db, CancellationToken ct) => OfficeHistory.ReadAsync(db, ct));
        g.MapGet("/warnings", async (OfficeService s, AuthorityReportService r, CancellationToken ct) =>
            new { offices = (await s.OverviewAsync(ct)).Warnings, reports = await r.WarningsAsync(ct) });
        g.MapGet("/agenda-suggestions", (DateOnly? on, OfficeDirectory d, CancellationToken ct) => d.AgendaAsync(on, ct));
        g.MapPost("/check", (OfficeTermInput input, OfficeService s, CancellationToken ct) => s.CheckAsync(input, ct));
        g.MapPost("/", async (OfficeTermInput input, OfficeService s, CancellationToken ct) => Results.Ok(new { id = (await s.CreateAsync(input, ct)).Id }));
        g.MapPost("/{id:guid}/confirm", async (Guid id, ConfirmOfficeInput input, OfficeService s, CancellationToken ct) => { await s.ConfirmAsync(id, input.ResolutionId, ct); return Results.NoContent(); });
        g.MapPost("/{id:guid}/resign", async (Guid id, ResignInput input, OfficeService s, CancellationToken ct) => { await s.ResignAsync(id, input, ct); return Results.NoContent(); });
        g.MapPost("/{id:guid}/end", async (Guid id, EndOfficeInput input, OfficeService s, CancellationToken ct) => { await s.EndAsync(id, input, ct); return Results.NoContent(); });
        g.MapPost("/{id:guid}/undo-end", async (Guid id, OfficeService s, CancellationToken ct) => { await s.UndoEndAsync(id, ct); return Results.NoContent(); });
        g.MapPost("/{id:guid}/role-granted", async (Guid id, OfficeService s, CancellationToken ct) => { await s.NoteRoleAsync(id, true, ct); return Results.NoContent(); });
        g.MapPost("/{id:guid}/role-withdrawn", async (Guid id, OfficeService s, CancellationToken ct) => { await s.NoteRoleAsync(id, false, ct); return Results.NoContent(); });
        g.MapDelete("/{id:guid}", async (Guid id, OfficeService s, CancellationToken ct) => { await s.DeleteAsync(id, ct); return Results.NoContent(); });
        g.MapPost("/unrecorded/{memberId:guid}/clear", async (Guid memberId, OfficeService s, CancellationToken ct) => { await s.ClearUnrecordedAsync(memberId, ct); return Results.NoContent(); });

        var r = api.MapGroup("/authority-reports").RequireAuthorization(Policies.Praesidium);
        r.MapGet("/", (AuthorityReportService s, CancellationToken ct) => s.OverviewAsync(ct));
        r.MapPost("/", async (AuthorityReportInput input, AuthorityReportService s, CancellationToken ct) => Results.Ok(new { id = await s.CreateAsync(input, ct) }));
        r.MapPut("/service-address", async (ServiceAddressInput input, AuthorityReportService s, CancellationToken ct) => { await s.SetServiceAddressAsync(input, ct); return Results.NoContent(); });
        r.MapPut("/{id:guid}/details", async (Guid id, ReportDetailsInput input, AuthorityReportService s, CancellationToken ct) => { await s.DetailsAsync(id, input, ct); return Results.NoContent(); });
        r.MapGet("/{id:guid}/text", async (Guid id, AuthorityReportService s, CancellationToken ct) => new { text = await s.TextAsync(id, ct) });
        r.MapGet("/{id:guid}/report.pdf", async (Guid id, AuthorityReportService s, CancellationToken ct) => Results.File(await s.PdfAsync(id, ct), "application/pdf", "Meldung-Vereinsbehoerde.pdf"));
        r.MapPost("/{id:guid}/done", async (Guid id, ReportDoneInput input, AuthorityReportService s, CancellationToken ct) => { await s.DoneAsync(id, input, ct); return Results.NoContent(); });
        r.MapPost("/{id:guid}/not-needed", async (Guid id, ReportNotNeededInput input, AuthorityReportService s, CancellationToken ct) => { await s.NotNeededAsync(id, input.Reason, ct); return Results.NoContent(); });
        r.MapPost("/{id:guid}/reopen", async (Guid id, AuthorityReportService s, CancellationToken ct) => { await s.ReopenAsync(id, ct); return Results.NoContent(); });
        r.MapPost("/{id:guid}/statutes-usable", async (Guid id, StatutesUsableInput input, AuthorityReportService s, CancellationToken ct) => { await s.StatutesUsableAsync(id, input.From, ct); return Results.NoContent(); });
        return api;
    }

    public static void AddOffices(this ModelBuilder b)
    {
        b.Entity<OfficeTerm>(e =>
        {
            e.HasIndex(t => t.MemberId);
            e.Property(t => t.Appointment).HasConversion<string>();
            e.Property(t => t.EndReason).HasConversion<string>();
            // Postgres xmin as row version: two people cannot change the same term at once.
            e.Property<uint>("Version").IsRowVersion();
        });
        b.Entity<AuthorityReport>(e =>
        {
            e.HasIndex(r => new { r.OfficeTermId, r.Kind }).IsUnique();
            e.HasIndex(r => r.ResolutionId).IsUnique();
            e.HasIndex(r => r.Status);
            e.Property(r => r.Kind).HasConversion<string>();
            e.Property(r => r.Status).HasConversion<string>();
            e.Property(r => r.Channel).HasConversion<string>();
            e.Property<uint>("Version").IsRowVersion();
        });
        b.Entity<ClubServiceAddress>();
    }
}
