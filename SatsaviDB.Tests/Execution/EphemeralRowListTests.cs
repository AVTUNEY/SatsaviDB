using System.Buffers;
using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class EphemeralRowListTests
{
    [Fact]
    public void MoveTrackedPreservesMixedOwnership()
    {
        var pooledFirst = ArrayPool<byte>.Shared.Rent(8);
        var owned = new byte[8];
        var pooledLast = ArrayPool<byte>.Shared.Rent(8);
        var rows = new EphemeralRowList();
        rows.AddPooled(pooledFirst);
        rows.AddUnpooled(owned);
        rows.AddPooled(pooledLast);

        Assert.True(rows.IsPooled(0));
        Assert.False(rows.IsPooled(1));
        Assert.True(rows.IsPooled(2));

        rows.ReturnAt(0);
        rows.MoveTracked(1, 0);
        rows.MoveTracked(2, 1);
        rows.RemoveRangeNoReturn(2, 1);

        Assert.Same(owned, rows[0]);
        Assert.False(rows.IsPooled(0));
        Assert.Same(pooledLast, rows[1]);
        Assert.True(rows.IsPooled(1));

        rows.Reset();
    }
}
