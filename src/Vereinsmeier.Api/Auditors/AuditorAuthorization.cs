using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Auditors;

/// <summary>
/// Limits accounts that see finances only as Rechnungsprüfer to the fiscal years of their term (UC-K-05). Präsidium and
/// Kassier are not affected. Part of the policies FinanceRead and Audit, so a new endpoint is covered without a change:
/// if it does not say which year it belongs to, auditors are refused.
/// </summary>
/// <param name="Write">Findings and report: only the years of the own term, and not together with a Präsidium or Kassier role.</param>
public sealed record AuditorTermRequirement(bool Write) : IAuthorizationRequirement;

/// <summary>How an endpoint without {year} in its path tells the fiscal year of the data.</summary>
public enum FiscalYearFrom
{
    /// <summary>Query parameter "year".</summary>
    Query,
    /// <summary>Finding with the id in the path.</summary>
    Finding,
    /// <summary>Receipt with the id in the path, by the bookings that use it.</summary>
    Receipt,
    /// <summary>Not tied to a year; any term is enough. The endpoint itself hides what belongs to later years.</summary>
    AnyTerm,
}

public sealed record FiscalYearSource(FiscalYearFrom From);

public static class AuditorAuthorization
{
    private const string ItemKey = "vm.auditor-access";

    public static TBuilder FiscalYear<TBuilder>(this TBuilder builder, FiscalYearFrom from) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new FiscalYearSource(from));

    internal static void Keep(HttpContext http, AuditorAccess access) => http.Items[ItemKey] = access;

    internal static AuditorAccess? Kept(HttpContext http) => http.Items[ItemKey] as AuditorAccess;

    /// <summary>Last fiscal year the caller may see; null without a limit (Präsidium, Kassier).</summary>
    public static int? MaxYear(HttpContext http) => Kept(http)?.MaxYear;

    internal const string NotIndependent = "Rechnungsprüfer/innen müssen unabhängig sein: Mit einer Präsidiums- oder Kassier-Rolle kannst du keine Befunde und keinen Prüfbericht erfassen.";

    internal static string OutsideTerm(int year) =>
        $"Das Rechnungsjahr {year} gehört nicht zu deiner Funktionsperiode. Du kannst es ansehen, aber keine Befunde und keinen Prüfbericht dazu erfassen.";

    internal static bool HasFinanceRole(ClaimsPrincipal user) =>
        user.IsInRole(Roles.Praesident) || user.IsInRole(Roles.Vizepraesident) || user.IsInRole(Roles.Kassier);

    /// <summary>
    /// Why an account with the role Rechnungsprüfer cannot write findings and the report of a year it may read; null if it can, or
    /// without the role. Only for the display, the policy <see cref="Policies.Audit"/> decides.
    /// </summary>
    public static string? WriteRefusal(HttpContext http, int year) =>
        !http.User.IsInRole(Roles.Rechnungspruefer) ? null
            : HasFinanceRole(http.User) ? NotIndependent
            : Kept(http)?.CanAudit(year) == true ? null : OutsideTerm(year);
}

public sealed class AuditorTermHandler : AuthorizationHandler<AuditorTermRequirement>
{
    public const string Code = "auditor_term";

    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, AuditorTermRequirement requirement)
    {
        var user = context.User;
        if (AuditorAuthorization.HasFinanceRole(user))
        {
            if (requirement.Write && user.IsInRole(Roles.Rechnungspruefer))
                Refuse(AuditorAuthorization.NotIndependent);
            else context.Succeed(requirement);
            return;
        }
        if (!user.IsInRole(Roles.Rechnungspruefer)) return; // the role requirement of the policy already fails
        if (context.Resource is not HttpContext http) return;

        var ct = http.RequestAborted;
        var access = AuditorAuthorization.Kept(http);
        if (access is null)
            AuditorAuthorization.Keep(http, access = await http.RequestServices.GetRequiredService<AuditorDirectory>().AccessAsync(user, ct));
        if (access.Refusal is { } why)
        {
            Refuse(why);
            return;
        }

        var source = http.GetEndpoint()?.Metadata.GetMetadata<FiscalYearSource>();
        if (source?.From == FiscalYearFrom.AnyTerm && !requirement.Write)
        {
            context.Succeed(requirement);
            return;
        }
        if (await YearAsync(http, source, ct) is not { } year)
        {
            Refuse("Zu diesen Daten gibt es kein Rechnungsjahr aus deiner Funktionsperiode.");
            return;
        }
        if (!access.CanRead(year))
            Refuse($"Deine Funktionsperiode als Rechnungsprüfer/in umfasst die Rechnungsjahre bis {access.MaxYear}. Für {year} hast du keinen Zugriff.");
        else if (requirement.Write && !access.CanAudit(year))
            Refuse(AuditorAuthorization.OutsideTerm(year));
        else context.Succeed(requirement);

        void Refuse(string message) => context.Fail(new AuthorizationFailureReason(this, message));
    }

    /// <summary>The year is read from exactly the value the endpoint uses.</summary>
    private static async Task<int?> YearAsync(HttpContext http, FiscalYearSource? source, CancellationToken ct)
    {
        static int? Parse(string? s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ? y : null;
        if (source is null) return Parse(http.GetRouteValue("year")?.ToString());
        if (source.From == FiscalYearFrom.Query) return http.Request.Query["year"] is { Count: 1 } q ? Parse(q[0]) : null;
        if (!Guid.TryParse(http.GetRouteValue("id")?.ToString(), out var id)) return null;
        var db = http.RequestServices.GetRequiredService<VereinsDb>();
        return source.From switch
        {
            FiscalYearFrom.Finding => await db.AuditFindings.Where(f => f.Id == id).Select(f => (int?)f.Year).FirstOrDefaultAsync(ct),
            // A receipt can be used in several years; the earliest one decides.
            FiscalYearFrom.Receipt => await db.CashEntries.Where(e => e.ReceiptId == id).MinAsync(e => (int?)e.Date.Year, ct),
            _ => null,
        };
    }
}
