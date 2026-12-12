using Xunit;

namespace SatsaviDB.Tests;

public sealed class FollowUpGapDifferentialTests
{
    [Fact]
    public void UpdateOrReplace_DeletesTheRowThatHoldsTheUniqueKey()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT UNIQUE, w)",
            "CREATE INDEX tw ON t(w)",
            "CREATE TABLE log(x)",
            "CREATE TRIGGER td AFTER DELETE ON t BEGIN INSERT INTO log VALUES('deleted ' || OLD.id); END",
            "CREATE TRIGGER tu AFTER UPDATE ON t BEGIN INSERT INTO log VALUES('updated ' || NEW.id); END",
            "INSERT INTO t VALUES(1, 'a', 10), (2, 'b', 20), (3, 'c', 30)",
            "UPDATE t SET v = 'c' WHERE id = 1",
            "UPDATE OR REPLACE t SET v = 'c' WHERE id = 1",
            "SELECT rowid, id, v, w FROM t ORDER BY id",
            "SELECT id FROM t WHERE v = 'c'",
            "SELECT id FROM t WHERE w = 30",
            "SELECT * FROM log",
            "UPDATE OR IGNORE t SET v = 'b' WHERE id = 1",
            "UPDATE OR REPLACE t SET v = 'z', w = w + 1",
            "SELECT rowid, id, v, w FROM t ORDER BY id",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void FtsColumnMatchSearchesOnlyThatColumn()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE d USING fts5(title, body)",
            "INSERT INTO d VALUES('apple pie', 'banana split'), ('banana bread', 'apple sauce'), ('cherry', 'date')",
            "SELECT rowid FROM d WHERE d MATCH 'apple' ORDER BY rowid",
            "SELECT rowid FROM d WHERE title MATCH 'apple' ORDER BY rowid",
            "SELECT rowid FROM d WHERE body MATCH 'apple OR date' ORDER BY rowid",
            "SELECT rowid FROM d WHERE d.title MATCH 'banana' ORDER BY rowid",
            "SELECT rowid FROM d WHERE title MATCH 'banana' AND body MATCH 'apple'",
            "SELECT count(*) FROM d WHERE body MATCH 'apple'",
            "SELECT rowid FROM d('apple') ORDER BY rowid",
            "SELECT rowid, title FROM d('title:banana')",
            "SELECT (SELECT count(*) FROM d('cherry'))",
            "SELECT rowid FROM d WHERE d = 'apple' ORDER BY rowid",
            "DELETE FROM d WHERE title MATCH 'cherry'",
            "UPDATE d SET title = 'quick change' WHERE body MATCH 'apple'",
            "SELECT rowid, title, body FROM d ORDER BY rowid");
    }

    [Fact]
    public void FtsHighlightAndSnippet_FollowFts5()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE d USING fts5(title, body)",
            "INSERT INTO d VALUES('The quick brown fox', 'one two three four five six seven eight nine ten eleven twelve fox thirteen fourteen fifteen sixteen. Seventeen eighteen fox nineteen twenty')",
            "INSERT INTO d VALUES('Lazy dogs, sleeping dogs', 'Dogs bark. Cats meow: the fox runs, the dog sleeps and dreams of a fox and another fox!')",
            "INSERT INTO d VALUES('apples and pears', 'nothing here at all')",
            "SELECT rowid, highlight(d, 0, '[', ']'), highlight(d, 1, '[', ']') FROM d WHERE d MATCH 'fox' ORDER BY rowid",
            "SELECT rowid, snippet(d, 1, '[', ']', '...', 4) FROM d WHERE d MATCH 'fox' ORDER BY rowid",
            "SELECT rowid, snippet(d, -1, '[', ']', '...', 6) FROM d WHERE d MATCH 'fox' ORDER BY rowid",
            "SELECT rowid, snippet(d, 1, '<', '>', '~', 10) FROM d WHERE d MATCH 'fox OR dog' ORDER BY rowid",
            "SELECT rowid, snippet(d, 0, '<', '>', '~', 2) FROM d WHERE d MATCH 'dogs' ORDER BY rowid",
            "SELECT rowid, highlight(d, 0, '<', '>') FROM d WHERE d MATCH 'dog*' ORDER BY rowid",
            "SELECT rowid, highlight(d, 1, '<', '>') FROM d WHERE d MATCH '\"the fox\"' ORDER BY rowid",
            "SELECT rowid, highlight(d, 1, '<', '>') FROM d WHERE d MATCH 'title:fox' ORDER BY rowid",
            "SELECT rowid, highlight(d, 0, '<', '>') FROM d WHERE title MATCH 'fox' ORDER BY rowid",
            "SELECT rowid, snippet(d, -1, '[', ']', '...', 3) FROM d WHERE d MATCH 'pears' ORDER BY rowid",
            "SELECT highlight(d, 0, '[', ']') FROM d('apples') ORDER BY rowid");
    }

    [Fact]
    public void MalformedJson_RaisesAnError()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "SELECT json('{\"a\":1')",
            "SELECT json('{\"a\":1} x')",
            "SELECT json('')",
            "SELECT json('abc')",
            "SELECT json_extract('{\"a\":1,\"b\":', '$.a')",
            "SELECT '{\"a\":1' -> '$.a'",
            "SELECT '{\"a\":1' ->> '$.a'",
            "SELECT json_type('[1,')",
            "SELECT json_array_length('[1,2')",
            "SELECT json_object('a', json('x'))",
            "SELECT * FROM json_each('[1,2')",
            "SELECT * FROM json_tree('{\"a\":')",
            "SELECT json_set('{\"a\":', '$.b', 1)",
            "SELECT json_insert('[1', '$[1]', 1)",
            "SELECT json_replace('x', '$.a', 1)",
            "SELECT json_remove('{\"a\":', '$.a')",
            "SELECT json_patch('{\"a\":1}', '{\"b\":')",
            "SELECT json_pretty('{\"a\":')",
            "SELECT json_valid('{\"a\":'), json_error_position('{\"a\":'), json_quote('{\"a\":')",
            "SELECT json(NULL), json_extract(NULL, '$'), json_type(NULL)",
            "SELECT json('{ \"a\" : [1, 2 ,3], \"b\":\"x \\\" y\" }'), json(' 5 ')",
            "SELECT json_extract('{\"a\": [1, 2, {\"b\" : \" s p \"}]}', '$.a')",
            "SELECT json_object('a', 'x\"y'), json_array('a\\b', '<>&''', 'é ü')");
    }

    [Fact]
    public void AverageTypeAndBlobCast_MatchSqlite()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE n(x)",
            "SELECT typeof(avg(x)), avg(x) FROM n",
            "INSERT INTO n VALUES(1), (2)",
            "SELECT typeof(avg(x)), avg(x) FROM n",
            "SELECT x, typeof(avg(x)) FROM n GROUP BY x ORDER BY x",
            "SELECT CAST('a' AS BLOB) = x'61', typeof(CAST('a' AS BLOB)), hex(CAST('a' AS BLOB))",
            "SELECT hex(CAST(12 AS BLOB)), hex(CAST(1.5 AS BLOB)), CAST(NULL AS BLOB) IS NULL");
    }

    [Fact]
    public void WindowSums_UseCompensatedSummation()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE w(g, o, x)",
            "INSERT INTO w VALUES(1, 1, 1e16), (1, 2, 1), (1, 3, -1e16), (1, 4, 1), (2, 5, 0.1), (2, 6, 0.2), (2, 7, NULL), (2, 8, 0.3)",
            "SELECT sum(x) OVER (ORDER BY o ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM w ORDER BY o",
            "SELECT total(x) OVER (ORDER BY o ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM w ORDER BY o",
            "SELECT avg(x) OVER (ORDER BY o ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM w ORDER BY o",
            "SELECT sum(x) OVER (ORDER BY o ROWS BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) FROM w ORDER BY o",
            "SELECT sum(x) OVER (ORDER BY o ROWS BETWEEN 2 PRECEDING AND CURRENT ROW) FROM w ORDER BY o",
            "SELECT avg(x) OVER (), sum(x) OVER (), total(x) OVER () FROM w ORDER BY o",
            "SELECT sum(x) OVER (PARTITION BY g ORDER BY o), total(x) OVER (PARTITION BY g ORDER BY o) FROM w ORDER BY o",
            "SELECT sum(x) OVER (ORDER BY o), avg(x) OVER (ORDER BY o) FROM w ORDER BY o",
            "SELECT typeof(sum(x) OVER (ORDER BY o ROWS BETWEEN CURRENT ROW AND CURRENT ROW)) FROM w ORDER BY o",
            "CREATE TABLE p(o, x)",
            "INSERT INTO p VALUES(1, 0.1), (1, 0.2), (2, NULL), (3, 0.3), (3, 7)",
            "SELECT o, sum(x) OVER (ORDER BY o), total(x) OVER (ORDER BY o) FROM p ORDER BY o, x",
            "CREATE TABLE big(i, v)",
            "INSERT INTO big VALUES(1, 9223372036854775807), (2, 1), (3, -5)",
            "SELECT sum(v) OVER (ORDER BY i ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM big",
            "SELECT sum(v) OVER (ORDER BY i) FROM big",
            "SELECT total(v) OVER (ORDER BY i) FROM big");
    }
}
