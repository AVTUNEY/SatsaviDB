using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class EphemeralRowFingerprintPoolTests
{
    [Fact]
    public void FingerprintIndexResetRetainsNormalCapacity()
    {
        var index = new EphemeralRowFingerprintIndex();
        int requested = EphemeralRowFingerprintIndex.MaximumRetainedCapacity / 2;
        index.EnsureCapacity(requested);

        index.Reset();

        Assert.Empty(index);
        Assert.True(index.EnsureCapacity(0) >= requested);
    }

    [Fact]
    public void FingerprintIndexResetDropsOversizedCapacity()
    {
        var index = new EphemeralRowFingerprintIndex();
        index.EnsureCapacity(EphemeralRowFingerprintIndex.MaximumRetainedCapacity * 2);

        index.Reset();

        Assert.Empty(index);
        Assert.True(index.EnsureCapacity(0) <= EphemeralRowFingerprintIndex.MaximumRetainedCapacity);
    }

    [Fact]
    public void FingerprintListResetRetainsNormalCapacity()
    {
        var list = new EphemeralRowFingerprintList
        {
            Capacity = EphemeralRowFingerprintList.MaximumRetainedCapacity / 2,
        };

        list.Reset();

        Assert.Empty(list);
        Assert.Equal(EphemeralRowFingerprintList.MaximumRetainedCapacity / 2, list.Capacity);
    }

    [Fact]
    public void FingerprintListResetDropsOversizedCapacity()
    {
        var list = new EphemeralRowFingerprintList
        {
            Capacity = EphemeralRowFingerprintList.MaximumRetainedCapacity * 2,
        };

        list.Reset();

        Assert.Empty(list);
        Assert.Equal(0, list.Capacity);
    }
}
