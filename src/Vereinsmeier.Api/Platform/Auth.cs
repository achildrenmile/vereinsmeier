using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;

namespace Vereinsmeier.Api.Platform;

public static class Roles
{
    public const string Praesident = "praesident";
    public const string Vizepraesident = "vizepraesident";
    public const string Kassier = "kassier";
    public const string Rechnungspruefer = "rechnungspruefer";
    public const string Mitglied = "mitglied";
    public const string Admin = "admin";
}

public static class Policies
{
    public const string Praesidium = "praesidium";
    public const string Finance = "finance";
    /// <summary>
    /// Finance roles, and Rechnungsprüfer within the fiscal years of their term. An endpoint without {year} in its path
    /// must name its source with <see cref="Auditors.AuditorAuthorization.FiscalYear"/>, otherwise auditors are refused.
    /// </summary>
    public const string FinanceRead = "finance-read";
    /// <summary>Signed-in account with a confirmed link to a member record (self-service).</summary>
    public const string LinkedMember = "linked-member";
    /// <summary>Writing audit findings and the audit report: auditors only.</summary>
    public const string Audit = "audit";

    public static void Add(Microsoft.AspNetCore.Authorization.AuthorizationOptions o)
    {
        var mfa = new MfaRequirement();
        o.AddPolicy(Praesidium, p => p.RequireRole(Roles.Praesident, Roles.Vizepraesident).AddRequirements(mfa));
        o.AddPolicy(Finance, p => p.RequireRole(Roles.Praesident, Roles.Vizepraesident, Roles.Kassier).AddRequirements(mfa));
        o.AddPolicy(FinanceRead, p => p.RequireRole(Roles.Praesident, Roles.Vizepraesident, Roles.Kassier, Roles.Rechnungspruefer)
            .AddRequirements(mfa, new Auditors.AuditorTermRequirement(Write: false)));
        o.AddPolicy(LinkedMember, p => p.RequireAuthenticatedUser().AddRequirements(new Members.LinkedMemberRequirement()));
        // An endpoint without a rule of its own is closed. Unknown addresses (404) and wrong methods (405) have no route.
        o.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
            .RequireAssertion(c => c.Resource is HttpContext http && http.GetEndpoint() is not RouteEndpoint).Build();
        o.AddPolicy(Audit, p => p.RequireRole(Roles.Rechnungspruefer).AddRequirements(mfa, new Auditors.AuditorTermRequirement(Write: true)));
    }
}

/// <summary>Maps Keycloak's realm_access.roles claim to role claims.</summary>
public sealed class KeycloakRoleClaims : IClaimsTransformation
{
    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity is not ClaimsIdentity id || id.HasClaim(c => c.Type == id.RoleClaimType)) return Task.FromResult(principal);
        var realm = principal.FindFirst("realm_access")?.Value;
        if (realm is null) return Task.FromResult(principal);
        using var doc = JsonDocument.Parse(realm);
        if (doc.RootElement.TryGetProperty("roles", out var roles))
            foreach (var r in roles.EnumerateArray())
                if (r.GetString() is { } role) id.AddClaim(new Claim(id.RoleClaimType, role));
        return Task.FromResult(principal);
    }
}
