using Xunit;

namespace SatsaviDB.Tests;

public sealed class JsonFiveAndTableFunctionDifferentialTests
{
    [Theory]
    [InlineData("SELECT key, value, type, atom, parent, fullkey, path FROM json_each('5')")]
    [InlineData("SELECT key, value, type, atom, parent, fullkey, path FROM json_each('\"abc\"')")]
    [InlineData("SELECT key, value, type, atom, parent, fullkey, path FROM json_each('null')")]
    [InlineData("SELECT key, value, type, atom, parent, fullkey, path FROM json_each('{\"a\":1}', '$.a')")]
    [InlineData("SELECT key, value, type, atom, parent, fullkey, path FROM json_tree('true')")]
    [InlineData("SELECT key, value, type, atom, id, parent, fullkey, path FROM json_tree('{\"a\":1}')")]
    [InlineData("SELECT key, value, type, parent IS NULL, fullkey, path FROM json_tree('{\"a\":[1,{\"b\":2}]}', '$.a')")]
    [InlineData("SELECT key, value, type, fullkey, path FROM json_tree('{\"a\":[1,{\"b\":2}]}', '$.a[1]')")]
    [InlineData("SELECT key, type, fullkey, path FROM json_tree('[[1]]', '$[0]')")]
    [InlineData("SELECT key, path FROM json_tree('{\"x\":{\"y\":1}}', '$.x.y')")]
    [InlineData("SELECT key, path FROM json_tree('{\"x\":{\"z\":0,\"y\":1}}', '$.x.y')")]
    [InlineData("SELECT key, path FROM json_tree('{\"x b\":{\"y\":1}}', '$.\"x b\"')")]
    [InlineData("SELECT count(*) FROM json_tree('{\"a\":[1,{\"b\":2}]}')")]
    [InlineData("SELECT count(*) FROM json_each('5')")]
    [InlineData("SELECT key, value FROM json_each('{a:1, b:\"x\",}')")]
    public void JsonTableFunctions_MatchSqlite(string sql)
        => SqliteScriptDifferential.AssertSameTranscript(sql);

    [Theory]
    [InlineData("SELECT json('{a:1}'), json('[1,2,]'), json('{\"a\":1,}')")]
    [InlineData("SELECT json('{\"a\": 0x1F, b: .5, c: +3, d: ''s'', e: Infinity, f: -Infinity, g: NaN}')")]
    [InlineData("SELECT json('/* c */ [1, // x\n2]'), json('[1,/*x*/2,// c\n3]')")]
    [InlineData("SELECT json('0x7fffffffffffffff'), json('0xffffffffffffffff'), json('-0x10'), json('[+.5]'), json('-.5'), json('5.e3')")]
    [InlineData("SELECT json('{\"a\":\"x\\vy\\0z\"}'), json('\"a\\\nb\"'), json('{$k_1:1}'), json('\"\\x41\"')")]
    [InlineData("SELECT json('''a\\''b'''), json('\"\\''\"'), json('''\"''')")]
    [InlineData("SELECT json('[1e5, 1.5e-3, .5e1, 5.]')")]
    [InlineData("SELECT json('[1,,2]')")]
    [InlineData("SELECT json('{a b:1}')")]
    [InlineData("SELECT json('nul')")]
    [InlineData("SELECT json_extract('{a:1}', '$.a'), json_type('{a:1}'), json_type('[1.5, .5]', '$[1]'), json_extract('{a:0x10}', '$.a')")]
    [InlineData("SELECT json_array_length('[1,2,]'), json_set('{a:1}', '$.b', 2), json_remove('{a:1,b:2}', '$.a'), json_patch('{a:1}', '{b:2}')")]
    [InlineData("SELECT '{a:[1,2]}' ->> '$.a[1]', json_error_position('{a:1}'), json_error_position('{\"a\":}')")]
    public void JsonFiveInput_MatchesSqlite(string sql)
        => SqliteScriptDifferential.AssertSameTranscript(sql);

    [Theory]
    [InlineData("SELECT json_valid('{a:1}'), json_valid('{a:1}', 1), json_valid('{a:1}', 2), json_valid('{a:1}', 6)")]
    [InlineData("SELECT json_valid('[1,]'), json_valid('[1,]', 2), json_valid('{\"a\":1}', 8), json_valid('{a:1}', 4)")]
    [InlineData("SELECT json_valid(NULL), json_valid(NULL, 2), json_valid(5), json_valid(1.5), json_valid('{\"a\":1}', 1)")]
    [InlineData("SELECT json_valid('{\"a\":1}', 0)")]
    [InlineData("SELECT json_valid('{\"a\":1}', 16)")]
    [InlineData("SELECT json_valid(CAST('[1]' AS BLOB)), json_valid(CAST('[1]' AS BLOB), 1), json_valid(CAST('{a:1}' AS BLOB), 2), json_valid(CAST('[1]' AS BLOB), 4), json_valid(CAST('[1]' AS BLOB), 8)")]
    [InlineData("SELECT json_valid(x'0a', 4), json_valid(x'13', 8), json_valid(x'1331', 8), json_valid(x'1331', 4), json_valid(x'23312d', 8)")]
    [InlineData("SELECT json_valid(x'2b1331', 8), json_valid(x'2c1331', 8), json_valid(x'4c17611331', 8), json_valid(x'4c13611331', 8), json_valid(x'00', 8), json_valid(x'0a', 8)")]
    [InlineData("SELECT json_valid(x'35302e35', 8), json_valid(x'352e35', 8), json_valid(x'452e3565', 8), json_valid(x'363061', 8), json_valid(x'5430783166', 8), json_valid(x'5430783167', 8)")]
    [InlineData("SELECT json_valid(x'27615c', 8), json_valid(x'38615c6e', 8), json_valid(x'38615c78', 8), json_valid(x'59615c7834', 8), json_valid(x'59615c783431', 8), json_valid(x'1a', 8)")]
    public void JsonValidFlags_MatchSqlite(string sql)
        => SqliteScriptDifferential.AssertSameTranscript(sql);

    [Fact]
    public void RowidName_BindsToARealColumnNamedRowid()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a, rowid)",
            "INSERT INTO t VALUES('x', 100), ('y', 200)",
            "SELECT rowid, a FROM t",
            "SELECT oid, _rowid_, rowid FROM t",
            "SELECT a FROM t WHERE rowid = 200",
            "SELECT max(rowid), count(rowid) FROM t",
            "UPDATE t SET a = 'z' WHERE rowid = 100",
            "DELETE FROM t WHERE rowid = 200",
            "SELECT a, rowid FROM t",
            "CREATE TABLE v(id INTEGER PRIMARY KEY, rowid)",
            "INSERT INTO v VALUES(5, 'r')",
            "SELECT rowid, id FROM v",
            "SELECT v.rowid FROM v WHERE rowid = 'r'",
            "SELECT x.rowid, y.rowid FROM t x, v y",
            "CREATE TABLE w(id INTEGER PRIMARY KEY, b)",
            "INSERT INTO w VALUES(9, 'q')",
            "SELECT rowid, b FROM w WHERE rowid = 9");
    }
}
