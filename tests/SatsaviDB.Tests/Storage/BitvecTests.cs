using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class BitvecTests
{
    [Theory]
    [InlineData(100u, 50)]
    [InlineData(4_000u, 3_000)]
    [InlineData(4_001u, 3_000)]
    [InlineData(5_000u, 61)]
    [InlineData(5_000u, 62)]
    [InlineData(250_000u, 9_000)]
    [InlineData(20_000_000u, 9_000)]
    public void Set_IsRememberedForEveryBit(uint size, int count)
    {
        var random = new Random(count);
        var bits = new Bitvec(size);
        var expected = new HashSet<uint>();
        for (int round = 0; round < 2; round++)
        {
            for (int i = 0; i < count; i++)
            {
                uint bit = (uint)random.NextInt64(1, size + 1);
                Assert.Equal(expected.Contains(bit), bits.Test(bit));
                Assert.Equal(ResultCode.OK, bits.Set(bit));
                expected.Add(bit);
                Assert.True(bits.Test(bit));
            }

            foreach (uint bit in expected)
                Assert.True(bits.Test(bit), $"bit {bit} of {size} was lost");
            for (int i = 0; i < count; i++)
            {
                uint bit = (uint)random.NextInt64(1, size + 1);
                Assert.Equal(expected.Contains(bit), bits.Test(bit));
            }

            bits.ResetTo(size);
            expected.Clear();
        }
    }

    [Fact]
    public void BitsOutsideTheRangeAreNeverSet()
    {
        var bits = new Bitvec(10);
        bits.Set(0);
        bits.Set(11);

        Assert.False(bits.Test(0));
        Assert.False(bits.Test(11));
    }
}
