using System.Text;
using SatsaviDB.Infrastructure.Caching;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class Utf8ConversionCacheTests
{
    [Fact]
    public void HashCollision_DoesNotReturnWrongText()
    {
        // These have the same polynomial hash used by the cache.
        byte[] first = Encoding.UTF8.GetBytes("Aa");
        byte[] collision = Encoding.UTF8.GetBytes("BB");
        var cache = new Utf8ConversionCache();

        Assert.Equal("Aa", cache.GetOrCreate(first, 0, first.Length));
        Assert.Equal("Aa", cache.GetOrCreate(first, 0, first.Length));

        Assert.False(cache.TryGetValue(collision, 0, collision.Length, out _));
        Assert.Equal("BB", cache.GetOrCreate(collision, 0, collision.Length));
    }

    [Fact]
    public void OneOffValues_AreNotRetained()
    {
        var cache = new Utf8ConversionCache(8);

        for (int i = 0; i < 100; i++)
        {
            byte[] value = Encoding.UTF8.GetBytes($"unique-{i}");
            Assert.Equal($"unique-{i}", cache.GetOrCreate(value, 0, value.Length));
        }

        Assert.Equal(0, cache.GetStats().count);
    }

    [Fact]
    public void RepeatedValue_IsAdmittedAndClearReleasesIt()
    {
        byte[] value = Encoding.UTF8.GetBytes("repeated");
        var cache = new Utf8ConversionCache(8);

        cache.GetOrCreate(value, 0, value.Length);
        cache.GetOrCreate(value, 0, value.Length);

        Assert.True(cache.TryGetValue(value, 0, value.Length, out string? cached));
        Assert.Equal("repeated", cached);
        Assert.Equal(1, cache.GetStats().count);

        cache.Clear();
        Assert.False(cache.TryGetValue(value, 0, value.Length, out _));
        Assert.Equal(0, cache.GetStats().count);
    }
}
