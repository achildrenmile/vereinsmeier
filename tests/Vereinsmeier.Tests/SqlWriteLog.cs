using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Vereinsmeier.Tests;

/// <summary>Notes every SQL command that writes, so that a test can prove that a request only read.</summary>
internal sealed partial class SqlWriteLog : DbCommandInterceptor
{
    public ConcurrentQueue<string> Writes { get; } = new();

    [GeneratedRegex(@"\b(INSERT\s+INTO|UPDATE\s+\w+\s+(AS\s+\w+\s+)?SET|DELETE\s+FROM)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Write();

    /// <summary>The writes noted since the last call, shortened for a failure message; empties the log.</summary>
    public List<string> Take()
    {
        var list = new List<string>();
        while (Writes.TryDequeue(out var sql)) list.Add(sql[..Math.Min(sql.Length, 120)]);
        return list;
    }

    private void Note(DbCommand command)
    {
        if (Write().IsMatch(command.CommandText)) Writes.Enqueue(command.CommandText);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Note(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Note(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}
