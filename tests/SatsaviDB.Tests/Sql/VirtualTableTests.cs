using System;
using System.Collections.Generic;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public class VirtualTableTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public VirtualTableTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }
    [Fact]
    public void Fts5_CreateAndInsert()
    {
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE docs USING fts5(title, body)");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (1, 'Hello World', 'This is a test document')");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (2, 'Foo Bar', 'Another document here')");

        var titles = DbHelper.Column(_conn, "SELECT title FROM docs", col: 0);
        Assert.Equal(2, titles.Count);
        Assert.Contains("Hello World", titles);
        Assert.Contains("Foo Bar", titles);
    }

    [Fact]
    public void Fts5_SelectWithMatch()
    {
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE docs USING fts5(title, body)");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (1, 'Hello World', 'This is a test document')");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (2, 'Foo Bar', 'Another document here')");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (3, 'Test Again', 'Nothing interesting')");

        var results = DbHelper.Column(_conn, "SELECT title FROM docs WHERE docs MATCH 'test'", col: 0);
        Assert.Contains("Hello World", results);
        Assert.DoesNotContain("Foo Bar", results);
    }

    [Fact]
    public void Fts5_MatchMultipleTokens()
    {
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE docs USING fts5(title, body)");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (1, 'Hello World', 'test document')");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (2, 'Test Doc', 'test content')");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (3, 'Other', 'nothing')");

        var results = DbHelper.Column(_conn, "SELECT title FROM docs WHERE docs MATCH 'test'", col: 0);
        Assert.Contains("Hello World", results);
        Assert.Contains("Test Doc", results);
        Assert.DoesNotContain("Other", results);
    }

    [Fact]
    public void Fts5_DeleteRemovesFromIndex()
    {
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE docs USING fts5(title, body)");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (1, 'Hello World', 'test document')");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (2, 'Other Doc', 'nothing')");
        DbHelper.Exec(_conn, "DELETE FROM docs WHERE rowid = 1");

        var results = DbHelper.Column(_conn, "SELECT title FROM docs WHERE docs MATCH 'test'", col: 0);
        Assert.DoesNotContain("Hello World", results);
    }

    [Fact]
    public void Fts5_MatchCacheInvalidatesAfterInsert()
    {
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE docs USING fts5(title, body)");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (1, 'Hello World', 'test document')");

        var before = DbHelper.Column(_conn, "SELECT title FROM docs WHERE docs MATCH 'fresh'", col: 0);
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, title, body) VALUES (2, 'Fresh Doc', 'fresh content only')");
        var after = DbHelper.Column(_conn, "SELECT title FROM docs WHERE docs MATCH 'fresh'", col: 0);

        Assert.Empty(before);
        Assert.Equal(new[] { "Fresh Doc" }, after);
    }

    [Fact]
    public void RTree_CreateAndInsert()
    {
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE pts USING rtree(id, minX, maxX, minY, maxY)");
        DbHelper.Exec(_conn, "INSERT INTO pts VALUES (1, 0.0, 1.0, 0.0, 1.0)");
        DbHelper.Exec(_conn, "INSERT INTO pts VALUES (2, 5.0, 6.0, 5.0, 6.0)");

        var ids = DbHelper.Column(_conn, "SELECT id FROM pts", col: 0);
        Assert.Equal(2, ids.Count);
        Assert.Contains("1", ids);
        Assert.Contains("2", ids);
    }

    [Fact]
    public void RTree_CoordinateColumns()
    {
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE pts USING rtree(id, minX, maxX, minY, maxY)");
        DbHelper.Exec(_conn, "INSERT INTO pts VALUES (42, 1.5, 2.5, 3.5, 4.5)");

        var minX = DbHelper.Column(_conn, "SELECT minX FROM pts WHERE id = 42", col: 0);
        Assert.Single(minX);
        Assert.Equal("1.5", minX[0]);
    }

    [Fact]
    public void DebugPragma_QueryOnly_BlocksInsert()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t (x INTEGER)");
        DbHelper.Exec(_conn, "PRAGMA query_only = 1");

        var ex = Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO t VALUES (1)"));
        Assert.Contains("readonly", ex.Message, StringComparison.OrdinalIgnoreCase);

        DbHelper.Exec(_conn, "PRAGMA query_only = 0");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1)");
        var vals = DbHelper.Column(_conn, "SELECT x FROM t", col: 0);
        Assert.Single(vals);
    }

    [Fact]
    public void DebugPragma_QueryOnly_GetValue()
    {
        var before = DbHelper.Column(_conn, "PRAGMA query_only", col: 0);
        Assert.Single(before);
        Assert.Equal("0", before[0]);

        DbHelper.Exec(_conn, "PRAGMA query_only = 1");
        var after = DbHelper.Column(_conn, "PRAGMA query_only", col: 0);
        Assert.Single(after);
        Assert.Equal("1", after[0]);

        DbHelper.Exec(_conn, "PRAGMA query_only = 0");
    }

    [Fact]
    public void DebugPragma_VdbeTrace_SetAndGet()
    {
        DbHelper.Exec(_conn, "PRAGMA vdbe_trace = 1");
        var result = DbHelper.Column(_conn, "PRAGMA vdbe_trace", col: 0);
        Assert.Single(result);
        Assert.Equal("1", result[0]);

        DbHelper.Exec(_conn, "PRAGMA vdbe_trace = 0");
        var off = DbHelper.Column(_conn, "PRAGMA vdbe_trace", col: 0);
        Assert.Equal("0", off[0]);
    }

    [Fact]
    public void ExpressionIndex_MatchesLowerFunction()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_name_lower ON users(lower(name))");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (2, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (3, 'CHARLIE')");

        var results = DbHelper.Column(_conn, "SELECT name FROM users WHERE lower(name) = 'alice'", col: 0);
        Assert.Single(results);
        Assert.Equal("Alice", results[0]);
    }

    [Fact]
    public void RTree_RangeFilter_ReturnsOverlappingRows()
    {
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE pts USING rtree(id, minX, maxX, minY, maxY)");
        DbHelper.Exec(_conn, "INSERT INTO pts VALUES (1, 0.0, 2.0, 0.0, 2.0)");
        DbHelper.Exec(_conn, "INSERT INTO pts VALUES (2, 10.0, 12.0, 10.0, 12.0)");
        DbHelper.Exec(_conn, "INSERT INTO pts VALUES (3, 1.0, 3.0, 1.0, 3.0)");

        var ids = DbHelper.Column(_conn, "SELECT id FROM pts WHERE minX >= 0.0 AND maxX <= 5.0", col: 0);
        Assert.DoesNotContain("2", ids);
        Assert.Contains("1", ids);
    }

    [Fact]
    public void Fts5Vocab_ReturnsTerms()
    {
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE docs USING fts5(body)");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, body) VALUES (1, 'hello world')");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, body) VALUES (2, 'hello sqlite')");
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE vocab USING fts5vocab(docs, 'row')");

        var terms = DbHelper.Column(_conn, "SELECT term FROM vocab ORDER BY term", col: 0);
        Assert.Contains("hello", terms);
        Assert.Contains("world", terms);
        Assert.Contains("sqlite", terms);
    }

    [Fact]
    public void Fts5Vocab_DocCountIsCorrect()
    {
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE docs USING fts5(body)");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, body) VALUES (1, 'foo bar')");
        DbHelper.Exec(_conn, "INSERT INTO docs(rowid, body) VALUES (2, 'foo baz')");
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE vocab USING fts5vocab(docs, 'row')");

        var doc = DbHelper.Scalar(_conn, "SELECT doc FROM vocab WHERE term = 'foo'");
        Assert.Equal("2", doc);
    }

    [Fact]
    public void Fts5Tokenize_ReturnsStemmedTokens()
    {
        var result = DbHelper.Scalar(_conn, "SELECT fts5_tokenize('running jumped quickly')");
        Assert.NotNull(result);
        Assert.Contains("run", result);
        Assert.Contains("jump", result);
    }
}

