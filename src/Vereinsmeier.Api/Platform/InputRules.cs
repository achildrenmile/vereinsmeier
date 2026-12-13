using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Platform;

/// <summary>Bounds for typed or imported values, so that they fit the database columns and date arithmetic.</summary>
public static class InputRules
{
    /// <summary>Fits every amount column; the smallest one is numeric(10,2).</summary>
    public const decimal MaxAmount = 9_999_999.99m;
    public const int MinYear = 1900;
    public const int MaxYear = 2200;

    public static bool IsAmount(decimal amount) => Math.Abs(amount) <= MaxAmount && decimal.Round(amount, 2) == amount;

    public static bool IsYear(int year) => year is >= MinYear and <= MaxYear;

    public static void RequireAmount(decimal amount, string label = "Betrag")
    {
        if (Math.Abs(amount) > MaxAmount) throw new DomainException($"{label} ist zu hoch.");
        if (decimal.Round(amount, 2) != amount) throw new DomainException($"{label} hat mehr als zwei Nachkommastellen.");
    }

    public static void RequireYear(int year)
    {
        if (!IsYear(year)) throw new DomainException($"Das Jahr muss zwischen {MinYear} und {MaxYear} liegen.");
    }

    public static void RequireDate(DateOnly? date, string label = "Datum")
    {
        if (date is { } d && !IsYear(d.Year)) throw new DomainException($"{label} ist ungültig.");
    }
}
