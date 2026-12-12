using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Applications;

/// <summary>The request is fine, but a limit against abuse stops it; answered with this status and message.</summary>
public sealed class ApplicationLimitException(int statusCode, string message) : Exception(message)
{
    public int StatusCode => statusCode;
}

/// <summary>
/// Counts the confirmation mails per recipient over 24 hours, so that the form cannot be used to flood an address.
/// In memory on purpose: a replaced application is deleted with its mails, so they cannot be counted afterwards, and
/// the address must not be kept elsewhere. Addresses that reach the same mailbox count together. Per process like the used challenges, so it needs a single API replica.
/// </summary>
public sealed class ApplicationLimits(TimeProvider clock, IConfiguration config)
{
    private static readonly TimeSpan Window = TimeSpan.FromHours(24);
    private readonly Lock gate = new();
    private readonly Dictionary<(string Kind, string To), List<DateTimeOffset>> sent = [];

    /// <summary>Unconfirmed applications that may be open at the same time.</summary>
    public int MaxUnconfirmed => config.GetValue("Application:MaxUnconfirmed", 200);

    private int PerRecipient(string kind) => kind == ApplicationIntake.GuardianKind
        ? config.GetValue("Application:GuardianMailsPerDay", 3)
        : config.GetValue("Application:ConfirmationMailsPerDay", 3);

    public bool Allows(string kind, string to)
    {
        lock (gate)
        {
            Prune();
            to = EmailAddress.Mailbox(to);
            return (sent.TryGetValue((kind, to), out var times) ? times.Count : 0) < PerRecipient(kind);
        }
    }

    public void Record(string kind, string to)
    {
        lock (gate)
        {
            to = EmailAddress.Mailbox(to);
            if (!sent.TryGetValue((kind, to), out var times)) sent[(kind, to)] = times = [];
            times.Add(clock.GetUtcNow());
        }
    }

    private void Prune()
    {
        var since = clock.GetUtcNow() - Window;
        foreach (var (key, times) in sent)
        {
            times.RemoveAll(t => t <= since);
            if (times.Count == 0) sent.Remove(key);
        }
    }
}
