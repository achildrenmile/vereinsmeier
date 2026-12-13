using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Members;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.CircularMails;

public enum CircularMailKind
{
    /// <summary>News about the club; needs no consent, but members can switch it off.</summary>
    Information,
    /// <summary>Direct marketing (§ 174 (3) TKG 2021); only with prior consent.</summary>
    Advertising,
}

public enum CircularMailStatus { Draft, Sent }

/// <summary>The group a circular mail starts from; single persons are added or removed afterwards.</summary>
public enum CircularAudience { AllActive, MemberTypes, Course, Functions, SinglePersons }

/// <summary>
/// A mail to many members (UC-N-01, ADR 0013). Can be edited until it is sent; afterwards the text stays in the archive.
/// The audit log holds who did what and when, and the hash of what was sent, but neither the text nor persons.
/// </summary>
public sealed class CircularMail : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public CircularMailStatus Status { get; set; }
    public CircularMailKind Kind { get; set; }
    [AuditRedacted] public string Subject { get; set; } = "";
    /// <summary>With placeholders, as written.</summary>
    [AuditRedacted] public string Body { get; set; } = "";

    public CircularAudience Audience { get; set; }
    public List<MemberType> MemberTypes { get; set; } = [];
    public string? CourseName { get; set; }
    public List<string> Functions { get; set; } = [];
    [AuditRedacted] public List<Guid> AddedMemberIds { get; set; } = [];
    [AuditRedacted] public List<Guid> RemovedMemberIds { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";

    public DateTimeOffset? SentAt { get; set; }
    public string? SentBy { get; set; }
    public string? ReplyTo { get; set; }
    /// <summary>Hash of text, attachments and recipients as confirmed by the sender.</summary>
    public string? ContentSha256 { get; set; }
    /// <summary>Number of mails, one per address. Stays after the recipient list is deleted.</summary>
    public int RecipientCount { get; set; }
    public int PersonCount { get; set; }
    /// <summary>Members of the chosen group who do not want such mails or gave no consent.</summary>
    public int LeftOutCount { get; set; }
    public DateTimeOffset? ResentAt { get; set; }
    public string? ResentBy { get; set; }
    /// <summary>The sender confirmed that the club information holds no advertising; false for advertising.</summary>
    public bool ConfirmedNoAdvertising { get; set; }
    /// <summary>Set when the Präsidium stopped the sending; nothing of this mail goes out afterwards, also not again.</summary>
    public DateTimeOffset? StoppedAt { get; set; }
    public string? StoppedBy { get; set; }
    /// <summary>Mails that were waiting when it was stopped.</summary>
    public int StoppedCount { get; set; }
    public DateTimeOffset? RecipientsDeletedAt { get; set; }

    public List<CircularAttachment> Attachments { get; set; } = [];
}

/// <summary>Stored once per circular mail, not once per recipient.</summary>
public sealed class CircularAttachment : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CircularMailId { get; set; }
    public int Position { get; set; }
    [AuditRedacted] public string Name { get; set; } = "";
    public string ContentType { get; set; } = "";
    public int Size { get; set; }
    public string Sha256 { get; set; } = "";
    [AuditRedacted] public byte[] Content { get; set; } = [];
}

/// <summary>One mail of a sent circular mail: an address and the members reached by it.</summary>
public sealed class CircularRecipient : IAudited
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CircularMailId { get; set; }
    /// <summary>In lower case; unique per circular mail.</summary>
    [AuditRedacted] public string Address { get; set; } = "";
    [AuditRedacted] public List<Guid> MemberIds { get; set; } = [];
    public Guid? OutboxMailId { get; set; }
    /// <summary>Set when the mail was held back after sending started, e.g. because the member left the club.</summary>
    public string? StoppedReason { get; set; }
}

/// <summary>
/// One test mail of an account, for the limit per hour. Apart from the drafts, so that deleting one does not reset the limit.
/// Not audited: a short-lived counter, deleted by the daily job.
/// </summary>
public sealed class CircularTestMail
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Id of the account in the identity provider (sub).</summary>
    public string AccountId { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

/// <summary>Settings for circular mails, part of the club settings.</summary>
public sealed class CircularMailOptions
{
    /// <summary>Address for answers; empty: the sender address of the app.</summary>
    public string? ReplyTo { get; set; }
    /// <summary>The recipient list and the single mails are deleted after this time; the text stays.</summary>
    public int RecipientRetentionMonths { get; set; } = 12;
    public string ConsentText { get; set; } =
        "Ich bin einverstanden, dass mir der Verein Werbung per E-Mail schickt, auch für Sponsoren und Partner des Vereins. "
        + "Meine E-Mail-Adresse gibt der Verein dafür nicht weiter. Diese Einwilligung ist freiwillig und jederzeit widerrufbar.";
    /// <summary>Stored with every consent; change it whenever the text changes.</summary>
    public string ConsentTextVersion { get; set; } = "1";
}

public static class CircularMailMapping
{
    private const long Lock = 7300813;

    /// <summary>Serialises every change of drafts and the sending. Taken before the audit lock.</summary>
    public static Task LockAsync(VereinsDb db, CancellationToken ct) => db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({Lock})", ct);

    public static void AddCircularMails(this ModelBuilder b)
    {
        b.Entity<CircularMail>(e =>
        {
            e.HasIndex(c => c.SentAt);
            e.Property(c => c.Status).HasConversion<string>();
            e.Property(c => c.Kind).HasConversion<string>();
            e.Property(c => c.Audience).HasConversion<string>();
            e.PrimitiveCollection(c => c.MemberTypes).ElementType(t => t.HasConversion<string>());
            e.HasMany(c => c.Attachments).WithOne().HasForeignKey(a => a.CircularMailId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CircularAttachment>();
        b.Entity<CircularTestMail>().HasIndex(t => new { t.AccountId, t.At });
        b.Entity<CircularRecipient>(e =>
        {
            // One mail per address, also if everything else fails.
            e.HasIndex(r => new { r.CircularMailId, r.Address }).IsUnique();
            e.HasIndex(r => r.OutboxMailId).IsUnique();
            e.HasOne<CircularMail>().WithMany().HasForeignKey(r => r.CircularMailId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<OutboxMail>().HasIndex(m => new { m.CircularMailId, m.LastAttemptAt });
    }
}
