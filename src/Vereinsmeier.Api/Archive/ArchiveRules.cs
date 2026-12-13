using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Vereinsmeier.Api.Archive;

/// <summary>What the rules make of the text of one document.</summary>
/// <param name="Reasons">The rules that fired; the whole explanation of the type, no text of the document.</param>
public sealed record Classification(ArchiveType Type, DateOnly? Date, string? Title, string[] Reasons, string? Unclear);

/// <param name="HadContent">The page had a text layer or a picture when it was read (no content kept): later a copy that comes out empty is refused.</param>
public sealed record PageText(int Number, string Text, bool HadContent = false, string? Fingerprint = null)
{
    public int Letters => Text.Count(char.IsLetter);
    public bool IsBlank => Letters < ArchiveRules.BlankLetters;
}

/// <summary>
/// Simple, explainable rules on the recognised text (UC-T-06, ADR 0016). Every type has a few weighted phrases; the type
/// with the most points wins if it has enough of them and leads clearly. Below the threshold or with a contradiction the
/// document is unclear and goes to a person. The result is a suggestion; nothing is filed by it.
/// </summary>
public static partial class ArchiveRules
{
    /// <summary>Pages with fewer letters are blank or only a stamp: they separate documents.</summary>
    public const int BlankLetters = 15;
    private const int HeaderLines = 10;
    private const int MaxTitle = 120;

    private sealed record Rule(string Name, ArchiveType Type, int Points, Regex Pattern);

