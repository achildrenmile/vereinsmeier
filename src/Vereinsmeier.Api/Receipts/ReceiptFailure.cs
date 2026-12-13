using System.Net.Sockets;
using MailKit;
using Npgsql;

namespace Vereinsmeier.Api.Receipts;

/// <summary>Tells a message that cannot be processed from an outage during which no message can.</summary>
public static class ReceiptFailure
{
    /// <summary>True if the content of the message is the reason, so trying again later would fail the same way.</summary>
    public static bool IsCausedByMessage(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            // Data the database refuses: class 22 (wrong value), 23 (constraint), 54 (too large).
            if (e is PostgresException p) return p.SqlState[..2] is "22" or "23" or "54";
            if (e is NpgsqlException or SocketException or IOException or TimeoutException or UnauthorizedAccessException or OutOfMemoryException
                or OperationCanceledException or InvalidOperationException or ProtocolException or CommandException) return false;
        }
        return true;
    }
}
