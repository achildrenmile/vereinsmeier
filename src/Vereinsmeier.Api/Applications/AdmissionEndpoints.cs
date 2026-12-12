namespace Vereinsmeier.Api.Applications;

/// <summary>UC-M-02, M-02a, M-08, M-09: decision, payment, admission, course fee.</summary>
public static class AdmissionEndpoints
{
    public static IServiceCollection AddAdmission(this IServiceCollection services) => services;

    public static RouteGroupBuilder MapAdmission(this RouteGroupBuilder api) => api;
}
