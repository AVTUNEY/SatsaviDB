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

        Assert.DoesNotContain(1L, index.Match("test"));
        Assert.Contains(1L, index.Match("fresh"));
    }

    [Fact]
    public void PhraseAndPrefixQueriesReuseIndexedTokens()
    {
        var index = new FtsIndex();
        index.Index(1, new[] { "database engine internals" });
        index.Index(2, new[] { "storage layer details" });

        Assert.Equal(new[] { 1L }, index.Match("\"database engine\"").OrderBy(v => v).ToArray());
        Assert.Equal(new[] { 1L }, index.Match("data*").OrderBy(v => v).ToArray());
    }

    [Fact]
    public void Remove_DeletesTermsAndDocStats()
    {
        var index = new FtsIndex();
        index.Index(1, new[] { "database engine internals" });
        index.Index(2, new[] { "storage layer details" });

        index.Remove(1);

        Assert.DoesNotContain(1L, index.Match("database"));
        Assert.False(index.Docs.ContainsKey(1));
        Assert.False(index.DocLengths.ContainsKey(1));
    }
}
