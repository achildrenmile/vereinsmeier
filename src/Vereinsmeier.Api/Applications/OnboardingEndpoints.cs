namespace Vereinsmeier.Api.Applications;

/// <summary>UC-M-06, M-10: checklist, login invitation, consent revocation.</summary>
public static class OnboardingEndpoints
{
    public static IServiceCollection AddOnboarding(this IServiceCollection services) => services;

    public static RouteGroupBuilder MapOnboarding(this RouteGroupBuilder api) => api;
}
