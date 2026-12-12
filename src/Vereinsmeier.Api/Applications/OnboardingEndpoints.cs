using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

/// <summary>UC-M-06, M-10: checklist, login invitation, consent revocation.</summary>
public static class OnboardingEndpoints
{
    public static IServiceCollection AddOnboarding(this IServiceCollection services)
    {
        services.AddOptions<LoginAccountOptions>().BindConfiguration("Identity");
        // No request logging: the URLs contain email addresses. No redirects: the client secret must not follow them.
        services.AddHttpClient<ILoginAccounts, KeycloakAccounts>(c => c.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddScoped<LoginInvitations>();
        services.AddScoped<OnboardingService>();
        services.AddScoped<MemberDeclarations>();
        services.AddScoped<IAdmissionFollowUp, OnboardingFollowUp>();
        services.AddScoped<IDailyMemberJob, OnboardingReminderJob>();
        services.AddHostedService<LoginInvitationWorker>();
        return services;
    }

    public static RouteGroupBuilder MapOnboarding(this RouteGroupBuilder api)
    {
        var onboarding = api.MapGroup("/onboarding").RequireAuthorization(Policies.Praesidium);
        onboarding.MapGet("/", (OnboardingService s, CancellationToken ct) => s.ListAsync(ct));
        onboarding.MapPost("/items/{id:guid}/done", async (Guid id, OnboardingService s, CancellationToken ct) =>
        {
            await s.DoneAsync(id, ct);
            return Results.NoContent();
        });
        onboarding.MapPost("/items/{id:guid}/reopen", async (Guid id, OnboardingService s, CancellationToken ct) =>
        {
            await s.ReopenAsync(id, ct);
            return Results.NoContent();
        });
        onboarding.MapPost("/members/{memberId:guid}/invite", async (Guid memberId, LoginInvitations s, CancellationToken ct) =>
        {
            await s.InviteAsync(memberId, ct);
            return Results.Ok(new { login = LoginState.Invited });
        });

        var me = api.MapGroup("/me/declarations").RequireAuthorization(Policies.LinkedMember);
        me.MapGet("/", (HttpContext http, MemberDeclarations s, CancellationToken ct) => s.ListAsync(LinkedMemberHandler.Member(http), ct));
        me.MapPost("/{id:guid}/revoke", async (Guid id, HttpContext http, MemberDeclarations s, CancellationToken ct) =>
            await s.RevokeAsync(LinkedMemberHandler.Member(http), id, ct) is { } d ? Results.Ok(d) : Results.NotFound());
        return api;
    }
}
