using Vereinsmeier.Api.Inventory;
using Vereinsmeier.Api.Members;

namespace Vereinsmeier.Tests;

/// <summary>The shared condition check used when editing and when returning an item (Issue #117).</summary>
public class InventoryRuleTests
{
    [Fact]
    public void Every_defined_condition_passes()
    {
        foreach (var condition in Enum.GetValues<ItemCondition>())
            InventoryRule.RequireCondition(condition);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(99)]
    [InlineData(-1)]
    public void Unknown_conditions_are_rejected(int value)
    {
        var e = Assert.Throws<DomainException>(() => InventoryRule.RequireCondition((ItemCondition)value));
        Assert.Equal("Unbekannter Zustand.", e.Message);
    }
}