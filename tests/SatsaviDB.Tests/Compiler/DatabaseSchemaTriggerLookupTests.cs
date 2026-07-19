using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class DatabaseSchemaTriggerLookupTests
{
    [Fact]
    public void HasTriggerForTable_FiltersTableEventAndOptionalTiming()
    {
        var schema = new DatabaseSchema();
        schema.AddTrigger(new TriggerInfo
        {
            Name = "items_after_insert",
            Table = "items",
            Event = TriggerEvent.Insert,
            Timing = TriggerTiming.After
        });
        schema.AddTrigger(new TriggerInfo
        {
            Name = "items_before_update",
            Table = "items",
            Event = TriggerEvent.Update,
            Timing = TriggerTiming.Before
        });

        Assert.True(schema.HasTriggerForTable("items", TriggerEvent.Insert));
        Assert.True(schema.HasTriggerForTable("items", TriggerEvent.Insert, TriggerTiming.After));
        Assert.False(schema.HasTriggerForTable("items", TriggerEvent.Insert, TriggerTiming.Before));
        Assert.True(schema.HasTriggerForTable("items", TriggerEvent.Update));
        Assert.False(schema.HasTriggerForTable("items", TriggerEvent.Delete));
        Assert.False(schema.HasTriggerForTable("other", TriggerEvent.Insert));
    }
}
