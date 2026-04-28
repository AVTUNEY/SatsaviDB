using System;
using System.Collections.Generic;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public class VirtualTableTests
{
    [Fact]
    public void Fts5_CreateAndInsert()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE VIRTUAL TABLE docs USING fts5(title, body)");
        DbHelper.Exec(conn, "INSERT INTO docs VALUES (1, 'Hello World', 'This is a test document')");
        DbHelper.Exec(conn, "INSERT INTO docs VALUES (2, 'Foo Bar', 'Another document here')");

        var titles = DbHelper.Column(conn, "SELECT title FROM docs", col: 0);
        Assert.Equal(2, titles.Count);
        Assert.Contains("Hello World", titles);
        Assert.Contains("Foo Bar", titles);
    }

    [Fact]
    public void Fts5_SelectWithMatch()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE VIRTUAL TABLE docs USING fts5(title, body)");
        DbHelper.Exec(conn, "INSERT INTO docs VALUES (1, 'Hello World', 'This is a test document')");
        DbHelper.Exec(conn, "INSERT INTO docs VALUES (2, 'Foo Bar', 'Another document here')");
        DbHelper.Exec(conn, "INSERT INTO docs VALUES (3, 'Test Again', 'Nothing interesting')");

        var results = DbHelper.Column(conn, "SELECT title FROM docs WHERE docs MATCH 'test'", col: 0);
        Assert.Contains("Hello World", results);
        Assert.DoesNotContain("Foo Bar", results);
    }

    [Fact]
    public void Fts5_MatchMultipleTokens()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE VIRTUAL TABLE docs USING fts5(title, body)");
        DbHelper.Exec(conn, "INSERT INTO docs VALUES (1, 'Hello World', 'test document')");
        DbHelper.Exec(conn, "INSERT INTO docs VALUES (2, 'Test Doc', 'test content')");
        DbHelper.Exec(conn, "INSERT INTO docs VALUES (3, 'Other', 'nothing')");

        var results = DbHelper.Column(conn, "SELECT title FROM docs WHERE docs MATCH 'test'", col: 0);
        Assert.Contains("Hello World", results);
        Assert.Contains("Test Doc", results);
        Assert.DoesNotContain("Other", results);
    }

    [Fact]
    public void Fts5_DeleteRemovesFromIndex()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE VIRTUAL TABLE docs USING fts5(title, body)");
        DbHelper.Exec(conn, "INSERT INTO docs VALUES (1, 'Hello World', 'test document')");
        DbHelper.Exec(conn, "INSERT INTO docs VALUES (2, 'Other Doc', 'nothing')");
        DbHelper.Exec(conn, "DELETE FROM docs WHERE rowid = 1");

        var results = DbHelper.Column(conn, "SELECT title FROM docs WHERE docs MATCH 'test'", col: 0);
        Assert.DoesNotContain("Hello World", results);
    }

    [Fact]
    public void RTree_CreateAndInsert()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE VIRTUAL TABLE pts USING rtree(id, minX, maxX, minY, maxY)");
        DbHelper.Exec(conn, "INSERT INTO pts VALUES (1, 0.0, 1.0, 0.0, 1.0)");
        DbHelper.Exec(conn, "INSERT INTO pts VALUES (2, 5.0, 6.0, 5.0, 6.0)");

        var ids = DbHelper.Column(conn, "SELECT id FROM pts", col: 0);
        Assert.Equal(2, ids.Count);
        Assert.Contains("1", ids);
        Assert.Contains("2", ids);
    }

    [Fact]
    public void RTree_CoordinateColumns()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE VIRTUAL TABLE pts USING rtree(id, minX, maxX, minY, maxY)");
        DbHelper.Exec(conn, "INSERT INTO pts VALUES (42, 1.5, 2.5, 3.5, 4.5)");

        var minX = DbHelper.Column(conn, "SELECT minX FROM pts WHERE id = 42", col: 0);
        Assert.Single(minX);
        Assert.Equal("1.5", minX[0]);
    }

    [Fact]
    public void DebugPragma_QueryOnly_BlocksInsert()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE t (x INTEGER)");
        DbHelper.Exec(conn, "PRAGMA query_only = 1");

        var ex = Assert.ThrowsAny<Exception>(() => DbHelper.Exec(conn, "INSERT INTO t VALUES (1)"));
        Assert.Contains("readonly", ex.Message, StringComparison.OrdinalIgnoreCase);

        DbHelper.Exec(conn, "PRAGMA query_only = 0");
        DbHelper.Exec(conn, "INSERT INTO t VALUES (1)");
        var vals = DbHelper.Column(conn, "SELECT x FROM t", col: 0);
        Assert.Single(vals);
    }

    [Fact]
    public void DebugPragma_QueryOnly_GetValue()
    {
        using var conn = DbHelper.OpenMemory();
        var before = DbHelper.Column(conn, "PRAGMA query_only", col: 0);
        Assert.Single(before);
        Assert.Equal("0", before[0]);

        DbHelper.Exec(conn, "PRAGMA query_only = 1");
        var after = DbHelper.Column(conn, "PRAGMA query_only", col: 0);
        Assert.Single(after);
        Assert.Equal("1", after[0]);

        DbHelper.Exec(conn, "PRAGMA query_only = 0");
    }

    [Fact]
    public void DebugPragma_VdbeTrace_SetAndGet()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "PRAGMA vdbe_trace = 1");
        var result = DbHelper.Column(conn, "PRAGMA vdbe_trace", col: 0);
        Assert.Single(result);
        Assert.Equal("1", result[0]);

        DbHelper.Exec(conn, "PRAGMA vdbe_trace = 0");
        var off = DbHelper.Column(conn, "PRAGMA vdbe_trace", col: 0);
        Assert.Equal("0", off[0]);
    }

    [Fact]
    public void ExpressionIndex_MatchesLowerFunction()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(conn, "CREATE INDEX idx_name_lower ON users(lower(name))");
        DbHelper.Exec(conn, "INSERT INTO users VALUES (1, 'Alice')");
        DbHelper.Exec(conn, "INSERT INTO users VALUES (2, 'Bob')");
        DbHelper.Exec(conn, "INSERT INTO users VALUES (3, 'CHARLIE')");

        var results = DbHelper.Column(conn, "SELECT name FROM users WHERE lower(name) = 'alice'", col: 0);
        Assert.Single(results);
        Assert.Equal("Alice", results[0]);
    }
}
