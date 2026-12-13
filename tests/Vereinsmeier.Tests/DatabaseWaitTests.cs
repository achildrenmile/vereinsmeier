using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Tests;

/// <summary>Which database errors mean "not reachable yet" (retried) and which are final. No Docker.</summary>
public class DatabaseWaitTests
{
    private static PostgresException Postgres(string state) => new("message", "FATAL", "FATAL", state);
    private static NpgsqlException Socket(SocketError e) => new("Failed to connect", new SocketException((int)e));

    [Theory]
    [InlineData(PostgresErrorCodes.CannotConnectNow)]
    [InlineData(PostgresErrorCodes.TooManyConnections)]
    public void Postgres_starting_up_and_too_many_connections_are_retried(string state) =>
        Assert.True(DatabaseWait.IsNotReachableYet(Postgres(state)));

    [Theory]
    [InlineData(PostgresErrorCodes.InvalidPassword)]
    [InlineData(PostgresErrorCodes.InvalidAuthorizationSpecification)]
    [InlineData(PostgresErrorCodes.InvalidCatalogName)]
    [InlineData(PostgresErrorCodes.InsufficientPrivilege)]
    [InlineData(PostgresErrorCodes.SyntaxError)]
    [InlineData(PostgresErrorCodes.UndefinedTable)]
    [InlineData(PostgresErrorCodes.DeadlockDetected)]
    public void Wrong_password_missing_database_missing_rights_and_errors_in_a_migration_are_final(string state) =>
        Assert.False(DatabaseWait.IsNotReachableYet(Postgres(state)));

    [Theory]
    [InlineData(SocketError.ConnectionRefused)]
    [InlineData(SocketError.HostNotFound)]
    [InlineData(SocketError.TryAgain)]
    [InlineData(SocketError.TimedOut)]
    [InlineData(SocketError.NetworkUnreachable)]
    [InlineData(SocketError.HostUnreachable)]
    public void Network_errors_are_retried(SocketError error) =>
        Assert.True(DatabaseWait.IsNotReachableYet(Socket(error)));

    [Fact]
    public void Errors_are_found_below_wrappers_and_among_several_hosts()
    {
        var refused = Socket(SocketError.ConnectionRefused);
        Assert.True(DatabaseWait.IsNotReachableYet(new InvalidOperationException("transient", refused)));
        Assert.True(DatabaseWait.IsNotReachableYet(new NpgsqlException("x", new TimeoutException())));
        Assert.True(DatabaseWait.IsNotReachableYet(new NpgsqlException("x", new AggregateException(refused, Socket(SocketError.TimedOut)))));
        // One of the hosts answered with a wrong password: waiting does not help.
        Assert.False(DatabaseWait.IsNotReachableYet(new NpgsqlException("x", new AggregateException(refused, Postgres(PostgresErrorCodes.InvalidPassword)))));
    }

    [Fact]
    public void Other_errors_are_final()
    {
        Assert.False(DatabaseWait.IsNotReachableYet(new InvalidOperationException("The database account vm_app does not exist")));
        Assert.False(DatabaseWait.IsNotReachableYet(new NpgsqlException("something")));
        Assert.False(DatabaseWait.IsNotReachableYet(Socket(SocketError.AccessDenied)));
    }

    private static readonly Func<int, TimeSpan> NoPause = _ => TimeSpan.FromMilliseconds(1);

    [Fact]
    public async Task Waits_until_the_database_answers()
    {
        var calls = 0;
        await DatabaseWait.WaitAsync(_ => ++calls < 4 ? Task.FromException(Socket(SocketError.ConnectionRefused)) : Task.CompletedTask,
            TimeSpan.FromSeconds(30), NullLogger.Instance, pauses: NoPause);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task A_final_error_is_thrown_at_once_without_a_second_attempt()
    {
        var calls = 0;
        var e = await Assert.ThrowsAsync<PostgresException>(() => DatabaseWait.WaitAsync(
            _ => { calls++; return Task.FromException(Postgres(PostgresErrorCodes.InvalidPassword)); },
            TimeSpan.FromSeconds(30), NullLogger.Instance, pauses: NoPause));
        Assert.Equal(1, calls);
        Assert.Equal(PostgresErrorCodes.InvalidPassword, e.SqlState);
    }

    [Fact]
    public async Task Gives_up_after_the_waiting_time_with_one_clear_message()
    {
        var e = await Assert.ThrowsAsync<DatabaseUnavailableException>(() => DatabaseWait.WaitAsync(
            _ => Task.FromException(Socket(SocketError.ConnectionRefused)),
            TimeSpan.FromMilliseconds(50), NullLogger.Instance, pauses: _ => TimeSpan.FromMilliseconds(20)));
        Assert.Contains("connection refused", e.Message);
        Assert.IsType<NpgsqlException>(e.InnerException);
    }

    [Fact]
    public async Task A_waiting_time_of_zero_tries_once()
    {
        var calls = 0;
        await Assert.ThrowsAsync<DatabaseUnavailableException>(() => DatabaseWait.WaitAsync(
            _ => { calls++; return Task.FromException(Socket(SocketError.ConnectionRefused)); }, TimeSpan.Zero, NullLogger.Instance));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void The_pause_grows_to_five_seconds()
    {
        Assert.Equal([1, 2, 3, 4, 5, 5], Enumerable.Range(1, 6).Select(i => (int)DatabaseWait.Pause(i).TotalSeconds));
    }
}
