using System.Net.Sockets;
using Npgsql;

namespace Vereinsmeier.Api.Platform;

/// <summary>The database did not become reachable within the waiting time, or answered with an error that waiting does not cure.</summary>
public sealed class DatabaseUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Waits for a database that is not reachable yet (starting up, network not ready) before the migration begins. Only errors
/// that mean "not there yet" are retried; a wrong password, a missing right or an error in a migration is not.
/// </summary>
public static class DatabaseWait
{
    public const int DefaultSeconds = 60;

    /// <summary>
    /// Whether the error says that the database cannot be reached yet: connection refused, timeout, network or name not
    /// resolvable, PostgreSQL starting up (57P03), too many connections (53300). Everything else is final.
    /// </summary>
    public static bool IsNotReachableYet(Exception e) => Reason(e) is not null;

    /// <summary>Short description of a "not reachable yet" error without host name or credentials; null if the error is final.</summary>
    public static string? Reason(Exception e)
    {
        switch (e)
        {
            case PostgresException p:
                return p.SqlState switch
                {
                    PostgresErrorCodes.CannotConnectNow => "the database is starting up (57P03)",
                    PostgresErrorCodes.TooManyConnections => "the database has too many connections (53300)",
                    _ => null,
                };
            case SocketException s:
                return s.SocketErrorCode switch
                {
                    SocketError.ConnectionRefused => "connection refused",
                    SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData => "host name not resolvable",
                    SocketError.TimedOut => "connection timed out",
                    SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown => "network unreachable",
                    SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown => "connection closed by the database",
                    _ => null,
                };
            case TimeoutException: return "connection timed out";
            case EndOfStreamException: return "connection closed by the database";
            case AggregateException a: // several hosts in the connection string
                var reasons = a.InnerExceptions.Select(Reason).ToList();
                return reasons.Count > 0 && reasons.All(r => r is not null) ? reasons[0] : null;
            default: // wrappers such as the retry exception of EF Core or NpgsqlException
                return e.InnerException is null ? null : Reason(e.InnerException);
        }
    }

    /// <summary>Pause after the given number of failed attempts: 1, 2, 3, 4, then 5 seconds.</summary>
    public static TimeSpan Pause(int failedAttempts) => TimeSpan.FromSeconds(Math.Clamp(failedAttempts, 1, 5));

    public static TimeSpan Limit(IConfiguration cfg) => TimeSpan.FromSeconds(Math.Max(0, cfg.GetValue("Db:WaitSeconds", DefaultSeconds)));

    /// <summary>
    /// Calls <paramref name="probe"/> until it succeeds. A final error is thrown as it is; if the waiting time is used up,
    /// <see cref="DatabaseUnavailableException"/> is thrown. One log line per attempt.
    /// </summary>
    public static async Task WaitAsync(Func<CancellationToken, Task> probe, TimeSpan limit, ILogger log, TimeProvider? clock = null, Func<int, TimeSpan>? pauses = null, CancellationToken ct = default)
    {
        clock ??= TimeProvider.System;
        var start = clock.GetTimestamp();
        for (var attempt = 1; ; attempt++)
        {
            string? reason;
            try
            {
                await probe(ct);
                if (attempt > 1) log.LogInformation("The database is reachable after {Attempts} attempts", attempt);
                return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && (reason = Reason(e)) is not null)
            {
                var left = limit - clock.GetElapsedTime(start);
                var pause = (pauses ?? Pause)(attempt);
                if (left <= TimeSpan.Zero)
                    throw new DatabaseUnavailableException($"The database is not reachable ({reason}); gave up after {(int)limit.TotalSeconds} s. Check that it runs and that ConnectionStrings:Db is right.", e);
                if (pause > left) pause = left;
                log.LogWarning("The database is not reachable yet ({Reason}), attempt {Attempt}, trying again in {Seconds:0.#} s", reason, attempt, pause.TotalSeconds);
                await Task.Delay(pause, clock, ct);
            }
        }
    }

    /// <summary>Opens a connection and asks for 1. A database that does not exist yet counts as reachable: the migration creates it.</summary>
    public static async Task ProbeAsync(string connectionString, CancellationToken ct)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, Timeout = 5 };
        await using var con = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await con.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand("SELECT 1", con);
            await cmd.ExecuteScalarAsync(ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidCatalogName) { }
    }
}
