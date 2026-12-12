using System.Security.Claims;
using Vereinsmeier.Api.Applications;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Tasks;

/// <summary>UC-B-05. The Präsidium sees and changes all tasks; everybody else only the own ones under /api/me.</summary>
public static class TaskEndpoints
{
    public static IServiceCollection AddTasks(this IServiceCollection services) => services
        .AddScoped<TaskPeople>()
        .AddScoped<TaskMails>()
        .AddScoped<TaskService>()
        .AddScoped<IDailyMemberJob, TaskReminderJob>()
        .AddScoped<IDailyMemberJob, TaskDeletionJob>();

    public static RouteGroupBuilder MapTasks(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/tasks").RequireAuthorization(Policies.Praesidium);
        g.MapGet("/", async ([AsParameters] TaskFilter filter, ClaimsPrincipal user, TaskPeople people, TaskService s, CancellationToken ct) =>
            await s.ListAsync(filter, await people.MemberIdAsync(user, ct), ct));
        g.MapPost("/", async (TaskInput input, ClaimsPrincipal user, TaskPeople people, TaskService s, CancellationToken ct) =>
            await s.CreateAsync(input, await people.MemberIdAsync(user, ct), ct));
        g.MapPut("/{id:guid}", async (Guid id, TaskEdit input, ClaimsPrincipal user, TaskPeople people, TaskService s, CancellationToken ct) =>
            await s.UpdateAsync(id, input, await people.MemberIdAsync(user, ct), ct));
        g.MapPost("/{id:guid}/done", async (Guid id, TaskClosing input, ClaimsPrincipal user, TaskPeople people, TaskService s, CancellationToken ct) =>
            await s.CloseAsync(id, ClubTaskStatus.Done, input, await people.MemberIdAsync(user, ct), ct));
        g.MapPost("/{id:guid}/drop", async (Guid id, TaskClosing input, ClaimsPrincipal user, TaskPeople people, TaskService s, CancellationToken ct) =>
            await s.CloseAsync(id, ClubTaskStatus.Dropped, input, await people.MemberIdAsync(user, ct), ct));
        g.MapGet("/people", (TaskPeople people, CancellationToken ct) => people.ListAsync(ct));
        g.MapGet("/agenda-suggestions", (TaskService s, CancellationToken ct) => s.AgendaSuggestionsAsync(ct));
        g.MapGet("/questions", (TaskService s, CancellationToken ct) => s.QuestionsAsync(ct));
        g.MapPost("/questions/{resolutionId:guid}/no-task", async (Guid resolutionId, TaskService s, CancellationToken ct) =>
        {
            await s.AnswerNoTaskAsync(resolutionId, ct);
            return Results.NoContent();
        });

        // Any login: without a linked member the list is empty.
        api.MapGet("/me/tasks", async (ClaimsPrincipal user, TaskPeople people, TaskService s, CancellationToken ct) =>
            await s.MineAsync(await people.MemberIdAsync(user, ct), ct)).RequireAuthorization();
        api.MapPost("/me/tasks/{id:guid}/done", async (Guid id, TaskClosing input, HttpContext http, TaskService s, CancellationToken ct) =>
        {
            await s.CloseOwnAsync(id, input, LinkedMemberHandler.Member(http).Id, ct);
            return Results.NoContent();
        }).RequireAuthorization(Policies.LinkedMember);
        return api;
    }
}
