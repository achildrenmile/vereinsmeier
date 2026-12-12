using System.Text.Json.Serialization;
using Vereinsmeier.Api.Governance;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Members;

/// <summary>What the statutes say about one member type (UC-M-11).</summary>
public sealed class MemberTypeRule
{
    /// <summary>Body that grants and revokes the type by resolution.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<ResolutionBody>))]
    public ResolutionBody DecidedBy { get; set; } = ResolutionBody.Praesidium;
    /// <summary>The type may vote in the general assembly.</summary>
    public bool CanVote { get; set; }
    public bool PaysFee { get; set; } = true;
}

/// <summary>Rules per member type; the defaults follow typical statutes (§ 5, § 14.4).</summary>
public sealed class MemberTypeOptions
{
    public MemberTypeRule Supporting { get; set; } = new();
    public MemberTypeRule Ordinary { get; set; } = new() { CanVote = true };
    public MemberTypeRule Honorary { get; set; } = new() { PaysFee = false };

    public MemberTypeRule For(MemberType type) => type switch
    {
        MemberType.Supporting => Supporting,
        MemberType.Ordinary => Ordinary,
        MemberType.Honorary => Honorary,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };
}

/// <summary>German labels and the questions every module asks about a member type. The one place that knows the types.</summary>
public static class MemberTypes
{
    public static readonly IReadOnlyList<MemberType> All = Enum.GetValues<MemberType>();

    public static string Label(MemberType t) => t switch
    {
        MemberType.Supporting => "Fördermitglied",
        MemberType.Ordinary => "ordentliches Mitglied",
        MemberType.Honorary => "Ehrenmitglied",
        _ => t.ToString(),
    };

    public static string PluralLabel(MemberType t) => t switch
    {
        MemberType.Supporting => "Fördermitglieder",
        MemberType.Ordinary => "ordentliche Mitglieder",
        MemberType.Honorary => "Ehrenmitglieder",
        _ => t.ToString(),
    };

    public static bool CanVote(this ClubOptions club, MemberType t) => club.MemberTypes.For(t).CanVote;
    public static bool PaysFee(this ClubOptions club, MemberType t) => club.MemberTypes.For(t).PaysFee;

    public static List<MemberType> VotingTypes(this ClubOptions club) => All.Where(t => club.CanVote(t)).ToList();

    /// <summary>Who votes in this general assembly: the types fixed for it, otherwise those of the settings.</summary>
    public static List<MemberType> VotingTypes(this ClubOptions club, Meeting m) => m.VotingTypes ?? club.VotingTypes();

    /// <summary>"ordentliche Mitglieder", or several types joined with "und".</summary>
    public static string PluralLabels(IReadOnlyCollection<MemberType> types) => types.Count == 0 ? "niemand" : string.Join(" und ", types.Select(PluralLabel));

    public static string BodyLabel(ResolutionBody b) => b == ResolutionBody.Praesidium ? "Präsidium" : "Generalversammlung";

    /// <summary>
    /// The body that decides a change: each type is granted and revoked by its own body, so the general assembly
    /// decides as soon as it is responsible for one of the two.
    /// </summary>
    public static ResolutionBody DecidedBy(ClubOptions club, MemberType from, MemberType to) =>
        club.MemberTypes.For(from).DecidedBy == ResolutionBody.GeneralAssembly || club.MemberTypes.For(to).DecidedBy == ResolutionBody.GeneralAssembly
            ? ResolutionBody.GeneralAssembly
            : ResolutionBody.Praesidium;

    /// <summary>
    /// Admission starts with a supporting membership. The Präsidium may admit an ordinary member directly if it decides
    /// about that type; an honorary membership is always granted to a member by its own resolution.
    /// </summary>
    public static void RequireAdmissible(ClubOptions club, MemberType type)
    {
        if (!Enum.IsDefined(type)) throw new DomainException("Unbekannte Mitgliedsart.");
        if (type == MemberType.Honorary)
            throw new DomainException("Eine Ehrenmitgliedschaft wird erst nach der Aufnahme mit einem eigenen Beschluss verliehen.");
        if (type != MemberType.Supporting && club.MemberTypes.For(type).DecidedBy != ResolutionBody.Praesidium)
            throw new DomainException($"Über die Art „{Label(type)}“ entscheidet die Generalversammlung. Bitte zuerst als {Label(MemberType.Supporting)} aufnehmen.");
    }

    /// <summary>
    /// The type a member had when a meeting started. Changes from before the time of recording was stored only have a
    /// date; one from the same day counts as made before the meeting.
    /// </summary>
    public static MemberType At(Member m, IEnumerable<MemberTypeChange> changes, DateTimeOffset start, DateOnly startDay) =>
        changes.Where(c => c.MemberId == m.Id && (c.RecordedAt is { } at ? at > start : c.Date > startDay))
            .OrderBy(c => c.Date).ThenBy(c => c.RecordedAt).Select(c => (MemberType?)c.From).FirstOrDefault() ?? m.Type;
}

public sealed record MemberTypeDto(string Type, string Label, string PluralLabel, string DecidedBy, bool CanVote, bool PaysFee)
{
    public static List<MemberTypeDto> AllFrom(ClubOptions club) => MemberTypes.All.Select(t =>
    {
        var r = club.MemberTypes.For(t);
        return new MemberTypeDto(t.ToString(), MemberTypes.Label(t), MemberTypes.PluralLabel(t), r.DecidedBy.ToString(), r.CanVote, r.PaysFee);
    }).ToList();
}
