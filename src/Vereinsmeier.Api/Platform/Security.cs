using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.RateLimiting;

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

    /// <summary>
    /// Key of the client for the limits: CF-Connecting-IP (set by Cloudflare) if the request comes from a trusted proxy,
    /// else the socket address. An IPv6 client counts by its /64, because it can change the rest at will.
    /// </summary>
    public static string ClientIp(HttpContext ctx, TrustedProxies? proxies = null, int ipv6Prefix = 64)
    {
        var peer = ctx.Connection.RemoteIpAddress;
        if (proxies?.Trusts(peer) != false && IPAddress.TryParse(ctx.Request.Headers["CF-Connecting-IP"].FirstOrDefault(), out var ip)) return Network(ip, ipv6Prefix);
        return peer is null ? "unknown" : Network(peer, ipv6Prefix);
    }

    /// <summary>
    /// Clients share this many counters, so that requests from ever new addresses cannot fill the memory. The hash is
    /// seeded per process; two clients that meet by chance share their limit until the next start.
    /// </summary>
    internal const int Buckets = 1 << 16;

    private static string Bucket(string client) => "ip:" + (client.GetHashCode() & (Buckets - 1));

    private static string Network(IPAddress ip, int ipv6Prefix)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return ip.ToString();
        var bytes = ip.GetAddressBytes();
        bytes.AsSpan(ipv6Prefix / 8).Clear();
        return new IPAddress(bytes) + "/" + ipv6Prefix;
    }

    public static void Add(IServiceCollection services, IConfiguration cfg)
    {
        var perMinute = cfg.GetValue("RateLimit:PerMinute", 300);
        var applicationsPerHour = cfg.GetValue("RateLimit:ApplicationsPerHour", 5);
        var applicationsPerDay = cfg.GetValue("RateLimit:ApplicationsPerDay", 4 * applicationsPerHour);
        var proxies = new TrustedProxies(cfg);
        services.AddSingleton(proxies);
        string Client(HttpContext ctx) => Bucket(ClientIp(ctx, proxies));
        var confirmationsPerHour = cfg.GetValue("RateLimit:ConfirmationsPerHour", 60);
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = async (ctx, ct) =>
                await ctx.HttpContext.Response.WriteAsJsonAsync(new { error = "Zu viele Anfragen. Bitte später erneut versuchen." }, ct);
            // Every /api request: per signed-in user, otherwise per client IP.
            var all = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                !ctx.Request.Path.StartsWithSegments("/api")
                    ? RateLimitPartition.GetNoLimiter("none")
                    : RateLimitPartition.GetFixedWindowLimiter(
                        ctx.User.Identity?.IsAuthenticated == true ? "u:" + ctx.User.Identity.Name : Client(ctx),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }));
            // Public application form: few per IP and hour (spam), and few per network and day, so that one sender
            // cannot use up Application:MaxUnconfirmed. IPv6 counts by /48 here, the size of a customer's network.
            var applicationsByDay = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                HttpMethods.IsPost(ctx.Request.Method) && ctx.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName == Applications
                    ? RateLimitPartition.GetFixedWindowLimiter(Bucket(ClientIp(ctx, proxies, 48)),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = applicationsPerDay, Window = TimeSpan.FromDays(1) })
                    : RateLimitPartition.GetNoLimiter("none"));
            o.GlobalLimiter = PartitionedRateLimiter.CreateChained(all, applicationsByDay);
            o.AddPolicy(Applications, ctx => RateLimitPartition.GetFixedWindowLimiter(Client(ctx),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = applicationsPerHour, Window = TimeSpan.FromHours(1) }));
            // A household may share one IP and every link takes two requests.
            o.AddPolicy(Confirmations, ctx => RateLimitPartition.GetFixedWindowLimiter(Client(ctx),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = confirmationsPerHour, Window = TimeSpan.FromHours(1) }));
        });
    }
}