    private static Rule R(string name, ArchiveType type, int points, string pattern) =>
        new(name, type, points, new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(2)));

    // The text is folded first (lower case, no umlauts), so the patterns stay ASCII.
    private static readonly Rule[] Rules =
    [
        R("Beschlussprotokoll", ArchiveType.Resolution, 4, @"beschlussprotokoll|beschlussfassung"),
        R("Beschluss Nr.", ArchiveType.Resolution, 3, @"\bbeschluss[ -]*(nr|nummer)"),
        R("Beschluss", ArchiveType.Resolution, 2, @"\bbeschluss\b|\bbeschluesse\b"),
        R("beschlossen", ArchiveType.Resolution, 2, @"wird beschlossen|beschliesst|einstimmig beschlossen|\bbeschlossen\b"),
        R("Abstimmung", ArchiveType.Resolution, 1, @"abstimmung|einstimmig|stimmenthaltung"),

        R("Protokoll", ArchiveType.Minutes, 3, @"(?:^|[^a-z])protokoll\b"),
        R("Tagesordnung", ArchiveType.Minutes, 2, @"tagesordnung|\btop \d"),
        R("Anwesende", ArchiveType.Minutes, 2, @"\banwesend|\banwesenheit"),
        R("Sitzung", ArchiveType.Minutes, 1, @"\bsitzung\b|generalversammlung|vollversammlung"),
        R("Protokollführung", ArchiveType.Minutes, 2, @"protokollfuehr|schriftfuehrer"),

        R("Rechnung", ArchiveType.Receipt, 2, @"\brechnung\b"),
        R("Rechnungsnummer", ArchiveType.Receipt, 2, @"rechnungs?(nummer|nr)|\brechnung (nr|nummer)"),
        R("Quittung", ArchiveType.Receipt, 3, @"quittung|kassabon|kassenbon|zahlungsbeleg"),
        R("Betrag", ArchiveType.Receipt, 1, @"\bsumme\b|gesamtbetrag|rechnungsbetrag|\bbrutto\b|\bnetto\b"),
        R("Umsatzsteuer", ArchiveType.Receipt, 2, @"\bmwst\b|\bust\b|umsatzsteuer|\buid\b"),

        R("Aufnahmeantrag", ArchiveType.Application, 4, @"aufnahmeantrag|beitrittserklaerung|beitrittsantrag|antrag auf (mitgliedschaft|aufnahme)|mitgliedsantrag"),
        R("Ich beantrage", ArchiveType.Application, 2, @"ich beantrage|ich moechte (dem verein )?beitreten|als mitglied aufgenommen"),
        R("Geburtsdatum", ArchiveType.Application, 1, @"geburtsdatum|geboren am"),

        R("Vertrag", ArchiveType.Contract, 3, @"\bvertrag\b|\w+vertrag\b|vereinbarung"),
        R("Vertragspartner", ArchiveType.Contract, 2, @"vertragspartner|auftraggeber|auftragnehmer|vermieter|mieter\b"),
        R("Laufzeit", ArchiveType.Contract, 2, @"laufzeit|kuendigungsfrist|vertragsdauer"),
        R("Paragraph", ArchiveType.Contract, 1, @"§ ?\d|\bpunkt \d"),

        R("Anrede", ArchiveType.Letter, 3, @"sehr geehrte|liebe[rs]? [a-z]+,"),
        R("Grußformel", ArchiveType.Letter, 3, @"mit freundlichen gruessen|freundliche gruesse|hochachtungsvoll|liebe gruesse"),
        R("Betreff", ArchiveType.Letter, 1, @"\bbetreff\b|\bihr schreiben\b|\bunser schreiben\b|bezugnehmend|\banbei\b"),
    ];

    /// <summary>Beginnings of a document in the first lines of a page.</summary>
    private static readonly Regex StartMarker = new(
        @"protokoll|beschluss|rechnung|quittung|kassabon|vertrag|aufnahmeantrag|beitrittserklaerung|antrag auf|sehr geehrte|betreff",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(2));

    private static readonly Regex Continuation = new(@"^\s*(-\s*)?(seite|blatt|page)\s*[2-9]|^\s*-\s*[2-9]\s*-\s*$|fortsetzung", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(2));

    /// <summary>Lower case, umlauts and ß written out, other accents dropped, white space collapsed to single blanks within a line.</summary>
    public static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length + 16);
        foreach (var raw in text.Normalize(NormalizationForm.FormD))
        {
            var c = char.ToLowerInvariant(raw);
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                // Combining diaeresis: the base letter gets its "e".
                if (raw == '̈' && sb.Length > 0 && sb[^1] is 'a' or 'o' or 'u') sb.Append('e');
                continue;
            }
            if (c == 'ß') sb.Append("ss");
            else if (c is '\n' or '\r') sb.Append('\n');
            else if (char.IsWhiteSpace(c) || char.IsControl(c)) sb.Append(' ');
            else sb.Append(c);
        }
        return Blanks().Replace(sb.ToString(), " ");
    }

    [GeneratedRegex(@"[ ]{2,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Blanks();

    public static Classification Classify(IEnumerable<PageText> pages, DateOnly today, ArchiveOptions options)
    {
        var list = pages.OrderBy(p => p.Number).ToList();
        var original = string.Join('\n', list.Select(p => p.Text));
        var folded = Fold(original);
        if (folded.Count(char.IsLetter) < BlankLetters) return new(ArchiveType.Other, null, null, [], Unclear.NoText);

        var fired = Rules.Where(r => r.Pattern.IsMatch(folded)).ToList();
        var scores = fired.GroupBy(r => r.Type).ToDictionary(g => g.Key, g => g.Sum(r => r.Points));
        var ranked = scores.OrderByDescending(s => s.Value).ThenBy(s => s.Key).ToList();
        var (best, bestScore) = ranked.Count > 0 ? (ranked[0].Key, ranked[0].Value) : (ArchiveType.Other, 0);
        var second = ranked.Count > 1 ? ranked[1].Value : 0;
        var reasons = fired.Where(r => r.Type == best).Select(r => r.Name).ToArray();

        var (date, manyDates) = FindDate(folded, today);
        string? unclear = null;
        if (bestScore < options.ClearScore) unclear = Unclear.FewHints;
        else if (bestScore - second < options.ClearMargin && second >= 2) unclear = Unclear.Contradiction;
        else if (NeedsDate(best) && date is null) unclear = manyDates ? Unclear.ManyDates : Unclear.NoDate;
        if (bestScore == 0) best = ArchiveType.Other;

        // A birth date on an application is no date of the document.
        return new(best, NeedsDate(best) || best == ArchiveType.Other ? date : null, Title(original, best), reasons, unclear);
    }

    public static bool NeedsDate(ArchiveType type) => type is ArchiveType.Resolution or ArchiveType.Minutes or ArchiveType.Receipt or ArchiveType.Contract or ArchiveType.Letter;

    private static readonly Dictionary<string, int> Months = new()
    {
        ["januar"] = 1, ["jaenner"] = 1, ["februar"] = 2, ["maerz"] = 3, ["april"] = 4, ["mai"] = 5, ["juni"] = 6, ["juli"] = 7,
        ["august"] = 8, ["september"] = 9, ["oktober"] = 10, ["november"] = 11, ["dezember"] = 12,
    };

    [GeneratedRegex(@"(?<![0-9])(?<d>[0-9]{1,2})\.\s?(?<m>[0-9]{1,2})\.\s?(?<y>[0-9]{4}|[0-9]{2})(?![0-9])|(?<![0-9])(?<d2>[0-9]{1,2})\.\s?(?<mn>januar|jaenner|februar|maerz|april|mai|juni|juli|august|september|oktober|november|dezember)\s+(?<y2>[0-9]{4})(?![0-9])|(?<![0-9])(?<y3>[0-9]{4})-(?<m3>[0-9]{2})-(?<d3>[0-9]{2})(?![0-9])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DateRegex();

    /// <summary>
    /// A date marked as such ("Datum:", "vom", "am") wins. Without a mark: the only date in the first lines, or, if there
    /// is none up there, the first date of the text. Several unmarked dates up there give no date and a flag.
    /// </summary>
    public static (DateOnly? Date, bool Many) FindDate(string folded, DateOnly today)
    {
        var all = new List<(DateOnly Date, int Index, bool Header, bool Marked)>();
        var headerEnd = HeaderEnd(folded);
        foreach (Match m in DateRegex().Matches(folded))
        {
            if (!TryDate(m, out var d) || d > today || d.Year < 1900) continue;
            var before = folded[Math.Max(0, m.Index - 16)..m.Index];
            var isMarked = Regex.IsMatch(before, @"(datum|vom|am|sitzung|beschluss)\W{0,3}\s*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            all.Add((d, m.Index, m.Index < headerEnd, isMarked));
        }
        if (all.Count == 0) return (null, false);
        var marked = all.Where(a => a.Marked).Select(a => a.Date).Distinct().ToList();
        if (marked.Count > 0) return marked.Count == 1 ? (marked[0], false) : (null, true);
        var header = all.Where(a => a.Header).Select(a => a.Date).Distinct().ToList();
        if (header.Count == 1) return (header[0], false);
        if (header.Count > 1) return (null, true);
        return (all[0].Date, false);
    }

    private static int HeaderEnd(string folded)
    {
        var index = 0;
        for (var i = 0; i < HeaderLines; i++)
        {
            var next = folded.IndexOf('\n', index);
            if (next < 0) return folded.Length;
            index = next + 1;
        }
        return index;
    }

    private static bool TryDate(Match m, out DateOnly date)
    {
        date = default;
        int d, mo, y;
        if (m.Groups["d"].Success)
        {
            (d, mo) = (int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture));
            y = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
            if (m.Groups["y"].Value.Length == 2) y += y > 50 ? 1900 : 2000;
        }
        else if (m.Groups["d2"].Success)
        {
            (d, mo, y) = (int.Parse(m.Groups["d2"].Value, CultureInfo.InvariantCulture), Months[m.Groups["mn"].Value], int.Parse(m.Groups["y2"].Value, CultureInfo.InvariantCulture));
        }
        else
        {
            (d, mo, y) = (int.Parse(m.Groups["d3"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["m3"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["y3"].Value, CultureInfo.InvariantCulture));
        }
        if (y is < 1900 or > 2200 || mo is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo)) return false;
        date = new(y, mo, d);
        return true;
    }

    /// <summary>One line, the heading of the document: the first line with a key word, else the first line with enough letters.</summary>
    private static string? Title(string original, ArchiveType type)
    {
        var lines = original.Split('\n').Select(l => Clean(l)).Where(l => l.Count(char.IsLetter) >= 4).Take(HeaderLines).ToList();
        if (lines.Count == 0) return null;
        string? pick = null;
        if (type == ArchiveType.Letter) pick = lines.FirstOrDefault(l => Fold(l).StartsWith("betreff", StringComparison.Ordinal))?.Split(':', 2).Last().Trim();
        pick ??= lines.FirstOrDefault(l => StartMarker.IsMatch(Fold(l))) ?? lines[0];
        pick = Clean(pick);
        return pick.Length == 0 ? null : pick.Length <= MaxTitle ? pick : pick[..MaxTitle].TrimEnd();
    }

    private static string Clean(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(char.IsControl(c) ? ' ' : c);
        return Blanks().Replace(sb.ToString(), " ").Trim();
    }

    /// <summary>
    /// Suggested borders: the first page of every document. A blank page separates; a page whose head shows a beginning
    /// ("Protokoll", "Rechnung", "Sehr geehrte") starts a new document unless it says it continues.
    /// </summary>
    public static List<(int First, int Last)> Split(IReadOnlyList<PageText> pages)
    {
        var result = new List<(int First, int Last)>();
        int? first = null, last = null;
        var separated = true;
        foreach (var p in pages.OrderBy(p => p.Number))
        {
            if (p.IsBlank)
            {
                Close();
                separated = true;
                continue;
            }
            var head = Fold(string.Join('\n', p.Text.Split('\n').Take(6)));
            var starts = separated || first is null || (StartMarker.IsMatch(head) && !Continuation.IsMatch(head));
            if (starts)
            {
                Close();
                first = p.Number;
            }
            last = p.Number;
            separated = false;
        }
        Close();
        return result;

        void Close()
        {
            if (first is { } f && last is { } l) result.Add((f, l));
            first = last = null;
        }
    }

    /// <summary>Counted from the later of document date and filing day, so that nothing becomes due on the day it is filed.</summary>
    public static DateOnly? RetainUntil(ArchiveType type, DateOnly? date, DateOnly filedOn, ArchiveOptions options)
    {
        var years = options.YearsFor(type);
        if (years == 0) return null;
        var from = date is { } d && d > filedOn ? d : filedOn;
        return from.AddYears(years);
    }

    /// <summary>Members whose full name stands in the text, in either order. A suggestion only.</summary>
    public static List<Guid> FindPersons(string text, IEnumerable<(Guid Id, string First, string Last)> members)
    {
        var folded = " " + Fold(text).Replace('\n', ' ').Replace(',', ' ').Replace('.', ' ') + " ";
        folded = Blanks().Replace(folded, " ");
        var found = new List<Guid>();
        foreach (var (id, first, last) in members)
        {
            var (f, l) = (Fold(first).Trim(), Fold(last).Trim());
            if (f.Length < 2 || l.Length < 2) continue;
            if (folded.Contains($" {f} {l} ", StringComparison.Ordinal) || folded.Contains($" {l} {f} ", StringComparison.Ordinal)) found.Add(id);
            if (found.Count >= 20) break;
        }
        return found;
    }
}
