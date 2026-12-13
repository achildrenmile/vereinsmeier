using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Platform;

/// <summary>Status and message for a request that ended with an exception.</summary>
public static class ApiErrors
{
    /// <summary>Rejected input is an ordinary answer, not a crash; visitors must not be able to fill the error log with it.</summary>
    public static bool IsExpected(Exception ex) => ex is DomainException or BadHttpRequestException;

    public static (int Status, string Message) Describe(Exception? ex) => ex switch
    {
        BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } => (StatusCodes.Status413PayloadTooLarge, "Die Anfrage oder Datei ist zu groß."),
        BadHttpRequestException bad => (bad.StatusCode, "Ungültige Anfrage."),
        DomainException => (StatusCodes.Status422UnprocessableEntity, ex.Message),
        DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, Changed),
        _ => Postgres(ex)?.SqlState switch
        {
            // A value the database cannot store: too long, out of range, forbidden character.
            { } s when s.StartsWith("22", StringComparison.Ordinal) => (StatusCodes.Status422UnprocessableEntity, "Ein Wert ist zu groß, zu lang oder ungültig."),
            // Two requests at the same time.
            PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected => (StatusCodes.Status409Conflict, Changed),
            _ => (StatusCodes.Status500InternalServerError, "Interner Fehler."),
        },
    };

    private const string Changed = "Die Daten wurden inzwischen geändert. Bitte lade die Seite neu und versuche es noch einmal.";

    private static PostgresException? Postgres(Exception? ex) => ex as PostgresException ?? ex?.InnerException as PostgresException;

    public static async Task WriteAsync(HttpContext ctx)
    {
        var (status, message) = Describe(ctx.Features.Get<IExceptionHandlerFeature>()?.Error);
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsJsonAsync(new { error = message });
    }

    /// <summary>Checks "year" in the route or query of every endpoint; years outside the calendar end in an exception later.</summary>
    public static ValueTask<object?> CheckYear(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        var value = http.Request.RouteValues.TryGetValue("year", out var route) ? route?.ToString() : http.Request.Query["year"].FirstOrDefault();
        if (int.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var year)) InputRules.RequireYear(year);
        return next(ctx);
    }
}
