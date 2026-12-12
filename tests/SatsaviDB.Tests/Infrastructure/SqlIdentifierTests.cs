using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SqlIdentifierTests
{
    [Theory]
    [InlineData("abc", "ABC", true)]
    [InlineData("Tab_1", "tAB_1", true)]
    [InlineData("Äb", "äB", false)]
    [InlineData("Äb", "ÄB", true)]
    [InlineData("ſ", "S", false)]
    [InlineData("K", "k", false)]
    [InlineData("ı", "I", false)]
    [InlineData("a@", "A`", false)]
    [InlineData("[", "{", false)]
    [InlineData("abc", "abcd", false)]
    public void Equals_FoldsAsciiLettersOnly(string left, string right, bool expected)
    {
        Assert.Equal(expected, SqlIdentifier.Equals(left, right));
        Assert.Equal(expected, SqlIdentifier.Comparer.Equals(left, right));
        Assert.Equal(expected, SqlIdentifier.Compare(left, right) == 0);
        if (expected)
            Assert.Equal(SqlIdentifier.Comparer.GetHashCode(left), SqlIdentifier.Comparer.GetHashCode(right));
    }

    [Fact]
    public void Dictionary_KeepsNonAsciiCaseVariantsApart()
    {
        var names = new Dictionary<string, int>(SqlIdentifier.Comparer) { ["Ü"] = 1, ["ü"] = 2, ["Tab"] = 3 };
        Assert.Equal(1, names["Ü"]);
        Assert.Equal(2, names["ü"]);
        Assert.Equal(3, names["TAB"]);
        Assert.False(names.ContainsKey("u"));
        string longName = new string('Ä', 300) + "x";
        Assert.Equal(SqlIdentifier.GetHashCode(longName), SqlIdentifier.GetHashCode(new string('Ä', 300) + "X"));
    }

    [Theory]
    [InlineData("MixedÄ_Name", "mixedÄ_name")]
    [InlineData("lower", "lower")]
    [InlineData("", "")]
    public void ToLowerAscii_LeavesNonAsciiLettersAlone(string text, string expected)
        => Assert.Equal(expected, SqlIdentifier.ToLowerAscii(text));

    [Theory]
    [InlineData("ROWID", true)]
    [InlineData("Oid", true)]
    [InlineData("_RowID_", true)]
    [InlineData("rowids", false)]
    [InlineData(null, false)]
    public void IsRowidName_MatchesEverySpelling(string? name, bool expected)
        => Assert.Equal(expected, SqlIdentifier.IsRowidName(name));
}
