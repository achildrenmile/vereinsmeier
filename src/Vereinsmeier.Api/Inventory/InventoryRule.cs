using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Api.Inventory;

/// <summary>Shared rules for inventory items, used when editing and when returning.</summary>
public static class InventoryRule
{
    /// <summary>The condition must be one the enum defines; JSON also accepts numbers, so 7 is not a condition.</summary>
    public static void RequireCondition(ItemCondition condition)
    {
        if (!Enum.IsDefined(condition)) throw new DomainException("Unbekannter Zustand.");
    }
}