using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace Vereinsmeier.Api.Platform;

/// <summary>Writes a JSON body for 403s caused by the missing second factor or by the term of an auditor.</summary>
public sealed class MfaResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler fallback = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        if (result.Forbidden && result.AuthorizationFailure?.FailureReasons.Any(r => r.Handler is MfaHandler) == true)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = MfaHandler.FailureMessage, code = MfaHandler.Code });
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
        });
    }
}
