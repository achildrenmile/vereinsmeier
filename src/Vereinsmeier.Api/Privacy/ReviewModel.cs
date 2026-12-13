using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Privacy;

/// <summary>A record that is fixed once it has been completed: no change and no deletion afterwards, only a new one.</summary>
public interface IFinishable
{
    DateTimeOffset? CompletedAt { get; }
}

public enum ReviewTopic { DataProtectionOfficer, ImpactAssessment, NewProcessing }

public enum ReviewDecision { Needed, NotNeeded }

/// <summary>What a person did with one point of the checklist.</summary>
public sealed record ReviewItemState(string Key, bool Done, string? Note, DateTimeOffset? DoneAt, string? DoneBy);

/// <summary>A short assessment with its reasons. A person decides; the app never fills in a decision.</summary>
public sealed record ReviewAssessment(Guid Id, ReviewTopic Kind, string? Subject, ReviewDecision? Decision, string Reason, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>A fact the app knows and shows next to a checklist point; the person still ticks the point.</summary>
public sealed record ReviewFact(string Text, bool Attention = false);

/// <summary>
/// The yearly review of data protection (UC-P-06). While it is open, people tick points and write the assessment; the
/// completed review is fixed, a new one has to be started for the next year. The lists are JSON text, so that the
/// whole review is one row and one audit entry per change.
/// </summary>
public sealed class PrivacyReview : IAudited, IFinishable
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Number { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public string StartedBy { get; set; } = "";
    /// <summary>JSON of a list of <see cref="ReviewItemState"/>.</summary>
    /// <summary>Holds the notes of the points, which may name a person: not copied into the audit log. The completed review keeps them.</summary>
    [AuditRedacted] public string Checklist { get; set; } = "[]";
    /// <summary>JSON of a list of <see cref="ReviewAssessment"/>.</summary>
    /// <summary>Free-text reasons: not copied into the audit log.</summary>
    [AuditRedacted] public string Assessments { get; set; } = "[]";
    /// <summary>Entered by a person: the app cannot see a restore test.</summary>
    public DateOnly? BackupTestedOn { get; set; }
    [AuditRedacted] public string? BackupNote { get; set; }
    [AuditRedacted] public string? Summary { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    /// <summary>The day of completion in club time, set by the server.</summary>
    public DateOnly? CompletedOn { get; set; }
    public string? CompletedBy { get; set; }
    /// <summary>JSON of the facts shown at completion (key to list of <see cref="ReviewFact"/>), kept for the history.</summary>
    public string Facts { get; set; } = "{}";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public List<ReviewItemState> Items() => JsonSerializer.Deserialize<List<ReviewItemState>>(Checklist, Json) ?? [];
    public List<ReviewAssessment> AssessmentList() => JsonSerializer.Deserialize<List<ReviewAssessment>>(Assessments, Json) ?? [];
    public Dictionary<string, List<ReviewFact>> FactMap() => JsonSerializer.Deserialize<Dictionary<string, List<ReviewFact>>>(Facts, Json) ?? [];

    public void Set(List<ReviewItemState> items) => Checklist = JsonSerializer.Serialize(items, Json);
    public void Set(List<ReviewAssessment> assessments) => Assessments = JsonSerializer.Serialize(assessments, Json);
    public void Set(Dictionary<string, List<ReviewFact>> facts) => Facts = JsonSerializer.Serialize(facts, Json);
}

/// <summary>
/// The points of the checklist, in this order. A new point is added in this list only; if the app
/// knows facts about it, add a block in <c>PrivacyReviewService.FactsAsync</c>. Completed reviews and reviews started earlier are not affected.
/// </summary>
public static class ReviewItems
{
    public const string Record = "record", Processors = "processors", Accounts = "accounts", Deletions = "deletions",
        Requests = "requests", Information = "information", Entrusted = "entrusted", Security = "security", Backup = "backup";

    public sealed record Item(string Key, string Title, string Question, string? Link);

    public static readonly IReadOnlyList<Item> All =
    [
        new(Record, "Verzeichnis von Verarbeitungstätigkeiten", "Stimmt das Verzeichnis noch mit dem überein, was der Verein tatsächlich mit Daten macht?", "/datenschutz/verzeichnis"),
        new(Processors, "Dienstleister und Empfänger", "Ist die Liste vollständig, und gibt es für jeden Auftragsverarbeiter einen gültigen Vertrag?", "/datenschutz/dienstleister"),
        new(Accounts, "Benutzerkonten und Rollen", "Haben nur Personen mit aktueller Funktion eine Rolle im Zugang?", "/funktionen"),
        new(Deletions, "Fällige Löschungen", "Sind alle Daten gelöscht, deren Aufbewahrungsfrist abgelaufen ist, und ist nichts liegen geblieben?", "/zugaenge"),
        new(Requests, "Offene Anfragen", "Sind alle Anfragen von Betroffenen beantwortet oder in Arbeit, und wurden die Fristen eingehalten?", "/datenschutz/anfragen"),
        new(Information, "Datenschutzinformation", "Entspricht die veröffentlichte Datenschutzinformation dem aktuellen Stand?", "/datenschutz/information"),
        new(Entrusted, "Anvertraute Zugänge", "Stimmt die Liste noch: Halter, Vertretung und wo der Zugang verwahrt wird? Fehlt ein Zugang, ein Schlüssel oder eine Unterlage?", "/uebergabe/zugaenge"),
        new(Security, "Sicherheitstest und Härtungscheck", "Wurde die App im letzten Jahr auf Sicherheit getestet, und wurden die Einstellungen des Servers überprüft? Das kann die App nicht sehen: Die Daten trägt eine Person ein.", null),
        new(Backup, "Test der Datenwiederherstellung", "Wurde eine Sicherung zurückgespielt und geprüft, dass die App mit den Daten läuft? Das kann die App nicht sehen: Datum und Ergebnis trägt eine Person ein.", null),
    ];

    public static Item? Find(string? key) => All.FirstOrDefault(i => i.Key == key);
}

/// <summary>Topics of new processing that the app can see; they are assessed separately (see <see cref="ReviewTopic.NewProcessing"/>).</summary>
public static class ReviewSubjects
{
    public const string Youth = "Jugendarbeit";
}

public static class ReviewMapping
{
    public static void AddReviews(this ModelBuilder b)
    {
        b.Entity<SecurityCheck>().Property(c => c.Kind).HasConversion<string>();
        b.Entity<PrivacyReview>(e =>
        {
            e.HasIndex(r => r.Number).IsUnique();
            e.Property(r => r.Checklist).HasColumnType("text");
            e.Property(r => r.Assessments).HasColumnType("text");
            e.Property(r => r.Facts).HasColumnType("text");
            e.Property<uint>("RowVersion").IsRowVersion();
        });
    }
}