public class JsonEachTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public JsonEachTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Array_Keys()
    {
        var keys = DbHelper.Column(_conn, "SELECT key FROM json_each('[10,20,30]')", col: 0);
        Assert.Equal(new[] { "0", "1", "2" }, keys);
    }

    [Fact]
    public void Array_Values()
    {
        var vals = DbHelper.Column(_conn, "SELECT value FROM json_each('[10,20,30]')", col: 0);
        Assert.Equal(new[] { "10", "20", "30" }, vals);
    }

    [Fact]
    public void Array_Types()
    {
        var types = DbHelper.Column(_conn, "SELECT type FROM json_each('[1,\"a\",true,false,null,[],{}]')", col: 0);
        Assert.Equal(new[] { "integer", "text", "true", "false", "null", "array", "object" }, types);
    }

    [Fact]
    public void Array_Atom_NullForContainers()
    {
        var atoms = DbHelper.Column(_conn, "SELECT atom FROM json_each('[1,null,[1,2]]')", col: 0);
        Assert.Equal("1", atoms[0]);
        Assert.Equal("null", atoms[1]);
        Assert.Equal("null", atoms[2]);
    }

    [Fact]
    public void Array_Fullkey()
    {
        var fk = DbHelper.Column(_conn, "SELECT fullkey FROM json_each('[10,20]')", col: 0);
        Assert.Equal(new[] { "$[0]", "$[1]" }, fk);
    }

    [Fact]
    public void Array_Path_IsRoot()
    {
        var p = DbHelper.Column(_conn, "SELECT path FROM json_each('[1,2,3]')", col: 0);
        Assert.All(p, v => Assert.Equal("$", v));
    }

    [Fact]
    public void Object_Keys()
    {
        var keys = DbHelper.Column(_conn, "SELECT key FROM json_each('{\"a\":1,\"b\":2}')", col: 0);
        Assert.Equal(new[] { "a", "b" }, keys);
    }

    [Fact]
    public void Object_Values()
    {
        var vals = DbHelper.Column(_conn, "SELECT value FROM json_each('{\"x\":42,\"y\":\"hi\"}')", col: 0);
        Assert.Equal(new[] { "42", "hi" }, vals);
    }

    [Fact]
    public void Object_Fullkey()
    {
        var fk = DbHelper.Column(_conn, "SELECT fullkey FROM json_each('{\"a\":1,\"b\":2}')", col: 0);
        Assert.Equal(new[] { "$.a", "$.b" }, fk);
    }

    [Fact]
    public void Object_NestedValue_IsRawJson()
    {
        var vals = DbHelper.Column(_conn, "SELECT value FROM json_each('{\"x\":{\"y\":1}}')", col: 0);
        Assert.Single(vals);
        Assert.Contains("y", vals[0] ?? "");
    }

    [Fact]
    public void Array_Parent_IsNull()
    {
        var par = DbHelper.Column(_conn, "SELECT parent FROM json_each('[1,2]')", col: 0);
        Assert.All(par, v => Assert.Equal("null", v));
    }

    [Fact]
    public void WhereKey_FiltersRows()
    {
        var vals = DbHelper.Column(_conn, "SELECT value FROM json_each('{\"a\":1,\"b\":2,\"c\":3}') WHERE key='b'", col: 0);
        Assert.Single(vals);
        Assert.Equal("2", vals[0]);
    }

    [Fact]
    public void PathArg_IntoObject()
    {
        var keys = DbHelper.Column(_conn,
            "SELECT key FROM json_each('{\"x\":{\"a\":1,\"b\":2}}', '$.x')", col: 0);
        Assert.Equal(new[] { "a", "b" }, keys);
    }

    [Fact]
    public void PathArg_IntoArray()
    {
        var vals = DbHelper.Column(_conn,
            "SELECT value FROM json_each('{\"arr\":[10,20,30]}', '$.arr')", col: 0);
        Assert.Equal(new[] { "10", "20", "30" }, vals);
    }

    [Fact]
    public void PathArg_FullkeyUsesFullPath()
    {
        var fk = DbHelper.Column(_conn,
            "SELECT fullkey FROM json_each('{\"x\":{\"a\":1,\"b\":2}}', '$.x')", col: 0);
        Assert.Equal(new[] { "$.x.a", "$.x.b" }, fk);
    }

    [Fact]
    public void PathArg_PathColumnIsParentPath()
    {
        var p = DbHelper.Column(_conn,
            "SELECT path FROM json_each('{\"x\":{\"a\":1}}', '$.x')", col: 0);
        Assert.All(p, v => Assert.Equal("$.x", v));
    }

    [Fact]
    public void PathArg_ArrayIndex()
    {
        var vals = DbHelper.Column(_conn,
            "SELECT value FROM json_each('[[1,2],[3,4]]', '$[1]')", col: 0);
        Assert.Equal(new[] { "3", "4" }, vals);
    }

    [Fact]
    public void Tree_RecursesIntoNested()
    {
        var cnt = DbHelper.Column(_conn,
            "SELECT count(*) FROM json_tree('{\"a\":[1,2],\"b\":3}')", col: 0);
        Assert.Equal("4", cnt[0]);
    }

    [Fact]
    public void Tree_Types()
    {
        var types = DbHelper.Column(_conn,
            "SELECT type FROM json_tree('[1,\"x\"]')", col: 0);
        Assert.Equal(new[] { "integer", "text" }, types);
    }

    [Fact]
    public void Tree_FullkeyDeepNested()
    {
        var fk = DbHelper.Column(_conn,
            "SELECT fullkey FROM json_tree('{\"a\":{\"b\":1}}')", col: 0);
        Assert.Contains("$.a", fk);
        Assert.Contains("$.a.b", fk);
    }

    [Fact]
    public void Tree_ParentLinks()
    {
        var par = DbHelper.Column(_conn,
            "SELECT parent FROM json_tree('{\"a\":[1]}')", col: 0);
        Assert.Contains("null", par);
        Assert.Contains("1", par);
    }

    [Fact]
    public void Tree_PathArg()
    {
        var keys = DbHelper.Column(_conn,
            "SELECT key FROM json_tree('{\"x\":{\"a\":1,\"b\":{\"c\":2}}}', '$.x')", col: 0);
        Assert.Contains("a", keys);
        Assert.Contains("b", keys);
        Assert.Contains("c", keys);
    }

    [Fact]
    public void FromJoin_WithTable()
    {
        DbHelper.Exec(_conn, "CREATE TABLE docs (id INTEGER, data TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO docs VALUES (1, '[\"a\",\"b\"]')");
        DbHelper.Exec(_conn, "INSERT INTO docs VALUES (2, '[\"c\"]')");
        var vals = DbHelper.Column(_conn,
            "SELECT j.value FROM docs d, json_each(d.data) j ORDER BY d.id, j.key", col: 0);
        Assert.Equal(new[] { "a", "b", "c" }, vals);
    }
}
