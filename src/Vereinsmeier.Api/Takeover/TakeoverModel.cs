using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Takeover;

/// <summary>Section "Club:Takeover".</summary>
public sealed class TakeoverOptions
{
    /// <summary>All staging data is deleted this many days after the last import.</summary>
    public int RetentionDays { get; set; } = 90;
    /// <summary>The web app warns this many days before the deletion.</summary>
    public int WarningDays { get; set; } = 14;
    /// <summary>Validity of the personal link for completing the data.</summary>
    public int CompletionDays { get; set; } = 14;
    /// <summary>Declaration on the personal link. It differs from the online application, because nobody applies here.</summary>
    public string StatutesText { get; set; } = "Ich erkenne die Statuten des Vereins an.";
    /// <summary>Stored with that declaration; change it whenever the text changes.</summary>
    public string StatutesTextVersion { get; set; } = "T1";
}

public enum TakeoverSourceKind
{
    MemberList, WebsiteAccounts, MailContacts, ChatGroup, BankStatement, ApplicationForms,
    /// <summary>What the persons entered through their own link; created by the app.</summary>
    Completion,
}

/// <summary>What a column can be mapped to, and what a staged row holds.</summary>
public enum TakeoverField
{
    FirstName, LastName, Email, Phone, CallSign, BirthDate, Street, PostalCode, City, EntryDate, FeeCategory,
    /// <summary>Name as shown in a chat group or by a bank; never split by the app.</summary>
    DisplayName,
    // Evidence only; never copied to a member.
    Username, Role, RegisteredOn, LastPaymentOn, LastPaymentAmount,
    /// <summary>The whole address: a column to split on import, and the unit in which a person chooses it.</summary>
    Address,
    // Columns that are split on import.
    FullNameFirstLast, FullNameLastFirst,
}

/// <summary>
/// A source of member data (UC-T-01). Everything in this module is staging data: it is separate from
/// <see cref="Member"/> and is deleted after the takeover (ADR 0010). Uploaded files are never stored.
/// </summary>
public sealed class TakeoverSource : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public TakeoverSourceKind Kind { get; set; }
    [AuditRedacted] public string Name { get; set; } = "";
    /// <summary>JSON <see cref="ImportLayout"/> of the last import. Redacted: without a header row a "column name" can be a person.</summary>
    [AuditRedacted] public string Layout { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset? LastImportAt { get; set; }
    public string? LastImportBy { get; set; }
}

/// <summary>One record of a source, reduced to the mapped columns.</summary>
public sealed class TakeoverRow : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SourceId { get; set; }
    /// <summary>The person this row was first seen as. Merging does not change it, so a merge can be undone.</summary>
    public Guid PersonId { get; set; }
    /// <summary>SHA-256 of the stable key within the source (key column, login name or name).</summary>
    [AuditRedacted] public string KeyHash { get; set; } = "";
    /// <summary>SHA-256 of the key the app derives itself; finds the row again when the key column was changed.</summary>
    [AuditRedacted] public string NaturalKeyHash { get; set; } = "";
    [AuditRedacted] public string ContentHash { get; set; } = "";
    /// <summary>JSON object field → value; empty once the person is done.</summary>
    [AuditRedacted] public string Data { get; set; } = "{}";
    public DateTimeOffset ImportedAt { get; set; }
    /// <summary>First import in which the row was not contained any more.</summary>
    public DateTimeOffset? MissingSince { get; set; }
}

public enum TakeoverStatus
{
    Open, Member, NotMember,
    /// <summary>Taken over or deleted as "not a member": no personal values left, only the keys against a repeated import.</summary>
    Done,
}

