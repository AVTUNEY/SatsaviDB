using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class FtsIndexTests
{
    [Fact]
    public void Reindex_ReplacesOldTerms()
    {
        var index = new FtsIndex();
        index.Index(1, new[] { "hello world", "test document" });

        index.Index(1, new[] { "hello world", "fresh content only" });

        Assert.DoesNotContain(1L, index.Match("test").Rowids);
        Assert.Contains(1L, index.Match("fresh").Rowids);
    }

    [Fact]
    public void PhraseAndPrefixQueriesReuseIndexedTokens()
    {
        var index = new FtsIndex();
        index.Index(1, new[] { "database engine internals" });
        index.Index(2, new[] { "storage layer details" });

        Assert.Equal(new[] { 1L }, index.Match("\"database engine\"").Rowids);
        Assert.Equal(new[] { 1L }, index.Match("data*").Rowids);
    }

    [Fact]
    public void Remove_DeletesTermsAndDocStats()
    {
        var index = new FtsIndex();
        index.Index(1, new[] { "database engine internals" });
        index.Index(2, new[] { "storage layer details" });

        index.Remove(1);

        Assert.DoesNotContain(1L, index.Match("database").Rowids);
        Assert.False(index.Docs.ContainsKey(1));
        Assert.False(index.DocLengths.ContainsKey(1));
    }
}
