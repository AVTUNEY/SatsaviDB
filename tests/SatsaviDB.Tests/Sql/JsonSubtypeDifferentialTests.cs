using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class JsonSubtypeDifferentialTests
{
    public static IEnumerable<object[]> Queries()
    {
        string[] producers =
        [
            "json('[1, 2]')", "json('3')", "json('\"s\"')", "json('null')", "json_array(1, 'a')", "json_object('k', 1)",
            "json_set('{}', '$.a', 1)", "json_insert('[1]', '$[#]', 2)", "json_replace('{\"a\":1}', '$.a', 2)",
            "json_remove('[1,2]', '$[0]')", "json_patch('{\"a\":1}', '{\"b\":2}')", "json_extract('{\"a\":[1]}', '$.a')",
            "json_extract('{\"a\":\"[1]\"}', '$.a')", "json_extract('{\"a\":1}', '$.a', '$.b')", "'{\"a\":{\"b\":1}}' -> 'a'",
            "'{\"a\":\"x\"}' -> 'a'", "'{\"a\":null}' -> 'a'", "'{\"a\":true}' -> 'a'", "'{\"a\":{\"b\":1}}' ->> 'a'",
            "json_quote('[1]')", "json_quote(json('[1]'))", "'[1]'", "1", "1.5", "NULL", "'a\"b'", "upper(json('[\"a\"]'))",
            "(SELECT json('[1]'))", "json('[1]') || ''", "CASE WHEN 1 THEN json('[1]') END", "coalesce(NULL, json('[1]'))",
            "CAST(json('[1]') AS TEXT)", "+json('[1]')", "iif(1, json('[1]'), 0)",
        ];
        foreach (string value in producers)
        {
            yield return [$"SELECT json_quote({value}), json_array({value}, 5), json_object('x', {value})"];
            yield return [$"SELECT json_set('{{}}', '$.x', {value}), json_insert('[]', '$[0]', {value}), json_replace('[0]', '$[0]', {value})"];
            yield return [$"SELECT json_group_array({value}), json_group_object('k', {value}) FROM t"];
        }

        yield return ["SELECT json_group_array(json(doc)) FROM t"];
        yield return ["SELECT json_group_array(doc) FROM t"];
        yield return ["SELECT json_object('items', json_group_array(json_object('id', id))) FROM t"];
        yield return ["SELECT json_object('items', (SELECT json_group_array(id) FROM t))"];
        yield return ["SELECT json_array(json_group_array(id), json_group_object(id, doc)) FROM t"];
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public void JsonValues_AreEmbeddedAsJson(string sql)
    {
        using var db = new SqliteDifferentialPair();
        db.Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, doc)", "INSERT INTO t VALUES (1, '[1]'), (2, '{\"a\":2}')");
        db.AssertSameRows(sql);
    }

    [Fact]
    public void InvalidArguments_FailLikeSqlite()
        => SqliteScriptDifferential.AssertSameTranscript(
            "SELECT json_object('a')",
            "SELECT json_object(1, 2)",
            "SELECT json_object(NULL, 2)",
            "SELECT json_array(x'ffff')",
            "SELECT json_object('a', x'ffff')",
            "SELECT json_quote(x'ffff')",
            "SELECT json_group_array(x'ffff')",
            "SELECT json_set('{}', '$.a')");

    public static IEnumerable<object[]> Edits()
    {
        string[] documents =
            ["[1,2,3]", "{\"a\":1,\"b\":[1,{\"c\":2}],\"d\":{\"e\":null}}", "[]", "{}", "5", "\"s\"", "null", "[1.0, 1e2, \"\\u0041\", true]"];
        string[] paths =
            ["$", "$.a", "$.b", "$.b[0]", "$.b[1].c", "$.b[#]", "$.b[#-1]", "$.b[5]", "$.d.e", "$.d.x.y", "$.x[0]", "$.x[1]", "$.x[#]",
             "$.a.z", "$[0]", "$[1]", "$[#]", "$[#-1]", "$[#-9]", "$[3]", "$[7]", "$[0].q", "$.\"k y\""];
        foreach (string document in documents)
        {
            foreach (string path in paths)
                yield return [document, path];
        }
    }

    [Theory]
    [MemberData(nameof(Edits))]
    public void Edits_FollowSqlitePathRules(string document, string path)
    {
        using var db = new SqliteDifferentialPair();
        string arguments = $"'{document}', '{path}'";
        db.AssertSameRows($"SELECT json_set({arguments}, 9), json_insert({arguments}, 9), json_replace({arguments}, 9)");
        db.AssertSameRows($"SELECT json_set({arguments}, json('[7]')), json_insert({arguments}, 'txt'), json_replace({arguments}, NULL)");
        db.AssertSameRows($"SELECT json_remove({arguments})");
        db.AssertSameRows($"SELECT json_extract({arguments}), json_type({arguments})");
    }

    [Fact]
    public void Edits_WithSeveralOrInvalidPaths()
        => SqliteScriptDifferential.AssertSameTranscript(
            "SELECT json_set('[1]', '$[#]', 2, '$[#]', 3, '$[0]', 0)",
            "SELECT json_remove('[0,1,2,3]', '$[2]', '$[0]')",
            "SELECT json_remove('{\"a\":1,\"b\":2}', '$.a', '$.zz')",
            "SELECT json_insert('{\"a\":1}', NULL, 2, '$.b', 3)",
            "SELECT json_remove('{\"a\":1}', NULL)",
            "SELECT json_set(NULL, '$.a', 1)",
            "SELECT json_set('{bad', '$.a', 1)",
            "SELECT json_patch('{\"a\":{\"b\":1,\"c\":2},\"z\":[1]}', '{\"a\":{\"b\":null,\"d\":{\"e\":null,\"f\":3}},\"z\":{\"k\":1},\"n\":4}')",
            "SELECT json_patch('[1,2]', '{\"a\":1}')",
            "SELECT json_patch('{\"a\":1}', '[3]')",
            "SELECT json_patch('{\"a\":1}', 'null')",
            "SELECT json_patch(NULL, '{}')");
}
