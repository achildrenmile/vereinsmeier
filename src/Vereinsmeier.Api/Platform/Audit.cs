using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Vereinsmeier.Api.Platform;

/// <summary>Marks an entity whose changes are written to the audit log.</summary>
public interface IAudited
{
    Guid Id { get; }
}

/// <summary>
/// The audit log records that this property changed, but not its value. For personal data that must be
/// deletable: the log is append-only and hash-chained, so a value written there can never be removed.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AuditRedactedAttribute : Attribute;

/// <summary>Append-only audit entry. Each entry hashes its content plus the previous hash.</summary>
public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public string Actor { get; set; } = "";
    public string Entity { get; set; } = "";
    public Guid EntityId { get; set; }
    public string Action { get; set; } = "";
    public string Changes { get; set; } = "{}";
    public string PreviousHash { get; set; } = "";
    public string Hash { get; set; } = "";

    public static string ComputeHash(AuditEntry e) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{e.PreviousHash}|{e.At.UtcTicks}|{e.Actor}|{e.Entity}|{e.EntityId}|{e.Action}|{e.Changes}")));
}

public interface ICurrentActor
{
    string Name { get; }
    /// <summary>Account id of the login (sub); null outside a request.</summary>
    string? Account => null;
    /// <summary>Highest Präsidium role of the login; null for everybody else.</summary>
    string? Function => null;
}

public sealed class SystemActor : ICurrentActor
{
    public string Name => "system";
}

public sealed class HttpActor(IHttpContextAccessor http) : ICurrentActor
{
    public string Name =>
        http.HttpContext?.User.FindFirst("preferred_username")?.Value
        ?? http.HttpContext?.User.Identity?.Name
        ?? "system";

    public string? Account => http.HttpContext?.User.FindFirst("sub")?.Value;

    public string? Function => http.HttpContext?.User is { } user ? Cash.ExpenseApprovalRules.FunctionOf(user.IsInRole) : null;
}

/// <summary>Writes audit entries in the same SaveChanges as the change itself.</summary>
public sealed class AuditInterceptor(ICurrentActor actor, TimeProvider clock) : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is VereinsDb db)
            AddEntries(db);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
        throw new InvalidOperationException("Use SaveChangesAsync; synchronous saves bypass the audit chain ordering.");

    private void AddEntries(VereinsDb db)
    {
        var changed = db.ChangeTracker.Entries()
            .Where(e => e.Entity is IAudited && e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToList();
        if (changed.Count == 0) return;

        // Left over from a save that failed: their place in the chain may be taken by now.
        foreach (var stale in db.ChangeTracker.Entries<AuditEntry>().Where(e => e.State == EntityState.Added).ToList())
            stale.State = EntityState.Detached;

        // Always from the database: another context may have written since this one last saved.
        // VereinsDb.SaveChangesAsync holds the audit lock, so nobody can add an entry in between.
        var previous = db.AuditEntries.OrderByDescending(a => a.Id).Select(a => a.Hash).FirstOrDefault() ?? "";

        foreach (var entry in changed)
        {
            var redact = AuditRedaction.Take(entry.Entity);
            var audit = new AuditEntry
            {
                // Postgres stores microseconds; truncate so the hash verifies after a round trip.
                At = TruncateToMicroseconds(clock.GetUtcNow()),
                Actor = actor.Name,
                Entity = entry.Entity.GetType().Name,
                EntityId = ((IAudited)entry.Entity).Id,
                Action = redact && entry.State == EntityState.Modified ? AuditRedaction.Action : entry.State.ToString(),
                Changes = JsonSerializer.Serialize(Diff(entry, redact)),
                PreviousHash = previous,
            };
            audit.Hash = AuditEntry.ComputeHash(audit);
            previous = audit.Hash;
            db.AuditEntries.Add(audit);
        }
    }

    private static DateTimeOffset TruncateToMicroseconds(DateTimeOffset t) =>
        new(t.UtcTicks - t.UtcTicks % 10, TimeSpan.Zero);

    private static string? Hide(object? value) => value is null ? null : AuditRedaction.Placeholder;

    private static Dictionary<string, object?[]> Diff(EntityEntry entry, bool redact)
    {
        var result = new Dictionary<string, object?[]>();
        foreach (var p in entry.Properties)
        {
            if (p.Metadata.IsShadowProperty()) continue;
            if (p.Metadata.PropertyInfo?.IsDefined(typeof(AuditRedactedAttribute), false) == true)
            {
                if (entry.State != EntityState.Modified || (p.IsModified && !Equals(p.OriginalValue, p.CurrentValue)))
                    result[p.Metadata.Name] = [Hide(entry.State == EntityState.Added ? null : p.OriginalValue),
                        Hide(entry.State == EntityState.Deleted ? null : p.CurrentValue)];
                continue;
            }
            switch (entry.State)
            {
                case EntityState.Added:
                    result[p.Metadata.Name] = [null, p.CurrentValue];
                    break;
                case EntityState.Deleted:
                    result[p.Metadata.Name] = [redact ? AuditRedaction.Placeholder : p.OriginalValue, null];
                    break;
                default:
                    if (p.IsModified && !Equals(p.OriginalValue, p.CurrentValue))
                        result[p.Metadata.Name] = [redact ? AuditRedaction.Placeholder : p.OriginalValue, p.CurrentValue];
                    break;
            }
        }
        return result;
    }
}

/// <summary>
/// Marks an entity whose next audit entry must not repeat the old values (GDPR anonymisation):
/// the entry records which fields changed, but not what they contained.
/// </summary>
public static class AuditRedaction
{
    public const string Action = "Anonymised";
    public const string Placeholder = "redacted";
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> Marked = new();

    public static void Mark(object entity) => Marked.AddOrUpdate(entity, Placeholder);

    internal static bool Take(object entity) => Marked.Remove(entity);
}

public static class AuditChain
{
    /// <summary>Returns the id of the first entry whose hash does not verify, or null if the chain is intact.</summary>
    public static async Task<long?> FirstBrokenAsync(VereinsDb db, CancellationToken ct = default)
    {
        var previous = "";
        await foreach (var e in db.AuditEntries.AsNoTracking().OrderBy(a => a.Id).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (e.PreviousHash != previous || AuditEntry.ComputeHash(e) != e.Hash) return e.Id;
            previous = e.Hash;
        }
        return null;
    }
}