/// <summary>A staged person: not a member, so no fees, mails or login. One per row at first; duplicates are merged by a person.</summary>
public sealed class TakeoverPerson : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public TakeoverStatus Status { get; set; } = TakeoverStatus.Open;
    [AuditRedacted] public string? Note { get; set; }
    /// <summary>JSON object field → <see cref="FieldChoice"/>: values chosen by the Präsidium.</summary>
    [AuditRedacted] public string Choices { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }

    /// <summary>This person is the same as that one. Cleared to undo the merge.</summary>
    public Guid? MergedIntoId { get; set; }
    public DateTimeOffset? MergedAt { get; set; }

    /// <summary>Confirmed by a person: this is that existing member. After the takeover: the created member.</summary>
    public Guid? MemberId { get; set; }
    /// <summary>Confirmed by a person: this is that open application.</summary>
    public Guid? ApplicationId { get; set; }

    public MemberType MemberType { get; set; } = MemberType.Supporting;
    public DateOnly? ExemptionProofUntil { get; set; }
    /// <summary>Head of the household, staged or already a member; at most one of both.</summary>
    public Guid? HouseholdPersonId { get; set; }
    public Guid? HouseholdMemberId { get; set; }
}

public enum TakeoverTarget { Row, Member, Application }

/// <summary>"Not the same person", kept per row, so that it survives repeated imports.</summary>
public sealed class TakeoverRejection : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RowId { get; set; }
    public TakeoverTarget Target { get; set; }
    public Guid TargetId { get; set; }
    public DateTimeOffset At { get; set; }
    public string By { get; set; } = "";
}

/// <summary>A personal link by which somebody completes the own data (UC-T-04). Tokens as in ADR 0008: only hashes are stored.</summary>
public sealed class TakeoverInvitation : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PersonId { get; set; }
    [AuditRedacted] public string Email { get; set; } = "";
    [AuditRedacted] public string TokenHash { get; set; } = "";
    public DateTimeOffset SentAt { get; set; }
    public string SentBy { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    /// <summary>JSON of the entered values while the guardian's confirmation is missing.</summary>
    [AuditRedacted] public string? Answers { get; set; }
    /// <summary>JSON list of <see cref="GivenDeclaration"/>; becomes declarations of the member on takeover.</summary>
    public string Declarations { get; set; } = "[]";
    [AuditRedacted] public string? GuardianName { get; set; }
    [AuditRedacted] public string? GuardianEmail { get; set; }
    [AuditRedacted] public string? GuardianTokenHash { get; set; }
    /// <summary>Everything is confirmed, for minors by the guardian as well; the values are a source now.</summary>
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? ReviewedBy { get; set; }

    public bool IsOpen(DateTimeOffset now) => RevokedAt is null && CompletedAt is null && ExpiresAt > now;
}

public static class TakeoverModel
{
    public static void Configure(ModelBuilder b)
    {
        b.Entity<TakeoverSource>(e => e.Property(s => s.Kind).HasConversion<string>());
        b.Entity<TakeoverRow>(e =>
        {
            e.HasIndex(r => new { r.SourceId, r.KeyHash });
            e.HasOne<TakeoverSource>().WithMany().HasForeignKey(r => r.SourceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<TakeoverPerson>().WithMany().HasForeignKey(r => r.PersonId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<TakeoverPerson>(e =>
        {
            e.Property(p => p.Status).HasConversion<string>();
            e.Property(p => p.MemberType).HasConversion<string>();
        });
        b.Entity<TakeoverRejection>(e =>
        {
            e.Property(r => r.Target).HasConversion<string>();
            e.HasOne<TakeoverRow>().WithMany().HasForeignKey(r => r.RowId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<TakeoverInvitation>(e =>
        {
            e.HasIndex(i => i.TokenHash).IsUnique();
            e.HasIndex(i => i.GuardianTokenHash).IsUnique();
            e.HasOne<TakeoverPerson>().WithMany().HasForeignKey(i => i.PersonId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    /// <summary>
    /// Serialises all writes of the takeover until the end of the transaction. Lock order: this one first, then
    /// <see cref="MemberNumbers.LockAsync"/>, the audit lock last.
    /// </summary>
    public static Task LockAsync(VereinsDb db, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(7300803)", ct);

    /// <summary>One transaction under the lock; changes made by <paramref name="work"/> are saved and committed.</summary>
    public static async Task<T> LockedAsync<T>(VereinsDb db, Func<Task<T>> work, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, ct);
        var result = await work();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public static Task LockedAsync(VereinsDb db, Func<Task> work, CancellationToken ct) =>
        LockedAsync(db, async () => { await work(); return true; }, ct);
}
