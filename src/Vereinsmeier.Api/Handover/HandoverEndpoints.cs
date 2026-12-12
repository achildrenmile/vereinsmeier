using Microsoft.Extensions.Options;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Handover;

/// <summary>UC-G-03: Präsidium only; the departing person sees the own checklist (and its record) while the login is linked.</summary>
public static class HandoverEndpoints
{
    public static IServiceCollection AddHandover(this IServiceCollection services) => services
        .AddScoped<HandoverService>()
        // The one line that connects the open tasks (UC-B-05): replace NoTasks by the task module's implementation.
        .AddScoped<IHandoverTaskSource, NoTasks>()
        .AddScoped<IDailyMemberJob, HandoverReminderJob>()
        .AddScoped<IDailyMemberJob, HandoverRetentionJob>();

    public static RouteGroupBuilder MapHandover(this RouteGroupBuilder api)
    {
        var me = api.MapGroup("/me/handover").RequireAuthorization(Policies.LinkedMember);
        me.MapGet("/", (HttpContext http, HandoverService s, CancellationToken ct) => s.OfMemberAsync(LinkedMemberHandler.Member(http).Id, ct));
        me.MapGet("/{id:guid}/record.pdf", async (Guid id, HttpContext http, HandoverService s, IOptions<ClubOptions> club, TimeProvider clock, CancellationToken ct) =>
            (await s.OfMemberAsync(LinkedMemberHandler.Member(http).Id, ct)).FirstOrDefault(c => c.Id == id) is { } c
                ? Results.File(Documents.HandoverRecordPdf.Render(club.Value, c, ClubTime.Today(clock)), "application/pdf", "Uebergabe-Protokoll.pdf")
                : Results.NotFound());

        var g = api.MapGroup("/handover").RequireAuthorization(Policies.Praesidium);
        g.MapGet("/entries", (HandoverService s, CancellationToken ct) => s.EntriesAsync(ct));
        g.MapPost("/entries", (EntrustedInput input, HandoverService s, CancellationToken ct) => s.AddEntryAsync(input, ct));
        g.MapPut("/entries/{id:guid}", (Guid id, EntrustedInput input, HandoverService s, CancellationToken ct) => s.UpdateEntryAsync(id, input, ct));
        g.MapDelete("/entries/{id:guid}", async (Guid id, HandoverService s, CancellationToken ct) => { await s.DeleteEntryAsync(id, ct); return Results.NoContent(); });
        g.MapGet("/warnings", async (HandoverService s, CancellationToken ct) => new { warnings = await s.WarningsAsync(ct) });
        g.MapGet("/suggestions", (HandoverService s, CancellationToken ct) => s.SuggestionsAsync(ct));
        g.MapGet("/preview/{memberId:guid}", (Guid memberId, Guid? officeTermId, HandoverService s, CancellationToken ct) => s.PreviewAsync(memberId, officeTermId, ct));
        g.MapGet("/checklists", (HandoverService s, CancellationToken ct) => s.ListAsync(ct));
        g.MapPost("/checklists", (StartInput input, HandoverService s, CancellationToken ct) => s.StartAsync(input, ct));
        g.MapGet("/checklists/{id:guid}", async (Guid id, HandoverService s, CancellationToken ct) => await s.GetAsync(id, ct) is { } c ? Results.Ok(c) : Results.NotFound());
        g.MapPost("/checklists/{id:guid}/items", (Guid id, NewItemInput input, HandoverService s, CancellationToken ct) => s.AddItemAsync(id, input, ct));
        g.MapPut("/checklists/{id:guid}/items/{itemId:guid}", (Guid id, Guid itemId, ItemEdit input, HandoverService s, CancellationToken ct) => s.EditItemAsync(id, itemId, input, ct));
        g.MapDelete("/checklists/{id:guid}/items/{itemId:guid}", (Guid id, Guid itemId, HandoverService s, CancellationToken ct) => s.RemoveItemAsync(id, itemId, ct));
        g.MapPost("/checklists/{id:guid}/items/{itemId:guid}/tick", (Guid id, Guid itemId, TickInput input, HandoverService s, CancellationToken ct) => s.TickAsync(id, itemId, input, ct));
        g.MapPost("/checklists/{id:guid}/refresh", async (Guid id, HandoverService s, CancellationToken ct) =>
        {
            var (checklist, added) = await s.RefreshAsync(id, ct);
            return new { checklist, added };
        });
        g.MapPost("/checklists/{id:guid}/close", (Guid id, HttpContext http, HandoverService s, CancellationToken ct) => s.CloseAsync(id, http.User, ct));
        g.MapGet("/checklists/{id:guid}/record.pdf", async (Guid id, HandoverService s, IOptions<ClubOptions> club, TimeProvider clock, CancellationToken ct) =>
            await s.GetAsync(id, ct) is { } c
                ? Results.File(Documents.HandoverRecordPdf.Render(club.Value, c, ClubTime.Today(clock)), "application/pdf", "Uebergabe-Protokoll.pdf")
                : Results.NotFound());
        g.MapGet("/settings", (IOptionsSnapshot<ClubOptions> club) => club.Value.Handover);
        g.MapPut("/settings", async (HandoverOptions input, SettingsService s, CancellationToken ct) => await s.SaveHandoverAsync(input, ct));
        return api;
    }
}
