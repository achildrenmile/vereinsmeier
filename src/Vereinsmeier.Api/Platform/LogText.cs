using System.Text.RegularExpressions;
using Npgsql;

namespace Vereinsmeier.Api.Platform;

/// <summary>Errors as log text, without mail addresses and without host, user or values of the database.</summary>
public static partial class LogText
{
    [GeneratedRegex(@"[^\s<>""'(),;:\[\]]+@[^\s<>""'(),;:\[\]]+")]
    private static partial Regex Address();

    public static string WithoutAddresses(string? text) => Address().Replace(text ?? "", "(address)");

    /// <summary>The whole chain; the innermost error is usually the reason.</summary>
    public static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null && parts.Count < 5; e = e.InnerException)
            parts.Add(e switch
            {
                PostgresException p => $"PostgresException {p.SqlState}",
                NpgsqlException or System.Net.Sockets.SocketException => e.GetType().Name,
                _ => $"{e.GetType().Name}: {WithoutAddresses(e.Message.ReplaceLineEndings(" "))}",
            });
        return string.Join(" <- ", parts);
    }
}
