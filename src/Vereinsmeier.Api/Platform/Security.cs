using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace Vereinsmeier.Api.Platform;

/// <summary>
/// Optional second check of the second factor: with Auth:RequireMfa the "amr" claim must contain "otp".
/// Off by default: Keycloak 26 only emits amr values for configurable authenticators, and its OTP form
/// is not. The primary enforcement is the Keycloak flow from deploy/keycloak/configure-mfa.sh.
/// </summary>
public sealed class MfaRequirement : IAuthorizationRequirement
{
    public static readonly string[] PrivilegedRoles =
        [Roles.Praesident, Roles.Vizepraesident, Roles.Kassier, Roles.Rechnungspruefer, Roles.Admin];
}

public sealed class MfaHandler(IConfiguration cfg) : AuthorizationHandler<MfaRequirement>
{
    public const string FailureMessage = "Zweiter Faktor erforderlich. Bitte mit Authenticator-App anmelden.";

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, MfaRequirement requirement)
    {
        var required = cfg.GetValue("Auth:RequireMfa", false);
        var privileged = MfaRequirement.PrivilegedRoles.Any(context.User.IsInRole);
        if (!required || !privileged || HasOtp(context.User))
            context.Succeed(requirement);
        else
            context.Fail(new AuthorizationFailureReason(this, FailureMessage));
        return Task.CompletedTask;
    }

    public static bool HasOtp(ClaimsPrincipal user) =>
        user.FindAll("amr").Any(c => c.Value.Contains("otp", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Writes a JSON body for 403s caused by the missing second factor or by the term of an auditor.</summary>
public sealed class MfaResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler fallback = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        if (result.Forbidden && result.AuthorizationFailure?.FailureReasons.Any(r => r.Handler is MfaHandler) == true)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = MfaHandler.FailureMessage, code = "mfa_required" });
            return;
        }
        if (result.Forbidden && result.AuthorizationFailure?.FailureReasons.FirstOrDefault(r => r.Handler is Auditors.AuditorTermHandler) is { } refused)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = refused.Message, code = Auditors.AuditorTermHandler.Code });
            return;
        }
        await fallback.HandleAsync(next, context, policy, result);
    }
}

public static class RateLimits
{
    public const string Applications = "applications";
    /// <summary>Opening and confirming the links in application mails.</summary>
    public const string Confirmations = "application-confirmations";
    /// <summary>The links to switch circular mails off (UC-N-01).</summary>
    public const string MailPreferences = "mail-preferences";

    /// <summary>
    /// Key of the client for the limits: CF-Connecting-IP (set by Cloudflare; the app is only reachable through the
    /// tunnel), else the socket address. An IPv6 client counts by its /64, because it can change the rest at will.
    /// </summary>
    public static string ClientIp(HttpContext ctx) =>
        ctx.Request.Headers["CF-Connecting-IP"].FirstOrDefault() is { } h && IPAddress.TryParse(h, out var ip)
            ? Network(ip)
            : ctx.Connection.RemoteIpAddress is { } remote ? Network(remote) : "unknown";

    private static string Network(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return ip.ToString();
        var bytes = ip.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes) + "/64";
    }

    public static void Add(IServiceCollection services, IConfiguration cfg)
    {
        var perMinute = cfg.GetValue("RateLimit:PerMinute", 300);
        var applicationsPerHour = cfg.GetValue("RateLimit:ApplicationsPerHour", 5);
        var confirmationsPerHour = cfg.GetValue("RateLimit:ConfirmationsPerHour", 60);
        var mailPreferencesPerHour = cfg.GetValue("RateLimit:MailPreferencesPerHour", 60);
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = async (ctx, ct) =>
                await ctx.HttpContext.Response.WriteAsJsonAsync(new { error = "Zu viele Anfragen. Bitte später erneut versuchen." }, ct);
            // Every /api request: per signed-in user, otherwise per client IP.
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                !ctx.Request.Path.StartsWithSegments("/api")
                    ? RateLimitPartition.GetNoLimiter("none")
                    : RateLimitPartition.GetFixedWindowLimiter(
                        ctx.User.Identity?.IsAuthenticated == true ? "u:" + ctx.User.Identity.Name : "ip:" + ClientIp(ctx),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }));
            // Public application form: few per IP and hour (spam).
            o.AddPolicy(Applications, ctx => RateLimitPartition.GetFixedWindowLimiter(ClientIp(ctx),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = applicationsPerHour, Window = TimeSpan.FromHours(1) }));
            // A household may share one IP and every link takes two requests.
            o.AddPolicy(Confirmations, ctx => RateLimitPartition.GetFixedWindowLimiter(ClientIp(ctx),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = confirmationsPerHour, Window = TimeSpan.FromHours(1) }));
            // After a circular mail many members may come from one address; applicants must not be locked out by that.
            o.AddPolicy(MailPreferences, ctx => RateLimitPartition.GetFixedWindowLimiter(ClientIp(ctx),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = mailPreferencesPerHour, Window = TimeSpan.FromHours(1) }));
        });
    }
}
