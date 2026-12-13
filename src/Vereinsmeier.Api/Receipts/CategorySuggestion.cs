using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Vereinsmeier.Api.Cash;
using Vereinsmeier.Api.Platform;

namespace Vereinsmeier.Api.Receipts;

/// <summary>One earlier receipt that backs a suggestion.</summary>
public sealed record CategoryEvidence(Guid ReceiptId, DateOnly Date, string Supplier, string Category);

/// <param name="Category">Null: nothing to suggest.</param>
/// <param name="Source">Where it comes from, e.g. "wie beim Beleg vom 03.12.2026 (Baumarkt Muster), 3 von 3 früheren Belegen dieses Lieferanten".</param>
public sealed record CategorySuggestionDto(string? Category, string? Source, Guid? ReceiptId);

/// <summary>
/// Suggests the category of a receipt from earlier confirmed bookings of the same supplier. Local only; it never books
/// and never confirms anything: the Kassier takes it over or types another one (UC-R-03, four-eyes rules unchanged).
/// The sender address of a mail is not used: it is the club member who photographed the receipt, not the supplier.
/// </summary>
public static class CategorySuggestions
{
    private static readonly HashSet<string> LegalForms = new(StringComparer.Ordinal)
        { "gmbh", "gesmbh", "ges", "m", "b", "h", "mbh", "kg", "og", "ag", "eu", "e", "u", "co", "und" };

    /// <summary>
    /// Name for comparing suppliers: lower case, umlauts and accents folded, punctuation and legal forms removed
    /// ("Müller Baumarkt GmbH" and "mueller baumarkt" are the same). Null if nothing usable is left.
    /// </summary>
    public static string? Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var folded = name.Replace("ä", "ae", StringComparison.OrdinalIgnoreCase).Replace("ö", "oe", StringComparison.OrdinalIgnoreCase)
            .Replace("ü", "ue", StringComparison.OrdinalIgnoreCase).Replace("ß", "ss").Replace("&", " und ").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in folded)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
        }
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !LegalForms.Contains(w)).ToList();
        var result = string.Join(' ', words);
        return result.Length >= 3 ? result : null;
    }

    /// <summary>Categories that are bookkeeping, not a kind of expense: never suggested.</summary>
    public static bool IsSuggestable(string category) =>
        category is not (CashCategories.Fees or CashCategories.Courses or CashCategories.Uncategorized or CashCategories.Transfer) && category.Trim().Length > 0;

    /// <summary>
    /// The category with a clear majority (at least three quarters) among the earlier receipts of the supplier; otherwise
    /// null. One earlier receipt is enough, two that disagree are not.
    /// </summary>
    public static (CategoryEvidence Latest, int Matching, int Total)? Choose(IReadOnlyList<CategoryEvidence> history)
    {
        var usable = history.Where(h => IsSuggestable(h.Category)).ToList();
        if (usable.Count == 0) return null;
        var top = usable.GroupBy(h => h.Category, StringComparer.Ordinal).OrderByDescending(g => g.Count()).First();
        if (top.Count() * 4 < usable.Count * 3) return null;
        return (top.OrderByDescending(h => h.Date).ThenBy(h => h.ReceiptId).First(), top.Count(), usable.Count);
    }

    /// <summary>
    /// Earlier receipts that were confirmed, belong to an approved expense line and whose lines all carry the same category.
    /// The category of the line counts (it may have been changed in the cash book after the receipt was filed).
    /// </summary>
    public static async Task<CategorySuggestionDto> SuggestAsync(VereinsDb db, string? supplier, CancellationToken ct = default)
    {
        var wanted = Normalize(supplier);
        if (wanted is null) return new(null, null, null);
        var rows = await (
            from r in db.Receipts.AsNoTracking()
            join e in db.CashEntries.AsNoTracking() on r.Id equals e.ReceiptId
            where r.Status == ReceiptStatus.Confirmed && r.Supplier != null && e.Status == EntryStatus.Approved && e.Amount < 0
            select new { r.Id, r.Supplier, r.Date, r.ReceivedAt, e.Category }).ToListAsync(ct);
        var history = rows.Where(x => Normalize(x.Supplier) == wanted).GroupBy(x => x.Id)
            .Where(g => g.Select(x => x.Category).Distinct().Count() == 1)
            .Select(g => new CategoryEvidence(g.Key, g.First().Date ?? ClubTime.Date(g.First().ReceivedAt), g.First().Supplier!, g.First().Category)).ToList();
        if (Choose(history) is not var (latest, matching, total)) return new(null, null, null);
        var source = $"wie beim Beleg vom {ClubTime.Text(latest.Date)} ({latest.Supplier}), {(total == 1 ? "1 früherer Beleg" : $"{matching} von {total} früheren Belegen")} dieses Lieferanten";
        return new(latest.Category, source, latest.ReceiptId);
    }
}
