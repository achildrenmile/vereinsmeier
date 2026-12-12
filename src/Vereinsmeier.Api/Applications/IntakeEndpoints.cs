namespace Vereinsmeier.Api.Applications;

/// <summary>UC-M-01: public form, confirmation, paper entry, application list and documents.</summary>
public static class IntakeEndpoints
{
    public static IServiceCollection AddApplicationIntake(this IServiceCollection services) => services;

    public static RouteGroupBuilder MapApplicationIntake(this RouteGroupBuilder api) => api;
}
