using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

internal sealed class AttachedDatabaseFeatureScript : IDisposable
{
    private readonly AttachScriptRunner _runner = new();

    internal string PathFor(string engine, string name) => _runner.PathFor(engine, name);

    internal void AssertSame(string main, params string[] statements)
    {
        string expected = RunSqlite(main, statements);
        string actual = RunSatsavi(main, statements);
        if (expected != actual)
            Assert.Fail($"Transcripts differ{Environment.NewLine}sqlite:{Environment.NewLine}{expected}satsavi:{Environment.NewLine}{actual}");
    }

    internal string RunSqlite(string main, IEnumerable<string> statements)
    {
        var transcript = new StringBuilder();
        using var connection = new SqliteConnection($"Data Source={_runner.PathFor("s", main)};Pooling=False");
        connection.Open();
        foreach (string statement in statements)
        {
            string result = SqliteScriptDifferential.RunSqlite(connection, Expand("s", statement));
            transcript.Append(statement).Append(" => ").AppendLine(Normalize(result));
        }
        return transcript.ToString();
    }

    internal string RunSatsavi(string main, IEnumerable<string> statements)
    {
        var transcript = new StringBuilder();
        using var connection = new SatsaviConnection(_runner.PathFor("t", main));
        connection.Open();
        foreach (string statement in statements)
        {
            string result = SqliteScriptDifferential.RunSatsavi(connection, Expand("t", statement));
            transcript.Append(statement).Append(" => ").AppendLine(Normalize(result));
        }
        return transcript.ToString();
    }

    private string Expand(string engine, string sql)
    {
        string prefix = engine == "s" ? "sqlite_" : "satsavi_";
        return _runner.Expand(engine, sql)
            .Replace("{sequence}", prefix + "sequence", StringComparison.Ordinal)
            .Replace("{stat1}", prefix + "stat1", StringComparison.Ordinal);
    }

    private string Normalize(string result)
        => result
            .Replace(_runner.Directory, "{dir}", StringComparison.Ordinal)
            .Replace("sqlite_sequence", "{sequence}", StringComparison.Ordinal)
            .Replace("satsavi_sequence", "{sequence}", StringComparison.Ordinal)
            .Replace("sqlite_stat1", "{stat1}", StringComparison.Ordinal)
            .Replace("satsavi_stat1", "{stat1}", StringComparison.Ordinal);

    public void Dispose() => _runner.Dispose();
}
