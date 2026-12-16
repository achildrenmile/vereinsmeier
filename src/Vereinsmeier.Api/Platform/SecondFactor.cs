using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;

namespace Vereinsmeier.Api.Platform;

/// <summary>What the API does with a privileged request whose token does not prove the second factor (Auth:SecondFactor).</summary>
public enum SecondFactorMode
{
    /// <summary>No check; only the login provider enforces the second factor.</summary>
    Off,
    /// <summary>The request is allowed, logged and counted.</summary>
    Report,
    /// <summary>The request is refused with 403 and the code "mfa_required".</summary>
    Enforce,
}

/// <param name="Legacy">Set by the deprecated Auth:RequireMfa; only then "otp" in the claim "amr" counts as well.</param>
public sealed record SecondFactorSettings(SecondFactorMode Mode, bool Legacy = false)
{
    public const string Key = "Auth:SecondFactor", LegacyKey = "Auth:RequireMfa";

    /// <summary>Value of "acr" that the login flow of deploy/keycloak/configure-level.sh gives after a TOTP code was entered.</summary>
    public const string Level = "mfa";

    /// <summary>An unknown value stops the start: a typing error must neither switch the check off nor lock people out unnoticed.</summary>
    public static SecondFactorSettings From(IConfiguration cfg) => cfg[Key]?.Trim().ToLowerInvariant() switch
    {
        null or "" => cfg.GetValue(LegacyKey, false) ? new(SecondFactorMode.Enforce, Legacy: true) : new(SecondFactorMode.Off),
        "off" => new(SecondFactorMode.Off),
        "report" => new(SecondFactorMode.Report),
        "enforce" => new(SecondFactorMode.Enforce),
        _ => throw new InvalidOperationException($"{Key} is \"{cfg[Key]}\". Allowed: Off, Report, Enforce."),
    };

    public bool IsProven(ClaimsPrincipal user) =>
        user.HasClaim("acr", Level) || (Legacy && user.FindAll("amr").Any(c => c.Value.Contains("otp", StringComparison.OrdinalIgnoreCase)));
}

/// <summary>The caller must have signed in with the second factor. Part of every policy for privileged roles.</summary>
public sealed class MfaRequirement : IAuthorizationRequirement
{
    public static readonly string[] PrivilegedRoles =
        [Roles.Praesident, Roles.Vizepraesident, Roles.Kassier, Roles.Rechnungspruefer, Roles.Admin];
}

public sealed class MfaHandler(SecondFactorSettings settings, SecondFactorLog log) : AuthorizationHandler<MfaRequirement>
{
    public const string FailureMessage = "Für diese Seite musst du dich mit dem zweiten Faktor (Authenticator-App) anmelden. Bitte melde dich neu an.";
    public const string Code = "mfa_required";

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, MfaRequirement requirement)
    {
        var user = context.User;
        if (settings.Mode == SecondFactorMode.Off || !MfaRequirement.PrivilegedRoles.Any(user.IsInRole) || settings.IsProven(user)
            // Without the role the request is refused anyway; a new login would not help.
            || context.Requirements.OfType<RolesAuthorizationRequirement>().Any(r => !r.AllowedRoles.Any(user.IsInRole)))
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }
        log.Missing(user);
        if (settings.Mode == SecondFactorMode.Report) context.Succeed(requirement);
        else context.Fail(new AuthorizationFailureReason(this, FailureMessage));
        return Task.CompletedTask;
    }
}

/// <summary>
/// Counts privileged requests without the second factor and logs them, at most one line per account and hour.
/// The line holds the account id and what the token says about the login, no name and no address.
/// </summary>
public sealed class SecondFactorLog(SecondFactorSettings settings, TimeProvider time, IMeterFactory meters, ILogger<SecondFactorLog> logger)
{
    public const string MeterName = "Vereinsmeier.Security";
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private sealed class Entry
    {
        public DateTimeOffset? Logged;
        public int Count;
    }

    // Only accounts with a privileged role get here, so this stays small.
    private readonly ConcurrentDictionary<string, Entry> entries = new();
    private readonly Counter<long> counter = meters.Create(MeterName).CreateCounter<long>("vereinsmeier.second_factor.missing",
        description: "Privileged requests whose token does not prove the second factor");

    public void Missing(ClaimsPrincipal user)
    {
        counter.Add(1);
        var subject = user.FindFirst("sub")?.Value ?? "unknown";
        var entry = entries.GetOrAdd(subject, _ => new Entry());
        int count;
        lock (entry)
        {
            entry.Count++;
            var now = time.GetUtcNow();
            if (entry.Logged is { } last && now - last < Interval) return;
            (count, entry.Count, entry.Logged) = (entry.Count, 0, now);
        }
        logger.LogWarning("Second factor missing: account {Subject}, client {Client}, acr {Level}, {Count} privileged request(s) since the last line, {Result}",
            subject, user.FindFirst("azp")?.Value ?? "-", user.FindFirst("acr")?.Value ?? "-", count,
            settings.Mode == SecondFactorMode.Enforce ? "refused" : "allowed (Auth:SecondFactor=Report)");
    }
}

/// <summary>Says at start which check is active; outside development a switched-off check is a warning.</summary>
public sealed class SecondFactorStartup(SecondFactorSettings settings, IHostEnvironment environment, ILogger<SecondFactorStartup> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (settings.Legacy)
            logger.LogWarning("Auth:RequireMfa is deprecated and works like Auth:SecondFactor=Enforce. Tokens without acr \"{Level}\" or amr \"otp\" are refused "
                + "for privileged roles. Set Auth:SecondFactor instead; it wins over Auth:RequireMfa, and Off or Report opens the app again", SecondFactorSettings.Level);
        else if (settings.Mode == SecondFactorMode.Off && !environment.IsDevelopment())
            logger.LogWarning("Second factor check of the API: Off. Privileged roles rely on the login provider alone; set Auth:SecondFactor "
                + "to Report and then to Enforce (docs/operations/hardening.md)");
        else logger.LogInformation("Second factor check of the API: {Mode}", settings.Mode);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
