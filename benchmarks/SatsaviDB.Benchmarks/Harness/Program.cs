using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text;
using BenchmarkDotNet.Running;
using Microsoft.Data.Sqlite;
using SatsaviDB;
using SatsaviDB.Compiler;
using SatsaviDB.IO;
using SatsaviDB.Storage;
using SatsaviDB.Execution;

namespace SatsaviDB.Benchmarks;

internal static class Program
{
    private const int QualifiedWriteMinimumIterations = 100_000;
    private static long s_writeSequence;
    [ThreadStatic]
    private static long s_lastResultChecksum;
    [ThreadStatic]
    private static bool s_orderSensitiveChecksum;
    private static readonly ConcurrentDictionary<string, CountingVfsMetrics> s_vfsMetricsByDatabase =
        new(StringComparer.Ordinal);
    private static readonly byte[] s_recordCodecSmallText = Encoding.UTF8.GetBytes("category");
    private static readonly byte[] s_recordCodecLargeText = Encoding.UTF8.GetBytes(LargePayload(20_000, 17));

    private static int Main(string[] args)
    {
        if (args.Contains("--scale", StringComparer.Ordinal))
            return ScaleQualification.Run(args);

        if (args.Contains("--benchmarkdotnet", StringComparer.Ordinal))
        {
            BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(
                args.Where(static arg => arg != "--benchmarkdotnet").ToArray());
            return 0;
        }

        var options = BenchmarkOptions.Parse(args);
        var benchmarks = new BenchmarkCase[]
        {
            new("scan", "full_scan", "SELECT id, category, amount, name FROM bench"),
            new("scan", "wide_projection", "SELECT id, category, amount, name, payload FROM bench"),
            new("scan", "text_projection", "SELECT name, payload FROM bench"),
            new("allocation", "full_scan_typed", "SELECT id, category, amount, name FROM bench", CompareSqlite: false, TypedConsume: true),
            new("allocation", "wide_projection_typed", "SELECT id, category, amount, name, payload FROM bench", CompareSqlite: false, TypedConsume: true),
            new("allocation", "text_projection_typed", "SELECT name, payload FROM bench", CompareSqlite: false, TypedConsume: true),
            new("allocation", "full_scan_utf8", "SELECT id, category, amount, name FROM bench", CompareSqlite: false, Utf8Consume: true),
            new("allocation", "wide_projection_utf8", "SELECT id, category, amount, name, payload FROM bench", CompareSqlite: false, Utf8Consume: true),
            new("allocation", "text_projection_utf8", "SELECT name, payload FROM bench", CompareSqlite: false, Utf8Consume: true),
            new("point", "indexed_point", "SELECT id, category, amount FROM bench WHERE id = 777", MinimumRows: 777),
            new("point", "prepared_repeated", "SELECT amount FROM bench WHERE id = ?1", PreparedPointLookup: true),
            new("index", "where_selective", "SELECT id, amount FROM bench WHERE category = 7"),
            new("index", "indexed_range", "SELECT id, amount FROM bench WHERE id >= 1000 AND id < 2000", MinimumRows: 2000),
            new("index", "covering_index_projection", "SELECT category, amount FROM bench WHERE category = 7 ORDER BY amount LIMIT 100"),
            new("index", "covering_index_projection_desc", "SELECT category, amount FROM bench WHERE category = 7 ORDER BY amount DESC LIMIT 100"),
            new("decompose", "covering_index_projection_prepared_step", "SELECT category, amount FROM bench WHERE category = 7 ORDER BY amount LIMIT 100", PreparedStatement: true, CountOnly: true),
            new("decompose", "covering_index_projection_desc_prepared_step", "SELECT category, amount FROM bench WHERE category = 7 ORDER BY amount DESC LIMIT 100", PreparedStatement: true, CountOnly: true),
            new("index", "covering_index_residual_where", "SELECT category, name FROM bench WHERE category = 7 AND name = 'name-999' ORDER BY amount"),
            new("predicate", "between_range", "SELECT id, amount FROM bench WHERE amount BETWEEN 100 AND 199"),
            new("predicate", "between_range_limit", "SELECT id, amount FROM bench WHERE amount BETWEEN 100 AND 199 LIMIT 10"),
            new("predicate", "in_list", "SELECT id FROM bench WHERE category IN (3, 7, 11, 19)"),
            new("predicate", "or_predicate", "SELECT id FROM bench WHERE category = 3 OR amount = 777"),
            new("predicate", "is_null", "SELECT id FROM nullable_data WHERE note IS NULL ORDER BY id"),
            new("predicate", "is_null_indexed", "SELECT id FROM nullable_data WHERE note IS NULL ORDER BY id", SetupSql: "CREATE INDEX IF NOT EXISTS idx_nullable_note ON nullable_data(note)"),
            new("predicate", "is_null_indexed_limit", "SELECT id FROM nullable_data WHERE note IS NULL ORDER BY id LIMIT 10", SetupSql: "CREATE INDEX IF NOT EXISTS idx_nullable_note ON nullable_data(note)"),
            new("predicate", "case_expression", "SELECT CASE WHEN amount < 250 THEN 'low' WHEN amount < 750 THEN 'mid' ELSE 'high' END, COUNT(*) FROM bench GROUP BY 1 ORDER BY 1"),
            new("sort", "order_by", "SELECT id, amount FROM bench ORDER BY amount"),
            new("sort", "order_by_limit", "SELECT id, amount FROM bench ORDER BY amount LIMIT 100"),
            new("sort", "order_by_text", "SELECT id, name FROM bench ORDER BY name LIMIT 1000"),
            new("sort", "order_by_text_offset", "SELECT id, name FROM bench ORDER BY name LIMIT 100 OFFSET 1000", MinimumRows: 1100),
            new("sort", "prepared_order_by_text_offset", "SELECT id, name FROM bench ORDER BY name LIMIT 100 OFFSET 1000", PreparedStatement: true, MinimumRows: 1100),
            new("decompose", "order_by_text_prepare", "SELECT id, name FROM bench ORDER BY name LIMIT 1000", PrepareOnly: true),
            new("decompose", "order_by_text_prepared_step", "SELECT id, name FROM bench ORDER BY name LIMIT 1000", PreparedStatement: true, CountOnly: true),
            new("decompose", "order_by_text_prepared_materialize", "SELECT id, name FROM bench ORDER BY name LIMIT 1000", PreparedStatement: true),
            new("aggregate", "count_all", "SELECT COUNT(*) FROM bench"),
            new("aggregate", "group_by", "SELECT category, COUNT(*), SUM(amount) FROM bench GROUP BY category"),
            new("aggregate", "prepared_group_by", "SELECT category, COUNT(*), SUM(amount) FROM bench GROUP BY category", PreparedStatement: true),
            new("aggregate", "group_by_having", "SELECT category, COUNT(*), SUM(amount) FROM bench GROUP BY category HAVING COUNT(*) > 10"),
            new("aggregate", "prepared_group_by_having", "SELECT category, COUNT(*), SUM(amount) FROM bench GROUP BY category HAVING COUNT(*) > 10", PreparedStatement: true),
            new("aggregate", "group_by_aggregate_mix", "SELECT category, COUNT(*), AVG(amount), MIN(amount), MAX(amount), SUM(amount) FROM bench GROUP BY category"),
            new("aggregate", "prepared_group_by_aggregate_mix", "SELECT category, COUNT(*), AVG(amount), MIN(amount), MAX(amount), SUM(amount) FROM bench GROUP BY category", PreparedStatement: true),
            new("aggregate", "group_by_computed_key", "SELECT category, amount / 100, COUNT(*), SUM(amount) FROM bench GROUP BY category, amount / 100"),
            new("aggregate", "prepared_group_by_computed_key", "SELECT category, amount / 100, COUNT(*), SUM(amount) FROM bench GROUP BY category, amount / 100", PreparedStatement: true),
            new("decompose", "prepared_group_by_computed_key_step", "SELECT category, amount / 100, COUNT(*), SUM(amount) FROM bench GROUP BY category, amount / 100", PreparedStatement: true, CountOnly: true),
            new("aggregate", "group_by_hidden_having", "SELECT category, COUNT(*), SUM(amount) FROM bench GROUP BY category HAVING AVG(amount) > 0"),
            new("aggregate", "prepared_group_by_hidden_having", "SELECT category, COUNT(*), SUM(amount) FROM bench GROUP BY category HAVING AVG(amount) > 0", PreparedStatement: true),
            new("aggregate", "aggregate_mix", "SELECT COUNT(*), AVG(amount), MIN(amount), MAX(amount), SUM(amount) FROM bench"),
            new("aggregate", "distinct_aggregate", "SELECT COUNT(DISTINCT category), COUNT(DISTINCT amount) FROM bench"),
            new("aggregate", "prepared_distinct_aggregate", "SELECT COUNT(DISTINCT category), COUNT(DISTINCT amount) FROM bench", PreparedStatement: true),
            new("aggregate", "group_by_count_distinct", "SELECT category, COUNT(DISTINCT amount) FROM bench GROUP BY category"),
            new("join", "join", "SELECT b.id, l.label FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id < 2000"),
            new("join", "rowid_range_join", "SELECT b.id, l.label FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200"),
            new("join", "prepared_rowid_range_join", "SELECT b.id, l.label FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200", PreparedStatement: true),
            new("decompose", "prepared_rowid_range_join_step", "SELECT b.id, l.label FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200", PreparedStatement: true, CountOnly: true),
            new("join", "aggregate_rowid_range_join", "SELECT SUM(b.amount) FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200"),
            new("join", "grouped_aggregate_rowid_range_join", "SELECT l.label, COUNT(*), SUM(b.amount) FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200 GROUP BY l.label"),
            new("join", "composite_index_join", "SELECT b.id, p.label FROM bench b JOIN lookup_pair p ON p.category = b.category AND p.bucket = (b.amount / 100) WHERE b.id < 2000"),
            new("join", "join_order_selective_three_way", "SELECT b.id, p.label, l.label FROM lookup l JOIN lookup_pair p ON p.category = l.category JOIN bench b ON b.category = p.category WHERE b.id = 777", MinimumRows: 777),
            new("join", "prepared_selective_two_way", "SELECT b.id, p.label FROM lookup_pair p JOIN bench b ON b.category = p.category WHERE b.id = 777", PreparedStatement: true, MinimumRows: 777),
            new("join", "prepared_join_order_selective_three_way", "SELECT b.id, p.label, l.label FROM lookup l JOIN lookup_pair p ON p.category = l.category JOIN bench b ON b.category = p.category WHERE b.id = 777", PreparedStatement: true, MinimumRows: 777),
            new("join", "prepared_composite_prefix_lookup", "SELECT category, bucket, label FROM lookup_pair WHERE category = 9", PreparedStatement: true),
            new("join", "prepared_aggregate_rowid_range_join", "SELECT SUM(b.amount) FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200", PreparedStatement: true),
            new("join", "prepared_grouped_aggregate_rowid_range_join", "SELECT l.label, COUNT(*), SUM(b.amount) FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200 GROUP BY l.label", PreparedStatement: true),
            new("join", "prepared_composite_index_join", "SELECT b.id, p.label FROM bench b JOIN lookup_pair p ON p.category = b.category AND p.bucket = (b.amount / 100) WHERE b.id < 2000", PreparedStatement: true),
            new("decompose", "prepared_composite_index_join_step", "SELECT b.id, p.label FROM bench b JOIN lookup_pair p ON p.category = b.category AND p.bucket = (b.amount / 100) WHERE b.id < 2000", PreparedStatement: true, CountOnly: true),
            new("join", "composite_index_join_covering_inner", "SELECT p.category, p.bucket, p.label FROM bench b JOIN lookup_pair p ON p.category = b.category AND p.bucket = (b.amount / 100) WHERE b.id < 2000"),
            new("join", "composite_index_join_noncovering_inner", "SELECT p.category, p.bucket, p.notes FROM bench b JOIN lookup_pair p ON p.category = b.category AND p.bucket = (b.amount / 100) WHERE b.id < 2000"),
            new("join", "selective_outer_join", "SELECT b.id, l.label FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 110"),
            new("join", "selective_inner_join", "SELECT b.id, l.label FROM bench b JOIN lookup l ON b.category = l.category WHERE l.category = 7"),
            new("join", "left_join_misses", "SELECT n.id, l.label FROM nullable_data n LEFT JOIN lookup l ON l.category = n.category WHERE n.id < 1000 ORDER BY n.id"),
            new("join", "self_join", "SELECT a.id, b.id FROM bench a JOIN bench b ON b.id = a.id + 1 WHERE a.id < 1000"),
            new("join", "prepared_self_join", "SELECT a.id, b.id FROM bench a JOIN bench b ON b.id = a.id + 1 WHERE a.id < 1000", PreparedStatement: true),
            new("subquery", "subquery_in", "SELECT id FROM bench WHERE category IN (SELECT category FROM lookup WHERE category < 5)"),
            new("subquery", "subquery_exists", "SELECT id FROM bench b WHERE EXISTS (SELECT 1 FROM lookup l WHERE l.category = b.category AND l.category < 5)"),
            new("subquery", "scalar_subquery", "SELECT (SELECT label FROM lookup l WHERE l.category = b.category) FROM bench b WHERE id < 1000"),
            new("subquery", "not_exists", "SELECT id FROM nullable_data n WHERE NOT EXISTS (SELECT 1 FROM lookup l WHERE l.category = n.category)"),
            new("cte", "cte", "WITH hot AS (SELECT id, amount FROM bench WHERE amount > 500) SELECT COUNT(*) FROM hot"),
            new("cte", "recursive_cte", "WITH RECURSIVE cnt(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM cnt WHERE n<1000) SELECT MAX(n) FROM cnt"),
            new("cte", "recursive_cte_aggregate", "WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<1000) SELECT SUM(n*n) FROM numbers"),
            new("cte", "recursive_cte_chain", "WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<1000), squares AS (SELECT n, n*n AS square FROM numbers) SELECT SUM(square) FROM squares"),
            new("cte", "recursive_cte_chain_rows", "WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<1000), squares AS (SELECT n, n*n AS square FROM numbers) SELECT n, square FROM squares"),
            new("window", "window", "SELECT id, ROW_NUMBER() OVER (ORDER BY amount) FROM bench LIMIT 1000"),
            new("window", "window_partition", "SELECT category, amount, ROW_NUMBER() OVER (PARTITION BY category ORDER BY amount) FROM bench LIMIT 1000"),
            new("window", "rank_dense_rank", "SELECT id, RANK() OVER (ORDER BY amount DESC), DENSE_RANK() OVER (ORDER BY amount DESC) FROM bench LIMIT 1000"),
            new("window", "lag_lead", "SELECT id, amount - LAG(amount, 1, amount) OVER (ORDER BY id), LEAD(amount, 1, amount) OVER (ORDER BY id) - amount FROM bench LIMIT 1000"),
            new("window", "moving_sum_rows", "SELECT id, SUM(amount) OVER (ORDER BY id ROWS BETWEEN 5 PRECEDING AND 5 FOLLOWING) FROM bench LIMIT 1000"),
            new("function", "like_prefix", "SELECT id FROM bench WHERE name LIKE 'name-12%' ORDER BY id"),
            new("function", "like_prefix_indexed", "SELECT id FROM bench WHERE name LIKE 'name-12%'", SetupSql: "CREATE INDEX IF NOT EXISTS idx_bench_name ON bench(name)"),
            new("function", "string_function", "SELECT lower(name), length(payload) FROM bench WHERE id < 1000"),
            new("function", "string_concat", "SELECT name || ':' || category FROM bench WHERE id < 1000"),
            new("function", "string_transform_mix", "SELECT upper(name), substr(payload, 1, 8), replace(name, 'name', 'n') FROM bench WHERE id < 1000"),
            new("function", "coalesce_nullif", "SELECT coalesce(note, 'missing'), nullif(category, 7) FROM nullable_data WHERE id < 1000"),
            new("json", "json_extract", "SELECT id, json_extract(doc, '$.category'), json_extract(doc, '$.nested.score') FROM json_docs WHERE id < 1000"),
            new("decompose", "json_extract_prepare", "SELECT id, json_extract(doc, '$.category'), json_extract(doc, '$.nested.score') FROM json_docs WHERE id < 1000", PrepareOnly: true),
            new("decompose", "json_extract_prepared_step", "SELECT id, json_extract(doc, '$.category'), json_extract(doc, '$.nested.score') FROM json_docs WHERE id < 1000", PreparedStatement: true, CountOnly: true),
            new("decompose", "json_extract_prepared_materialize", "SELECT id, json_extract(doc, '$.category'), json_extract(doc, '$.nested.score') FROM json_docs WHERE id < 1000", PreparedStatement: true),
            new("json", "json_array_length", "SELECT id, json_array_length(doc, '$.tags') FROM json_docs WHERE id < 1000"),
            new("json", "json_each", "SELECT j.value FROM json_docs d, json_each(d.doc, '$.tags') j WHERE d.id < 100 ORDER BY d.id, j.key"),
            new("json", "prepared_json_each", "SELECT j.value FROM json_docs d, json_each(d.doc, '$.tags') j WHERE d.id < 100 ORDER BY d.id, j.key", PreparedStatement: true),
            new("json", "json_each_limit", "SELECT j.value FROM json_docs d, json_each(d.doc, '$.tags') j WHERE d.id < 1000 LIMIT 10"),
            new("json", "prepared_json_each_limit", "SELECT j.value FROM json_docs d, json_each(d.doc, '$.tags') j WHERE d.id < 1000 LIMIT 10", PreparedStatement: true),
            new("json", "json_tree", "SELECT j.key, j.value, j.type FROM json_docs d, json_tree(d.doc, '$.nested') j WHERE d.id < 100 AND j.type <> 'object'"),
            new("virtual", "fts_match", "SELECT rowid, title FROM docs_fts WHERE docs_fts MATCH 'alpha' ORDER BY rowid LIMIT 1000"),
            new("decompose", "fts_match_prepare", "SELECT rowid, title FROM docs_fts WHERE docs_fts MATCH 'alpha' ORDER BY rowid LIMIT 1000", PrepareOnly: true),
            new("decompose", "fts_match_prepared_step", "SELECT rowid, title FROM docs_fts WHERE docs_fts MATCH 'alpha' ORDER BY rowid LIMIT 1000", PreparedStatement: true, CountOnly: true),
            new("decompose", "fts_match_prepared_materialize", "SELECT rowid, title FROM docs_fts WHERE docs_fts MATCH 'alpha' ORDER BY rowid LIMIT 1000", PreparedStatement: true),
            new("virtual", "rtree_range", "SELECT id FROM points_idx WHERE minX >= 100 AND maxX <= 900 AND minY >= 50 AND maxY <= 950 ORDER BY id LIMIT 1000"),
            new("virtual", "generate_series", "SELECT value FROM generate_series(1, 10000)", CompareSqlite: false),
            new("metadata", "pragma_table_info", "SELECT name, lower(type), pk FROM pragma_table_info('bench')"),
            new("metadata", "prepared_pragma_table_info", "SELECT name, lower(type), pk FROM pragma_table_info('bench')", PreparedStatement: true),
            new("parser", "parse_select", "SELECT id, category, amount FROM bench WHERE category = 7 ORDER BY amount LIMIT 25", CompareSqlite: false, ParserPrepare: true),
            new("parser", "parse_join_aggregate", "SELECT l.label, COUNT(*), SUM(b.amount) FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 GROUP BY l.label HAVING COUNT(*) > 1", CompareSqlite: false, ParserPrepare: true),
            new("record-codec", "decode_small_text", "", CompareSqlite: false, RecordDecodeSmall: true),
            new("record-codec", "decode_large_text", "", CompareSqlite: false, RecordDecodeLarge: true),
            new("btree", "point_seek", "SELECT amount FROM bench WHERE id = 777", MinimumRows: 777),
            new("btree", "sequential_scan", "SELECT id FROM bench ORDER BY id"),
            new("btree", "split_insert", "INSERT INTO btree_split_target(id, payload) VALUES (?1, ?2)", PreparedStatement: true, CompareSqlite: false, NonQuery: true, ParameterizedWrite: true),
            new("btree", "integrity_check", "PRAGMA integrity_check", CompareSqlite: false),
            new("vdbe", "step_full_scan", "SELECT id, category, amount FROM bench", PreparedStatement: true, CompareSqlite: false, CountOnly: true),
            new("vdbe", "step_text_scan", "SELECT name, payload FROM bench", PreparedStatement: true, CompareSqlite: false, CountOnly: true),
            new("vdbe", "step_join", "SELECT b.id, l.label FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id < 2000", PreparedStatement: true, CompareSqlite: false, CountOnly: true),
            new("compound", "union_all", "SELECT id FROM bench WHERE id < 500 UNION ALL SELECT id FROM bench WHERE id >= 500 AND id < 1000"),
            new("compound", "union_distinct", "SELECT category FROM bench WHERE id < 2000 UNION SELECT category FROM lookup"),
            new("compound", "intersect", "SELECT category FROM bench WHERE id < 2000 INTERSECT SELECT category FROM lookup WHERE category < 16"),
            new("compound", "except", "SELECT category FROM bench WHERE id < 2000 EXCEPT SELECT category FROM lookup WHERE category < 16"),
            new("compound", "union_distinct_large_step", "SELECT id, payload FROM bench WHERE id < 8000 UNION SELECT id, payload FROM bench WHERE id >= 4000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 8000),
            new("compound", "intersect_large_step", "SELECT id, payload FROM bench WHERE id < 8000 INTERSECT SELECT id, payload FROM bench WHERE id >= 4000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 8000),
            new("compound", "except_large_step", "SELECT id, payload FROM bench WHERE id < 8000 EXCEPT SELECT id, payload FROM bench WHERE id >= 4000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 8000),
            new("compound-attribution", "compound_left_scan_large_step", "SELECT id, payload FROM bench WHERE id < 8000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 8000),
            new("compound-attribution", "compound_right_scan_large_step", "SELECT id, payload FROM bench WHERE id >= 4000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 8000),
            new("compound-attribution", "union_all_large_step", "SELECT id, payload FROM bench WHERE id < 8000 UNION ALL SELECT id, payload FROM bench WHERE id >= 4000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 8000),
            new("compound-attribution", "union_distinct_integer_large_step", "SELECT id FROM bench WHERE id < 8000 UNION SELECT id FROM bench WHERE id >= 4000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 8000),
            new("compound-attribution", "intersect_integer_large_step", "SELECT id FROM bench WHERE id < 8000 INTERSECT SELECT id FROM bench WHERE id >= 4000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 8000),
            new("compound-attribution", "except_integer_large_step", "SELECT id FROM bench WHERE id < 8000 EXCEPT SELECT id FROM bench WHERE id >= 4000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 8000),
            new("compound-attribution", "union_distinct_large_materialize", "SELECT id, payload FROM bench WHERE id < 8000 UNION SELECT id, payload FROM bench WHERE id >= 4000", PreparedStatement: true, CompareSqlite: false, MinimumRows: 8000),
            new("compound-scale", "union_distinct_100k_step", "SELECT id, payload FROM bench WHERE id < 80000 UNION SELECT id, payload FROM bench WHERE id >= 40000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 100000),
            new("compound-scale", "intersect_100k_step", "SELECT id, payload FROM bench WHERE id < 80000 INTERSECT SELECT id, payload FROM bench WHERE id >= 40000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 100000),
            new("compound-scale", "except_100k_step", "SELECT id, payload FROM bench WHERE id < 80000 EXCEPT SELECT id, payload FROM bench WHERE id >= 40000", PreparedStatement: true, CountOnly: true, CompareSqlite: false, MinimumRows: 100000),
            new("write", "insert_prepared", "INSERT INTO write_target(id, category, amount, name) VALUES (?1, ?2, ?3, ?4)", PreparedStatement: true, NonQuery: true, ParameterizedWrite: true),
            new("write", "update_indexed", "UPDATE write_update SET amount = amount + 1 WHERE id = ?1", PreparedStatement: true, NonQuery: true, ParameterizedWrite: true),
            new("write", "delete_indexed", "DELETE FROM write_delete WHERE id = ?1", PreparedStatement: true, NonQuery: true, ParameterizedWrite: true),
            new("write", "update_rowid_pk", "UPDATE write_update SET amount = amount + 1 WHERE id = ?1", PreparedStatement: true, NonQuery: true, ParameterizedWrite: true),
            new("write", "delete_rowid_pk", "DELETE FROM write_delete WHERE id = ?1", PreparedStatement: true, NonQuery: true, ParameterizedWrite: true),
            new("write", "update_secondary_indexed", "UPDATE write_secondary_update SET amount = amount + 1 WHERE category = ?1", PreparedStatement: true, NonQuery: true, ParameterizedWrite: true),
            new("write", "update_secondary_index_key", "UPDATE write_secondary_update SET category = category WHERE category = ?1", PreparedStatement: true, NonQuery: true, ParameterizedWrite: true),
            new("write", "delete_secondary_indexed", "DELETE FROM write_secondary_delete WHERE category = ?1", PreparedStatement: true, NonQuery: true, ParameterizedWrite: true),
            new("transaction", "deferred_begin_commit", "", CompareSqlite: false, TransactionLifecycle: true),
            new("transaction", "deferred_begin_rollback", "", CompareSqlite: false, TransactionLifecycle: true),
            new("transaction", "immediate_begin_commit", "", CompareSqlite: false, TransactionLifecycle: true),
            new("wal", "batched_commit", "", CompareSqlite: false, WalBatchedCommit: true),
            new("concurrency", "concurrent_autocommit", "", ConcurrentWrite: true),
            new("wal", "checkpoint", "", CompareSqlite: false, WalCheckpoint: true),
            new("recovery", "wal_open_with_pending_frames", "", CompareSqlite: false, WalRecoveryOpen: true),
            new("large-record", "large_text_read", "SELECT id, payload FROM large_records", CompareSqlite: false),
            new("large-record", "large_text_insert_prepared", "INSERT INTO large_records(id, payload) VALUES (?1, ?2)", PreparedStatement: true, CompareSqlite: false, NonQuery: true, ParameterizedWrite: true),
            new("free-space", "payload_replace_churn", "INSERT OR REPLACE INTO churn_target(id, payload) VALUES (?1, ?2)", PreparedStatement: true, CompareSqlite: false, NonQuery: true, ParameterizedWrite: true),
            new("pagecache", "page_cache_hit", "", CompareSqlite: false, PageCacheHit: true),
            new("pagecache", "page_cache_miss", "", CompareSqlite: false, PageCacheMiss: true),
            new("schema", "schema_open", "", CompareSqlite: false, SchemaOpen: true),
            new("schema", "schema_index_open", "", CompareSqlite: false, SchemaOpen: true),
            new("constraint", "unique_insert", "INSERT INTO unique_target(id, name) VALUES (?1, ?2)", PreparedStatement: true, NonQuery: true, ParameterizedWrite: true),
            new("constraint", "foreign_key_insert", "INSERT INTO child_target(id, parent_id) VALUES (?1, ?2)", PreparedStatement: true, NonQuery: true, ParameterizedWrite: true),
        };

        if (options.ListOnly)
        {
            Console.WriteLine("category,scenario,sqlite,prepared,minimum_rows,sql");
            foreach (var benchmark in benchmarks)
            {
                if (options.ShouldRun(benchmark))
                    Console.WriteLine($"{benchmark.Category},{benchmark.Name},{benchmark.CompareSqlite},{benchmark.PreparedPointLookup || benchmark.PreparedStatement},{benchmark.MinimumRows},\"{benchmark.Sql.Replace("\"", "\"\"")}\"");
            }

            return 0;
        }

        var undersized = benchmarks
            .Where(options.ShouldRun)
            .Where(benchmark => options.Rows < benchmark.MinimumRows)
            .ToArray();
        if (undersized.Length > 0)
        {
            string requirements = string.Join(", ", undersized.Select(
                benchmark => $"{benchmark.Name} requires {benchmark.MinimumRows:N0}"));
            Console.Error.WriteLine(
                $"--rows {options.Rows:N0} is too small for the selected workload(s): {requirements}.");
            return 2;
        }

        string? tempDir = null;
        CountingVfsMetrics? vfsMetrics = options.InstrumentVfs ? new CountingVfsMetrics() : null;
        string dataSource = ":memory:";
        if (options.StorageMode == "file")
        {
            tempDir = Path.Combine(Path.GetTempPath(), "satsavidb-bench-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            dataSource = Path.Combine(tempDir, "bench.sdb");
        }

        if (vfsMetrics != null)
        {
            s_vfsMetricsByDatabase[NormalizeDatabasePath(dataSource)] = vfsMetrics;
            SatsaviConnection.VirtualFileSystemFactory = path =>
                new CountingVfs(path == ":memory:" ? MemoryVfs.Instance : new DefaultVfs(),
                    s_vfsMetricsByDatabase.TryGetValue(NormalizeDatabasePath(path), out var metrics)
                        ? metrics
                        : vfsMetrics);
        }

        using var conn = new SatsaviConnection(dataSource);
        conn.Open();
        if (options.JournalMode == "wal")
            Exec(conn, "PRAGMA journal_mode=WAL");
        Exec(conn, $"PRAGMA synchronous={options.SynchronousMode}");

        Console.WriteLine($"SQL benchmarks | rows={options.Rows} iterations={options.Iterations} warmup={options.WarmupIterations} min_warmup_ms={options.MinimumWarmupMilliseconds} min_sample_ms={options.MinimumSampleMilliseconds} runs={options.Runs} engine={options.EngineMode} sqlite={options.CompareSqlite} storage={options.StorageMode} journal={options.JournalMode} synchronous={options.SynchronousMode} cache_size={options.CacheSize?.ToString() ?? "default"} writers={string.Join(',', options.ConcurrentWriterCounts)} group_commit_delay_ms={options.GroupCommitDelayMilliseconds} group_commit_max_batch={options.GroupCommitMaxBatchSize} instrument_vfs={options.InstrumentVfs} filter={options.ScenarioFilter ?? "all"}");
        Console.WriteLine("engine,category,scenario,run,iterations,rows,total_ms,avg_ms,p95_ms,p99_ms,rows_per_sec,allocated_bytes,gen0,gen1,gen2,vfs_read_calls,vfs_write_calls,vfs_sync_calls,vfs_full_sync_calls,vfs_bytes_read,vfs_bytes_written,vfs_max_file_size,validation_rows,validation_checksum");

        if (options.EngineMode != "sqlite")
        {
            Seed(conn, options.Rows);
            if (options.CacheSize.HasValue)
                Exec(conn, $"PRAGMA cache_size = {options.CacheSize.Value}");

            foreach (var benchmark in benchmarks)
            {
                if (!options.ShouldRun(benchmark))
                    continue;
                for (int run = 1; run <= options.Runs; run++)
                {
                    if (benchmark.ConcurrentWrite)
                    {
                        foreach (int writerCount in options.ConcurrentWriterCounts)
                            RunSatsaviConcurrentWriteBenchmark(dataSource, benchmark, options,
                                run, writerCount, vfsMetrics);
                    }
                    else
                        RunSatsaviBenchmark(conn, benchmark, options, run, vfsMetrics);
                }
            }
        }

        if (options.CompareSqlite && options.EngineMode != "satsavi")
        {
            string sqliteDataSource = options.StorageMode == "file"
                ? $"Data Source={Path.Combine(tempDir!, "sqlite-bench.db")};Pooling=False"
                : "Data Source=:memory:";
            using var sqlite = new SqliteConnection(sqliteDataSource);
            sqlite.Open();
            if (options.JournalMode == "wal" && options.StorageMode == "file")
            {
                using var journalCmd = sqlite.CreateCommand();
                journalCmd.CommandText = "PRAGMA journal_mode=WAL";
                journalCmd.ExecuteNonQuery();
            }
            Exec(sqlite, $"PRAGMA synchronous={options.SynchronousMode}");
            Exec(sqlite, "PRAGMA foreign_keys=ON");
            if (options.CacheSize.HasValue)
                Exec(sqlite, $"PRAGMA cache_size={options.CacheSize.Value}");
            using (var verify = sqlite.CreateCommand())
            {
                verify.CommandText = "PRAGMA synchronous";
                int actualSync = Convert.ToInt32(verify.ExecuteScalar());
                int expectedSync = options.SynchronousMode switch
                {
                    "OFF" => 0,
                    "NORMAL" => 1,
                    "FULL" => 2,
                    "EXTRA" => 3,
                    _ => 2,
                };
                if (actualSync != expectedSync)
                    throw new InvalidOperationException(
                        $"SQLite synchronous mode mismatch: expected {expectedSync}, got {actualSync}.");
                if (options.JournalMode == "wal" && options.StorageMode == "file")
                {
                    verify.CommandText = "PRAGMA journal_mode";
                    string actualJournal = Convert.ToString(verify.ExecuteScalar()) ?? "";
                    if (!string.Equals(actualJournal, "wal", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            $"SQLite journal mode mismatch: expected WAL, got {actualJournal}.");
                }
            }
            Seed(sqlite, options.Rows);

            foreach (var benchmark in benchmarks)
            {
                if (!benchmark.CompareSqlite || !options.ShouldRun(benchmark))
                    continue;
                for (int run = 1; run <= options.Runs; run++)
                {
                    if (benchmark.ConcurrentWrite)
                    {
                        foreach (int writerCount in options.ConcurrentWriterCounts)
                            RunSqliteConcurrentWriteBenchmark(sqliteDataSource, benchmark,
                                options, run, writerCount);
                    }
                    else
                        RunSqliteBenchmark(sqlite, benchmark, options, run);
                }
            }
        }

        SatsaviConnection.VirtualFileSystemFactory = null;
        if (tempDir != null)
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch { }
        }

        return 0;
    }

    private static void Seed(SatsaviConnection conn, int rows)
    {
        Exec(conn, "CREATE TABLE bench(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, name TEXT, payload TEXT)");
        Exec(conn, "CREATE TABLE lookup(category INTEGER PRIMARY KEY, label TEXT)");
        Exec(conn, "CREATE TABLE lookup_pair(category INTEGER, bucket INTEGER, label TEXT, notes TEXT)");
        Exec(conn, "CREATE TABLE nullable_data(id INTEGER PRIMARY KEY, category INTEGER, note TEXT, value INTEGER)");
        Exec(conn, "CREATE TABLE json_docs(id INTEGER PRIMARY KEY, doc TEXT)");
        Exec(conn, "CREATE VIRTUAL TABLE docs_fts USING fts5(title, body)");
        Exec(conn, "CREATE VIRTUAL TABLE points_idx USING rtree(id, minX, maxX, minY, maxY)");
        Exec(conn, "CREATE TABLE write_target(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, name TEXT)");
        Exec(conn, "CREATE TABLE concurrent_target(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");
        Exec(conn, "CREATE TABLE write_update(id INTEGER PRIMARY KEY, amount INTEGER)");
        Exec(conn, "CREATE TABLE write_delete(id INTEGER PRIMARY KEY, amount INTEGER)");
        Exec(conn, "CREATE TABLE write_secondary_update(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        Exec(conn, "CREATE TABLE write_secondary_delete(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        Exec(conn, "CREATE TABLE unique_target(id INTEGER PRIMARY KEY, name TEXT UNIQUE)");
        Exec(conn, "CREATE TABLE parent_target(id INTEGER PRIMARY KEY)");
        Exec(conn, "CREATE TABLE child_target(id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES parent_target(id))");
        Exec(conn, "CREATE TABLE large_records(id INTEGER PRIMARY KEY, payload TEXT)");
        Exec(conn, "CREATE TABLE churn_target(id INTEGER PRIMARY KEY, payload TEXT)");
        Exec(conn, "CREATE TABLE btree_split_target(id INTEGER PRIMARY KEY, payload TEXT)");
        Exec(conn, "CREATE INDEX idx_bench_category_amount ON bench(category, amount)");
        Exec(conn, "CREATE INDEX idx_bench_category_amount_name ON bench(category, amount, name)");
        Exec(conn, "CREATE INDEX idx_bench_amount ON bench(amount)");
        Exec(conn, "CREATE INDEX idx_lookup_pair_category_bucket_label ON lookup_pair(category, bucket, label)");
        Exec(conn, "CREATE INDEX idx_nullable_category ON nullable_data(category)");
        Exec(conn, "CREATE INDEX idx_write_secondary_update_category ON write_secondary_update(category)");
        Exec(conn, "CREATE INDEX idx_write_secondary_delete_category ON write_secondary_delete(category)");

        Exec(conn, "BEGIN");
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO lookup(category, label) VALUES (?1, ?2)";
            cmd.Prepare();
            for (int i = 0; i < 32; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", "label-" + i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO lookup_pair(category, bucket, label, notes) VALUES (?1, ?2, ?3, ?4)";
            cmd.Prepare();
            for (int category = 0; category < 32; category++)
            {
                for (int bucket = 0; bucket < 10; bucket++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("?1", category);
                    cmd.Parameters.AddWithValue("?2", bucket);
                    cmd.Parameters.AddWithValue("?3", "pair-" + category + "-" + bucket);
                    cmd.Parameters.AddWithValue("?4", "notes-" + category + "-" + bucket);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO bench(id, category, amount, name, payload) VALUES (?1, ?2, ?3, ?4, ?5)";
            cmd.Prepare();
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i & 31);
                cmd.Parameters.AddWithValue("?3", (i * 37) % 1000);
                cmd.Parameters.AddWithValue("?4", "name-" + i);
                cmd.Parameters.AddWithValue("?5", "payload-" + (i % 128));
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO nullable_data(id, category, note, value) VALUES (?1, ?2, ?3, ?4)";
            cmd.Prepare();
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i % 11 == 0 ? DBNull.Value : i & 31);
                cmd.Parameters.AddWithValue("?3", i % 5 == 0 ? DBNull.Value : "note-" + (i % 64));
                cmd.Parameters.AddWithValue("?4", i % 7 == 0 ? DBNull.Value : (i * 13) % 1000);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO json_docs(id, doc) VALUES (?1, ?2)";
            cmd.Prepare();
            for (int i = 1; i <= rows; i++)
            {
                string doc = "{\"id\":" + i +
                    ",\"category\":" + (i & 31) +
                    ",\"tags\":[\"tag" + (i % 5) + "\",\"tag" + ((i + 1) % 5) +
                    "\"],\"nested\":{\"score\":" + ((i * 37) % 1000) + "}}";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", doc);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO docs_fts(rowid, title, body) VALUES (?1, ?2, ?3)";
            cmd.Prepare();
            for (int i = 1; i <= rows; i++)
            {
                string token = i % 3 == 0 ? "alpha beta" : i % 3 == 1 ? "alpha gamma" : "delta beta";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", "doc-" + i);
                cmd.Parameters.AddWithValue("?3", token + " payload " + (i % 128));
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO points_idx(id, minX, maxX, minY, maxY) VALUES (?1, ?2, ?3, ?4, ?5)";
            cmd.Prepare();
            for (int i = 1; i <= rows; i++)
            {
                double x = (i * 17) % 1000;
                double y = (i * 29) % 1000;
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", x);
                cmd.Parameters.AddWithValue("?3", x + 0.5);
                cmd.Parameters.AddWithValue("?4", y);
                cmd.Parameters.AddWithValue("?5", y + 0.5);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO write_update(id, amount) VALUES (?1, ?2)";
            cmd.Prepare();
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO write_delete(id, amount) VALUES (?1, ?2)";
            cmd.Prepare();
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO parent_target(id) VALUES (?1)";
            cmd.Prepare();
            for (int i = 1; i <= 32; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO write_secondary_update(id, category, amount) VALUES (?1, ?2, ?3)";
            cmd.Prepare();
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i % 257);
                cmd.Parameters.AddWithValue("?3", i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO write_secondary_delete(id, category, amount) VALUES (?1, ?2, ?3)";
            cmd.Prepare();
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i % 257);
                cmd.Parameters.AddWithValue("?3", i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO large_records(id, payload) VALUES (?1, ?2)";
            cmd.Prepare();
            for (int i = 1; i <= 16; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", LargePayload(20_000, i));
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO churn_target(id, payload) VALUES (?1, ?2)";
            cmd.Prepare();
            for (int i = 1; i <= 64; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", LargePayload(1_200, i));
                cmd.ExecuteNonQuery();
            }
        }
        Exec(conn, "COMMIT");
        Exec(conn, "ANALYZE");
    }

    private static void Seed(SqliteConnection conn, int rows)
    {
        Exec(conn, "CREATE TABLE bench(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, name TEXT, payload TEXT)");
        Exec(conn, "CREATE TABLE lookup(category INTEGER PRIMARY KEY, label TEXT)");
        Exec(conn, "CREATE TABLE lookup_pair(category INTEGER, bucket INTEGER, label TEXT, notes TEXT)");
        Exec(conn, "CREATE TABLE nullable_data(id INTEGER PRIMARY KEY, category INTEGER, note TEXT, value INTEGER)");
        Exec(conn, "CREATE TABLE json_docs(id INTEGER PRIMARY KEY, doc TEXT)");
        Exec(conn, "CREATE VIRTUAL TABLE docs_fts USING fts5(title, body)");
        Exec(conn, "CREATE VIRTUAL TABLE points_idx USING rtree(id, minX, maxX, minY, maxY)");
        Exec(conn, "CREATE TABLE write_target(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, name TEXT)");
        Exec(conn, "CREATE TABLE concurrent_target(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");
        Exec(conn, "CREATE TABLE write_update(id INTEGER PRIMARY KEY, amount INTEGER)");
        Exec(conn, "CREATE TABLE write_delete(id INTEGER PRIMARY KEY, amount INTEGER)");
        Exec(conn, "CREATE TABLE write_secondary_update(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        Exec(conn, "CREATE TABLE write_secondary_delete(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        Exec(conn, "CREATE TABLE unique_target(id INTEGER PRIMARY KEY, name TEXT UNIQUE)");
        Exec(conn, "CREATE TABLE parent_target(id INTEGER PRIMARY KEY)");
        Exec(conn, "CREATE TABLE child_target(id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES parent_target(id))");
        Exec(conn, "CREATE TABLE large_records(id INTEGER PRIMARY KEY, payload TEXT)");
        Exec(conn, "CREATE TABLE churn_target(id INTEGER PRIMARY KEY, payload TEXT)");
        Exec(conn, "CREATE INDEX idx_bench_category_amount ON bench(category, amount)");
        Exec(conn, "CREATE INDEX idx_bench_category_amount_name ON bench(category, amount, name)");
        Exec(conn, "CREATE INDEX idx_bench_amount ON bench(amount)");
        Exec(conn, "CREATE INDEX idx_lookup_pair_category_bucket_label ON lookup_pair(category, bucket, label)");
        Exec(conn, "CREATE INDEX idx_nullable_category ON nullable_data(category)");
        Exec(conn, "CREATE INDEX idx_write_secondary_update_category ON write_secondary_update(category)");
        Exec(conn, "CREATE INDEX idx_write_secondary_delete_category ON write_secondary_delete(category)");

        Exec(conn, "BEGIN");
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO lookup(category, label) VALUES (?1, ?2)";
            for (int i = 0; i < 32; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", "label-" + i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO lookup_pair(category, bucket, label, notes) VALUES (?1, ?2, ?3, ?4)";
            for (int category = 0; category < 32; category++)
            {
                for (int bucket = 0; bucket < 10; bucket++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("?1", category);
                    cmd.Parameters.AddWithValue("?2", bucket);
                    cmd.Parameters.AddWithValue("?3", "pair-" + category + "-" + bucket);
                    cmd.Parameters.AddWithValue("?4", "notes-" + category + "-" + bucket);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO bench(id, category, amount, name, payload) VALUES (?1, ?2, ?3, ?4, ?5)";
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i & 31);
                cmd.Parameters.AddWithValue("?3", (i * 37) % 1000);
                cmd.Parameters.AddWithValue("?4", "name-" + i);
                cmd.Parameters.AddWithValue("?5", "payload-" + (i % 128));
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO nullable_data(id, category, note, value) VALUES (?1, ?2, ?3, ?4)";
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i % 11 == 0 ? DBNull.Value : i & 31);
                cmd.Parameters.AddWithValue("?3", i % 5 == 0 ? DBNull.Value : "note-" + (i % 64));
                cmd.Parameters.AddWithValue("?4", i % 7 == 0 ? DBNull.Value : (i * 13) % 1000);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO json_docs(id, doc) VALUES (?1, ?2)";
            for (int i = 1; i <= rows; i++)
            {
                string doc = "{\"id\":" + i +
                    ",\"category\":" + (i & 31) +
                    ",\"tags\":[\"tag" + (i % 5) + "\",\"tag" + ((i + 1) % 5) +
                    "\"],\"nested\":{\"score\":" + ((i * 37) % 1000) + "}}";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", doc);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO docs_fts(rowid, title, body) VALUES (?1, ?2, ?3)";
            for (int i = 1; i <= rows; i++)
            {
                string token = i % 3 == 0 ? "alpha beta" : i % 3 == 1 ? "alpha gamma" : "delta beta";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", "doc-" + i);
                cmd.Parameters.AddWithValue("?3", token + " payload " + (i % 128));
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO points_idx(id, minX, maxX, minY, maxY) VALUES (?1, ?2, ?3, ?4, ?5)";
            for (int i = 1; i <= rows; i++)
            {
                double x = (i * 17) % 1000;
                double y = (i * 29) % 1000;
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", x);
                cmd.Parameters.AddWithValue("?3", x + 0.5);
                cmd.Parameters.AddWithValue("?4", y);
                cmd.Parameters.AddWithValue("?5", y + 0.5);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO write_update(id, amount) VALUES (?1, ?2)";
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO write_delete(id, amount) VALUES (?1, ?2)";
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO parent_target(id) VALUES (?1)";
            for (int i = 1; i <= 32; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO write_secondary_update(id, category, amount) VALUES (?1, ?2, ?3)";
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i % 257);
                cmd.Parameters.AddWithValue("?3", i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO write_secondary_delete(id, category, amount) VALUES (?1, ?2, ?3)";
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i % 257);
                cmd.Parameters.AddWithValue("?3", i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO large_records(id, payload) VALUES (?1, ?2)";
            for (int i = 1; i <= 16; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", LargePayload(20_000, i));
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO churn_target(id, payload) VALUES (?1, ?2)";
            for (int i = 1; i <= 64; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", LargePayload(1_200, i));
                cmd.ExecuteNonQuery();
            }
        }
        Exec(conn, "COMMIT");
        Exec(conn, "ANALYZE");
    }

    private static void RunSatsaviBenchmark(SatsaviConnection conn, BenchmarkCase benchmark, BenchmarkOptions options, int run, CountingVfsMetrics? vfsMetrics)
    {
        if (benchmark.SchemaOpen)
        {
            RunSatsaviSchemaOpenBenchmark(benchmark, options, run, vfsMetrics);
            return;
        }

        if (benchmark.WalRecoveryOpen)
        {
            RunSatsaviWalRecoveryOpenBenchmark(benchmark, options, run, vfsMetrics);
            return;
        }

        if (benchmark.SetupSql != null)
        {
            Exec(conn, benchmark.SetupSql);
            Exec(conn, "ANALYZE");
        }

        if (benchmark.ParameterizedWrite)
        {
            ResetMutableBenchmark(conn, benchmark, options.Rows);
            s_writeSequence = 0;
        }

        PCache? pageCache = null;
        int effectiveWarmupIterations = 0;
        double effectiveWarmupMilliseconds = 0;
        if (benchmark.PageCacheHit || benchmark.PageCacheMiss)
        {
            pageCache = new PCache();
            pageCache.Open(4096, 0, purgeable: true, xStress: null);
            pageCache.SetCacheSize(Math.Max(16, options.Rows + 16));
            var page = pageCache.Fetch(1, create: true);
            if (page != null)
                pageCache.Release(page);
        }

        if (benchmark.WalBatchedCommit || benchmark.WalCheckpoint || benchmark.TransactionLifecycle)
        {
            for (int i = 0; i < options.WarmupIterations; i++)
            {
                if (benchmark.WalBatchedCommit)
                    ExecuteWalBatchedCommit(conn, options);
                else if (benchmark.TransactionLifecycle)
                    ExecuteTransactionLifecycle(conn, benchmark);
                else
                    ExecuteWalCheckpoint(conn, options);
            }
        }
        else if (benchmark.ParserPrepare || benchmark.RecordDecodeSmall || benchmark.RecordDecodeLarge || benchmark.PrepareOnly)
        {
            var warmupStopwatch = Stopwatch.StartNew();
            int warmed = 0;
            while (warmed < options.WarmupIterations ||
                   (benchmark.PrepareOnly && ShouldExtendWarmup(benchmark, options, warmupStopwatch)))
            {
                _ = benchmark.PrepareOnly
                    ? ExecutePrepareOnly(conn, benchmark)
                    : ExecuteIsolatedBenchmark(benchmark);
                warmed++;
            }
            effectiveWarmupIterations = warmed;
            effectiveWarmupMilliseconds = warmupStopwatch.Elapsed.TotalMilliseconds;
        }
        else if (!benchmark.ParameterizedWrite && pageCache == null &&
                 !benchmark.PreparedPointLookup && !benchmark.PreparedStatement)
        {
            int warmed = 0;
            var warmupStopwatch = Stopwatch.StartNew();
            while (warmed < options.WarmupIterations ||
                   ShouldExtendWarmup(benchmark, options, warmupStopwatch))
            {
                Execute(conn, benchmark, warmed);
                warmed++;
            }
            effectiveWarmupIterations = warmed;
            effectiveWarmupMilliseconds = warmupStopwatch.Elapsed.TotalMilliseconds;
        }

        SatsaviCommand? preparedCommand = null;
        SatsaviParameter? preparedParameter = null;
        if (benchmark.PreparedPointLookup || benchmark.PreparedStatement)
        {
            preparedCommand = conn.CreateCommand();
            preparedCommand.CommandText = benchmark.Sql;
            preparedCommand.Prepare();
            if (benchmark.PreparedPointLookup)
                preparedParameter = preparedCommand.Parameters.AddWithValue("?1", 1);
        }

        if (preparedCommand != null && benchmark.ParameterizedWrite)
        {
            int minimumWarmupIterations = Math.Max(options.WarmupIterations, 32);
            int minimumWarmupMilliseconds = IsQualifiedWriteBenchmark(benchmark)
                ? options.MinimumWarmupMilliseconds
                : 0;
            int warmupCycleLength = GetMeaningfulWriteIterationLimit(
                benchmark, options.Rows);
            int warmed = 0;
            int warmedInCycle = 0;
            var warmupStopwatch = Stopwatch.StartNew();
            while (warmed < minimumWarmupIterations ||
                   warmupStopwatch.Elapsed.TotalMilliseconds <
                   minimumWarmupMilliseconds)
            {
                if (warmedInCycle >= warmupCycleLength)
                {
                    ResetMutableBenchmark(conn, benchmark, options.Rows);
                    s_writeSequence = 0;
                    warmedInCycle = 0;
                }
                _ = ExecutePreparedNonQueryOnce(preparedCommand, benchmark, options);
                warmed++;
                warmedInCycle++;
            }
            effectiveWarmupIterations = warmed;
            effectiveWarmupMilliseconds = warmupStopwatch.Elapsed.TotalMilliseconds;
            ResetMutableBenchmark(conn, benchmark, options.Rows);
            s_writeSequence = 0;
        }
        else if (preparedCommand != null && !benchmark.NonQuery)
        {
            int warmed = 0;
            var warmupStopwatch = Stopwatch.StartNew();
            while (warmed < options.WarmupIterations ||
                   ShouldExtendWarmup(benchmark, options, warmupStopwatch))
            {
                _ = ExecutePreparedReadOnce(preparedCommand, preparedParameter, benchmark, warmed);
                warmed++;
            }
            effectiveWarmupIterations = warmed;
            effectiveWarmupMilliseconds = warmupStopwatch.Elapsed.TotalMilliseconds;
        }

        var validation = ValidateSatsaviBenchmark(
            conn, pageCache, preparedCommand, preparedParameter, benchmark, options);
        int measuredIterations = DetermineMeasuredIterations(
            benchmark, options, effectiveWarmupIterations, effectiveWarmupMilliseconds);
        var iterationMs = new double[measuredIterations];
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var vfsBefore = vfsMetrics?.Snapshot() ?? default;
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        long totalRows = 0;

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < measuredIterations; i++)
        {
            long iterationStarted = Stopwatch.GetTimestamp();
            totalRows += ExecuteSatsaviBenchmarkIteration(
                conn, pageCache, preparedCommand, preparedParameter, benchmark, options, i);
            iterationMs[i] = Stopwatch.GetElapsedTime(iterationStarted).TotalMilliseconds;
        }
        sw.Stop();

        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        var vfsDelta = vfsMetrics is null ? default : vfsMetrics.Snapshot() - vfsBefore;
        preparedCommand?.Dispose();
        pageCache?.Close();
        double totalMs = sw.Elapsed.TotalMilliseconds;
        double rowsPerSec = totalRows == 0 || totalMs <= 0 ? 0 : totalRows / sw.Elapsed.TotalSeconds;
        Array.Sort(iterationMs);
        double p95Ms = Percentile(iterationMs, 0.95);
        double p99Ms = Percentile(iterationMs, 0.99);
        Console.WriteLine(
            $"satsavi,{benchmark.Category},{benchmark.Name},{run},{measuredIterations},{totalRows},{totalMs:F6},{totalMs / measuredIterations:F6},{p95Ms:F6},{p99Ms:F6},{rowsPerSec:F0},{allocated},{GC.CollectionCount(0) - gen0Before},{GC.CollectionCount(1) - gen1Before},{GC.CollectionCount(2) - gen2Before},{vfsDelta.ReadCalls},{vfsDelta.WriteCalls},{vfsDelta.SyncCalls},{vfsDelta.FullSyncCalls},{vfsDelta.BytesRead},{vfsDelta.BytesWritten},{vfsDelta.MaxObservedFileSize},{validation.Rows},{validation.Checksum}");
    }

    private static void RunSatsaviConcurrentWriteBenchmark(string dataSource,
        BenchmarkCase benchmark, BenchmarkOptions options, int run, int writerCount,
        CountingVfsMetrics? vfsMetrics)
    {
        string concurrentDataSource = Path.Combine(
            Path.GetDirectoryName(dataSource)!,
            $"satsavi-concurrent-{writerCount}-{run}.satsavi");
        var benchmarkVfsMetrics = vfsMetrics is null ? null : new CountingVfsMetrics();
        if (benchmarkVfsMetrics != null)
            s_vfsMetricsByDatabase[NormalizeDatabasePath(concurrentDataSource)] = benchmarkVfsMetrics;
        using (var setup = new SatsaviConnection(concurrentDataSource))
        {
            setup.Open();
            Exec(setup, "PRAGMA journal_mode=WAL");
            Exec(setup, $"PRAGMA synchronous={options.SynchronousMode}");
            Exec(setup, "PRAGMA wal_autocheckpoint=0");
            Exec(setup, "CREATE TABLE concurrent_target(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");
        }
        CreateSatsaviConcurrentWorkers(concurrentDataSource, options, writerCount,
            out var connections, out var commands);
        try
        {
        if (options.WarmupIterations > 0)
            ExecuteSatsaviConcurrentWrites(commands, options.WarmupIterations, null);

        SatsaviStorageMetrics storageBefore = connections[0].GetStorageMetrics();
        var latencies = new double[writerCount * options.Iterations];
        using var start = new ManualResetEventSlim();
        using var ready = new CountdownEvent(writerCount);
        Task<long>[] tasks = CreateSatsaviConcurrentWriteTasks(
            commands, options.Iterations, latencies, start, ready);
        ready.Wait();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var vfsBefore = benchmarkVfsMetrics?.Snapshot() ?? default;
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        var sw = Stopwatch.StartNew();
        start.Set();
        Task.WaitAll(tasks);
        sw.Stop();
        long totalRows = tasks.Sum(static task => task.Result);

        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        var vfsDelta = benchmarkVfsMetrics is null
            ? default
            : benchmarkVfsMetrics.Snapshot() - vfsBefore;
        Array.Sort(latencies);
        double totalMs = sw.Elapsed.TotalMilliseconds;
        var validation = ValidateSatsaviConcurrentWrites(concurrentDataSource,
            writerCount * ((long)options.WarmupIterations + options.Iterations));
        Console.WriteLine(
            $"satsavi,{benchmark.Category},{benchmark.Name}_w{writerCount},{run},{latencies.Length},{totalRows},{totalMs:F6},{totalMs / latencies.Length:F6},{Percentile(latencies, 0.95):F6},{Percentile(latencies, 0.99):F6},{totalRows / sw.Elapsed.TotalSeconds:F0},{allocated},{GC.CollectionCount(0) - gen0Before},{GC.CollectionCount(1) - gen1Before},{GC.CollectionCount(2) - gen2Before},{vfsDelta.ReadCalls},{vfsDelta.WriteCalls},{vfsDelta.SyncCalls},{vfsDelta.FullSyncCalls},{vfsDelta.BytesRead},{vfsDelta.BytesWritten},{vfsDelta.MaxObservedFileSize},{validation.Rows},{validation.Checksum}");
        SatsaviStorageMetrics storageAfter = connections[0].GetStorageMetrics();
        long submissions = storageAfter.GroupCommitSubmissions - storageBefore.GroupCommitSubmissions;
        long batches = storageAfter.GroupCommitBatches - storageBefore.GroupCommitBatches;
        double averageBatchSize = batches == 0 ? 0 : (double)submissions / batches;
        Console.WriteLine(
            $"writer_metrics,{writerCount},{run},submissions={submissions},batches={batches},average_batch={averageBatchSize:F2},max_batch={storageAfter.GroupCommitMaxBatchSize},queue_wait_ms={storageAfter.WriterQueueWaitMilliseconds - storageBefore.WriterQueueWaitMilliseconds},barrier_ms={storageAfter.GroupCommitBarrierMilliseconds - storageBefore.GroupCommitBarrierMilliseconds},collection_wait_ms={storageAfter.GroupCommitCollectionWaitMilliseconds - storageBefore.GroupCommitCollectionWaitMilliseconds},peak_waiters={storageAfter.PeakWaitingWriters}");
        }
        finally
        {
            foreach (var command in commands) command.Dispose();
            foreach (var connection in connections) connection.Dispose();
            if (benchmarkVfsMetrics != null)
                s_vfsMetricsByDatabase.TryRemove(
                    NormalizeDatabasePath(concurrentDataSource), out _);
        }
    }

    private static (long Rows, long Checksum) ValidateSatsaviConcurrentWrites(
        string dataSource, long expectedRows)
    {
        using var connection = new SatsaviConnection(dataSource);
        connection.Open();
        long rows;
        long checksum;
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT count(*), total(writer), total(sequence) FROM concurrent_target";
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                throw new InvalidOperationException("concurrent_autocommit validation returned no row.");
            rows = reader.GetInt64(0);
            checksum = (long)reader.GetDouble(1) * 1_000_003L + (long)reader.GetDouble(2);
        }
        if (rows != expectedRows)
            throw new InvalidOperationException(
                $"concurrent_autocommit stored {rows} rows; expected {expectedRows}.");
        using var integrityCheck = connection.CreateCommand();
        integrityCheck.CommandText = "PRAGMA integrity_check";
        string? integrity = Convert.ToString(integrityCheck.ExecuteScalar(),
            System.Globalization.CultureInfo.InvariantCulture);
        if (integrity != "ok")
            throw new InvalidOperationException(
                $"concurrent_autocommit integrity_check failed: {integrity}");
        return (rows, checksum);
    }

    private static string NormalizeDatabasePath(string? path)
        => path == ":memory:" || string.IsNullOrEmpty(path)
            ? path ?? string.Empty
            : Path.GetFullPath(path);

    private static void CreateSatsaviConcurrentWorkers(string dataSource,
        BenchmarkOptions options, int writerCount, out SatsaviConnection[] connections,
        out SatsaviCommand[] commands)
    {
        connections = new SatsaviConnection[writerCount];
        commands = new SatsaviCommand[writerCount];
        for (int writerId = 0; writerId < writerCount; writerId++)
        {
            var connection = connections[writerId] = new SatsaviConnection(dataSource)
            {
                BusyTimeout = 10_000,
                GroupCommitDelayMilliseconds = options.GroupCommitDelayMilliseconds,
                GroupCommitMaxBatchSize = options.GroupCommitMaxBatchSize,
            };
            connection.Open();
            Exec(connection, "PRAGMA journal_mode=WAL");
            Exec(connection, $"PRAGMA synchronous={options.SynchronousMode}");
            var command = commands[writerId] = connection.CreateCommand();
            command.CommandText = "INSERT INTO concurrent_target(id, writer, sequence) VALUES (?1, ?2, ?3)";
            command.Parameters.AddWithValue("?1", 0L);
            command.Parameters.AddWithValue("?2", writerId);
            command.Parameters.AddWithValue("?3", 0);
            command.Prepare();
        }
    }

    private static long ExecuteSatsaviConcurrentWrites(SatsaviCommand[] commands,
        int writesPerWriter, double[]? latencies)
    {
        using var start = new ManualResetEventSlim();
        using var ready = new CountdownEvent(commands.Length);
        Task<long>[] tasks = CreateSatsaviConcurrentWriteTasks(
            commands, writesPerWriter, latencies, start, ready);
        ready.Wait();
        start.Set();
        Task.WaitAll(tasks);
        return tasks.Sum(static task => task.Result);
    }

    private static Task<long>[] CreateSatsaviConcurrentWriteTasks(
        SatsaviCommand[] commands,
        int writesPerWriter,
        double[]? latencies,
        ManualResetEventSlim start,
        CountdownEvent ready)
        => Enumerable.Range(0, commands.Length).Select(writerId => Task.Factory.StartNew(() =>
            {
                var command = commands[writerId];
                ready.Signal();
                start.Wait();
                long changes = 0;
                for (int sequence = 0; sequence < writesPerWriter; sequence++)
                {
                    long id = 10_000_000 + Interlocked.Increment(ref s_writeSequence);
                    command.Parameters[0].Value = id;
                    command.Parameters[1].Value = writerId;
                    command.Parameters[2].Value = sequence;
                    long started = Stopwatch.GetTimestamp();
                    changes += command.ExecuteNonQuery();
                    if (latencies != null)
                        latencies[writerId * writesPerWriter + sequence] =
                            Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
                return changes;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

    private static void RunSatsaviSchemaOpenBenchmark(BenchmarkCase benchmark, BenchmarkOptions options, int run, CountingVfsMetrics? vfsMetrics)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "satsavidb-schema-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "schema.sdb");

        try
        {
            CreateSchemaOpenDatabase(dbPath, benchmark, options);

            for (int i = 0; i < options.WarmupIterations; i++)
                _ = ExecuteSchemaOpen(dbPath, benchmark);

            var iterationMs = new double[options.Iterations];
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var vfsBefore = vfsMetrics?.Snapshot() ?? default;
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            int gen0Before = GC.CollectionCount(0);
            int gen1Before = GC.CollectionCount(1);
            int gen2Before = GC.CollectionCount(2);
            long totalRows = 0;

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < options.Iterations; i++)
            {
                long iterationStarted = Stopwatch.GetTimestamp();
                totalRows += ExecuteSchemaOpen(dbPath, benchmark);
                iterationMs[i] = Stopwatch.GetElapsedTime(iterationStarted).TotalMilliseconds;
            }
            sw.Stop();

            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            var vfsDelta = vfsMetrics is null ? default : vfsMetrics.Snapshot() - vfsBefore;
            double totalMs = sw.Elapsed.TotalMilliseconds;
            double rowsPerSec = totalRows == 0 || totalMs <= 0 ? 0 : totalRows / sw.Elapsed.TotalSeconds;
            Array.Sort(iterationMs);
            double p95Ms = Percentile(iterationMs, 0.95);
            double p99Ms = Percentile(iterationMs, 0.99);
            Console.WriteLine(
                $"satsavi,{benchmark.Category},{benchmark.Name},{run},{options.Iterations},{totalRows},{totalMs:F6},{totalMs / options.Iterations:F6},{p95Ms:F6},{p99Ms:F6},{rowsPerSec:F0},{allocated},{GC.CollectionCount(0) - gen0Before},{GC.CollectionCount(1) - gen1Before},{GC.CollectionCount(2) - gen2Before},{vfsDelta.ReadCalls},{vfsDelta.WriteCalls},{vfsDelta.SyncCalls},{vfsDelta.FullSyncCalls},{vfsDelta.BytesRead},{vfsDelta.BytesWritten},{vfsDelta.MaxObservedFileSize},-1,0");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch { }
        }
    }

    private static void CreateSchemaOpenDatabase(string dbPath, BenchmarkCase benchmark, BenchmarkOptions options)
    {
        using var conn = new SatsaviConnection(dbPath);
        conn.Open();
        if (options.JournalMode == "wal")
            Exec(conn, "PRAGMA journal_mode=WAL");

        if (benchmark.Name == "schema_index_open")
        {
            int tableCount = Math.Max(1, Math.Min(options.Rows, 128));
            int rowsPerTable = Math.Max(1, options.Rows / tableCount);
            for (int i = 0; i < tableCount; i++)
            {
                Exec(conn, $"CREATE TABLE schema_idx_t_{i}(id INTEGER PRIMARY KEY, value INTEGER, name TEXT)");
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"INSERT INTO schema_idx_t_{i}(id, value, name) VALUES (?1, ?2, ?3)";
                for (int r = 1; r <= rowsPerTable; r++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("?1", r);
                    cmd.Parameters.AddWithValue("?2", r % 32);
                    cmd.Parameters.AddWithValue("?3", "name-" + r);
                    cmd.ExecuteNonQuery();
                }
                Exec(conn, $"CREATE INDEX idx_schema_idx_t_{i}_value ON schema_idx_t_{i}(value)");
            }
        }
        else
        {
            for (int i = 0; i < options.Rows; i++)
                Exec(conn, $"CREATE TABLE schema_t_{i}(id INTEGER PRIMARY KEY, value TEXT)");
        }
    }

    private static long ExecuteSchemaOpen(string dbPath, BenchmarkCase benchmark)
    {
        using var conn = new SatsaviConnection(dbPath);
        conn.Open();

        long count = 0;
        if (benchmark.Name == "schema_index_open")
        {
            foreach (var index in conn.Schema.AllIndexes())
            {
                if (index.Name.StartsWith("idx_schema_idx_t_", StringComparison.Ordinal))
                    count++;
            }
        }
        else
        {
            foreach (var table in conn.Schema.AllTables())
            {
                if (table.Name.StartsWith("schema_t_", StringComparison.Ordinal))
                    count++;
            }
        }

        return count;
    }

    private static void RunSatsaviWalRecoveryOpenBenchmark(BenchmarkCase benchmark, BenchmarkOptions options, int run, CountingVfsMetrics? vfsMetrics)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "satsavidb-recovery-bench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            for (int i = 0; i < options.WarmupIterations; i++)
            {
                var warmupPath = Path.Combine(tempDir, $"warmup-{i}.sdb");
                CreateWalRecoveryOpenDatabase(warmupPath, options);
                _ = ExecuteWalRecoveryOpen(warmupPath);
            }

            var dbPaths = new string[options.Iterations];
            for (int i = 0; i < dbPaths.Length; i++)
            {
                dbPaths[i] = Path.Combine(tempDir, $"recovery-{i}.sdb");
                CreateWalRecoveryOpenDatabase(dbPaths[i], options);
            }

            var iterationMs = new double[options.Iterations];
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var vfsBefore = vfsMetrics?.Snapshot() ?? default;
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            int gen0Before = GC.CollectionCount(0);
            int gen1Before = GC.CollectionCount(1);
            int gen2Before = GC.CollectionCount(2);
            long totalRows = 0;

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < dbPaths.Length; i++)
            {
                long iterationStarted = Stopwatch.GetTimestamp();
                totalRows += ExecuteWalRecoveryOpen(dbPaths[i]);
                iterationMs[i] = Stopwatch.GetElapsedTime(iterationStarted).TotalMilliseconds;
            }
            sw.Stop();

            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            var vfsDelta = vfsMetrics is null ? default : vfsMetrics.Snapshot() - vfsBefore;
            double totalMs = sw.Elapsed.TotalMilliseconds;
            double rowsPerSec = totalRows == 0 || totalMs <= 0 ? 0 : totalRows / sw.Elapsed.TotalSeconds;
            Array.Sort(iterationMs);
            double p95Ms = Percentile(iterationMs, 0.95);
            double p99Ms = Percentile(iterationMs, 0.99);
            Console.WriteLine(
                $"satsavi,{benchmark.Category},{benchmark.Name},{run},{options.Iterations},{totalRows},{totalMs:F6},{totalMs / options.Iterations:F6},{p95Ms:F6},{p99Ms:F6},{rowsPerSec:F0},{allocated},{GC.CollectionCount(0) - gen0Before},{GC.CollectionCount(1) - gen1Before},{GC.CollectionCount(2) - gen2Before},{vfsDelta.ReadCalls},{vfsDelta.WriteCalls},{vfsDelta.SyncCalls},{vfsDelta.FullSyncCalls},{vfsDelta.BytesRead},{vfsDelta.BytesWritten},{vfsDelta.MaxObservedFileSize},-1,0");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch { }
        }
    }

    private static void CreateWalRecoveryOpenDatabase(string dbPath, BenchmarkOptions options)
    {
        using var conn = new SatsaviConnection(dbPath);
        conn.Open();
        Exec(conn, "PRAGMA journal_mode=WAL");
        Exec(conn, "CREATE TABLE recovery_target(id INTEGER PRIMARY KEY, amount INTEGER, name TEXT)");
        Exec(conn, "BEGIN");
        using var insert = conn.CreateCommand();
        insert.CommandText = "INSERT INTO recovery_target(id, amount, name) VALUES (?1, ?2, ?3)";
        insert.Prepare();
        for (int i = 1; i <= options.Rows; i++)
        {
            insert.Parameters.Clear();
            insert.Parameters.AddWithValue("?1", i);
            insert.Parameters.AddWithValue("?2", i * 3);
            insert.Parameters.AddWithValue("?3", "recovery-" + i);
            insert.ExecuteNonQuery();
        }
        Exec(conn, "COMMIT");
    }

    private static long ExecuteWalRecoveryOpen(string dbPath)
    {
        using var conn = new SatsaviConnection(dbPath);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, amount, name FROM recovery_target";
        using var reader = cmd.ExecuteReader();
        return ConsumeRows(reader);
    }

    private static void RunSqliteBenchmark(SqliteConnection conn, BenchmarkCase benchmark, BenchmarkOptions options, int run)
    {
        int effectiveWarmupIterations = 0;
        double effectiveWarmupMilliseconds = 0;
        if (benchmark.SetupSql != null)
        {
            Exec(conn, benchmark.SetupSql);
            Exec(conn, "ANALYZE");
        }

        if (benchmark.ParameterizedWrite)
        {
            ResetMutableBenchmark(conn, benchmark, options.Rows);
            s_writeSequence = 0;
        }

        if (!benchmark.ParameterizedWrite &&
            !benchmark.PreparedPointLookup && !benchmark.PreparedStatement)
        {
            int warmed = 0;
            var warmupStopwatch = Stopwatch.StartNew();
            while (warmed < options.WarmupIterations ||
                   ShouldExtendWarmup(benchmark, options, warmupStopwatch))
            {
                _ = benchmark.PrepareOnly
                    ? ExecutePrepareOnly(conn, benchmark)
                    : Execute(conn, benchmark, warmed);
                warmed++;
            }
            effectiveWarmupIterations = warmed;
            effectiveWarmupMilliseconds = warmupStopwatch.Elapsed.TotalMilliseconds;
        }

        SqliteCommand? preparedCommand = null;
        SqliteParameter? preparedParameter = null;
        if (benchmark.PreparedPointLookup || benchmark.PreparedStatement)
        {
            preparedCommand = conn.CreateCommand();
            preparedCommand.CommandText = benchmark.Sql;
            if (benchmark.PreparedPointLookup)
                preparedParameter = preparedCommand.Parameters.AddWithValue("?1", 1);
            preparedCommand.Prepare();
        }

        if (preparedCommand != null && benchmark.ParameterizedWrite)
        {
            int minimumWarmupIterations = Math.Max(options.WarmupIterations, 32);
            int minimumWarmupMilliseconds = IsQualifiedWriteBenchmark(benchmark)
                ? options.MinimumWarmupMilliseconds
                : 0;
            int warmupCycleLength = GetMeaningfulWriteIterationLimit(
                benchmark, options.Rows);
            int warmed = 0;
            int warmedInCycle = 0;
            var warmupStopwatch = Stopwatch.StartNew();
            while (warmed < minimumWarmupIterations ||
                   warmupStopwatch.Elapsed.TotalMilliseconds <
                   minimumWarmupMilliseconds)
            {
                if (warmedInCycle >= warmupCycleLength)
                {
                    ResetMutableBenchmark(conn, benchmark, options.Rows);
                    s_writeSequence = 0;
                    warmedInCycle = 0;
                }
                _ = ExecutePreparedNonQueryOnce(preparedCommand, benchmark, options);
                warmed++;
                warmedInCycle++;
            }
            effectiveWarmupIterations = warmed;
            effectiveWarmupMilliseconds = warmupStopwatch.Elapsed.TotalMilliseconds;
            ResetMutableBenchmark(conn, benchmark, options.Rows);
            s_writeSequence = 0;
        }
        else if (preparedCommand != null && !benchmark.NonQuery)
        {
            int warmed = 0;
            var warmupStopwatch = Stopwatch.StartNew();
            while (warmed < options.WarmupIterations ||
                   ShouldExtendWarmup(benchmark, options, warmupStopwatch))
            {
                _ = ExecutePreparedReadOnce(preparedCommand, preparedParameter, benchmark, warmed);
                warmed++;
            }
            effectiveWarmupIterations = warmed;
            effectiveWarmupMilliseconds = warmupStopwatch.Elapsed.TotalMilliseconds;
        }

        var validation = ValidateSqliteBenchmark(
            conn, preparedCommand, preparedParameter, benchmark, options);
        int measuredIterations = DetermineMeasuredIterations(
            benchmark, options, effectiveWarmupIterations, effectiveWarmupMilliseconds);
        var iterationMs = new double[measuredIterations];
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        long totalRows = 0;

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < measuredIterations; i++)
        {
            long iterationStarted = Stopwatch.GetTimestamp();
            totalRows += ExecuteSqliteBenchmarkIteration(
                conn, preparedCommand, preparedParameter, benchmark, options, i);
            iterationMs[i] = Stopwatch.GetElapsedTime(iterationStarted).TotalMilliseconds;
        }
        sw.Stop();

        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        preparedCommand?.Dispose();
        double totalMs = sw.Elapsed.TotalMilliseconds;
        double rowsPerSec = totalRows == 0 || totalMs <= 0 ? 0 : totalRows / sw.Elapsed.TotalSeconds;
        Array.Sort(iterationMs);
        double p95Ms = Percentile(iterationMs, 0.95);
        double p99Ms = Percentile(iterationMs, 0.99);
        Console.WriteLine(
            $"sqlite,{benchmark.Category},{benchmark.Name},{run},{measuredIterations},{totalRows},{totalMs:F6},{totalMs / measuredIterations:F6},{p95Ms:F6},{p99Ms:F6},{rowsPerSec:F0},{allocated},{GC.CollectionCount(0) - gen0Before},{GC.CollectionCount(1) - gen1Before},{GC.CollectionCount(2) - gen2Before},0,0,0,0,0,0,0,{validation.Rows},{validation.Checksum}");
    }

    private static void RunSqliteConcurrentWriteBenchmark(string connectionString,
        BenchmarkCase benchmark, BenchmarkOptions options, int run, int writerCount)
    {
        var original = new SqliteConnectionStringBuilder(connectionString);
        string concurrentPath = Path.Combine(Path.GetDirectoryName(original.DataSource)!,
            $"sqlite-concurrent-{writerCount}-{run}.db");
        var concurrentBuilder = new SqliteConnectionStringBuilder(connectionString)
        {
            DataSource = concurrentPath,
            Pooling = false,
        };
        string concurrentConnectionString = concurrentBuilder.ToString();
        using (var setup = new SqliteConnection(concurrentConnectionString))
        {
            setup.Open();
            Exec(setup, "PRAGMA journal_mode=WAL");
            Exec(setup, $"PRAGMA synchronous={options.SynchronousMode}");
            Exec(setup, "PRAGMA wal_autocheckpoint=0");
            Exec(setup, "CREATE TABLE concurrent_target(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");
        }
        CreateSqliteConcurrentWorkers(concurrentConnectionString, options, writerCount,
            out var connections, out var commands);
        try
        {
        if (options.WarmupIterations > 0)
            ExecuteSqliteConcurrentWrites(commands, options.WarmupIterations, null);

        var latencies = new double[writerCount * options.Iterations];
        using var start = new ManualResetEventSlim();
        using var ready = new CountdownEvent(writerCount);
        Task<long>[] tasks = CreateSqliteConcurrentWriteTasks(
            commands, options.Iterations, latencies, start, ready);
        ready.Wait();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        var sw = Stopwatch.StartNew();
        start.Set();
        Task.WaitAll(tasks);
        sw.Stop();
        long totalRows = tasks.Sum(static task => task.Result);

        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        Array.Sort(latencies);
        double totalMs = sw.Elapsed.TotalMilliseconds;
        Console.WriteLine(
            $"sqlite,{benchmark.Category},{benchmark.Name}_w{writerCount},{run},{latencies.Length},{totalRows},{totalMs:F6},{totalMs / latencies.Length:F6},{Percentile(latencies, 0.95):F6},{Percentile(latencies, 0.99):F6},{totalRows / sw.Elapsed.TotalSeconds:F0},{allocated},{GC.CollectionCount(0) - gen0Before},{GC.CollectionCount(1) - gen1Before},{GC.CollectionCount(2) - gen2Before},0,0,0,0,0,0,0,-1,0");
        }
        finally
        {
            foreach (var command in commands) command.Dispose();
            foreach (var connection in connections) connection.Dispose();
        }
    }

    private static void CreateSqliteConcurrentWorkers(string connectionString,
        BenchmarkOptions options, int writerCount, out SqliteConnection[] connections,
        out SqliteCommand[] commands)
    {
        connections = new SqliteConnection[writerCount];
        commands = new SqliteCommand[writerCount];
        for (int writerId = 0; writerId < writerCount; writerId++)
        {
            var connection = connections[writerId] = new SqliteConnection(connectionString);
            connection.Open();
            Exec(connection, "PRAGMA busy_timeout=10000");
            Exec(connection, "PRAGMA journal_mode=WAL");
            Exec(connection, $"PRAGMA synchronous={options.SynchronousMode}");
            var command = commands[writerId] = connection.CreateCommand();
            command.CommandText = "INSERT INTO concurrent_target(id, writer, sequence) VALUES (?1, ?2, ?3)";
            command.Parameters.AddWithValue("?1", 0L);
            command.Parameters.AddWithValue("?2", writerId);
            command.Parameters.AddWithValue("?3", 0);
            command.Prepare();
        }
    }

    private static long ExecuteSqliteConcurrentWrites(SqliteCommand[] commands,
        int writesPerWriter, double[]? latencies)
    {
        using var start = new ManualResetEventSlim();
        using var ready = new CountdownEvent(commands.Length);
        Task<long>[] tasks = CreateSqliteConcurrentWriteTasks(
            commands, writesPerWriter, latencies, start, ready);
        ready.Wait();
        start.Set();
        Task.WaitAll(tasks);
        return tasks.Sum(static task => task.Result);
    }

    private static Task<long>[] CreateSqliteConcurrentWriteTasks(
        SqliteCommand[] commands,
        int writesPerWriter,
        double[]? latencies,
        ManualResetEventSlim start,
        CountdownEvent ready)
        => Enumerable.Range(0, commands.Length).Select(writerId => Task.Factory.StartNew(() =>
            {
                var command = commands[writerId];
                ready.Signal();
                start.Wait();
                long changes = 0;
                for (int sequence = 0; sequence < writesPerWriter; sequence++)
                {
                    long id = 20_000_000 + Interlocked.Increment(ref s_writeSequence);
                    command.Parameters[0].Value = id;
                    command.Parameters[1].Value = writerId;
                    command.Parameters[2].Value = sequence;
                    long started = Stopwatch.GetTimestamp();
                    changes += command.ExecuteNonQuery();
                    if (latencies != null)
                        latencies[writerId * writesPerWriter + sequence] =
                            Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
                return changes;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

    private static double Percentile(double[] sortedValues, double percentile)
    {
        if (sortedValues.Length == 0)
            return 0;

        int index = (int)Math.Ceiling(percentile * sortedValues.Length) - 1;
        index = Math.Clamp(index, 0, sortedValues.Length - 1);
        return sortedValues[index];
    }

    private static int DetermineMeasuredIterations(
        BenchmarkCase benchmark,
        BenchmarkOptions options,
        int warmupIterations,
        double warmupMilliseconds)
    {
        if (IsQualifiedWriteBenchmark(benchmark))
        {
            return Math.Min(
                Math.Max(options.Iterations, QualifiedWriteMinimumIterations),
                GetMeaningfulWriteIterationLimit(benchmark, options.Rows));
        }

        if (!UsesDurationFloor(benchmark) || options.MinimumSampleMilliseconds <= 0 ||
            warmupIterations <= 0 || warmupMilliseconds <= 0)
            return options.Iterations;

        double projected = Math.Ceiling(
            options.MinimumSampleMilliseconds * warmupIterations / warmupMilliseconds);
        int measuredIterations = Math.Clamp(
            Math.Max(options.Iterations, (int)Math.Min(projected, 2_000_000)),
            1,
            2_000_000);
        return Math.Min(measuredIterations,
            GetMeaningfulWriteIterationLimit(benchmark, options.Rows));
    }

    private static (long Rows, long Checksum) ValidateSatsaviBenchmark(
        SatsaviConnection connection,
        PCache? pageCache,
        SatsaviCommand? preparedCommand,
        SatsaviParameter? preparedParameter,
        BenchmarkCase benchmark,
        BenchmarkOptions options)
    {
        if (benchmark.WalBatchedCommit || benchmark.WalCheckpoint ||
            benchmark.TransactionLifecycle)
            return (-1, 0);

        bool previousOrderSensitivity = s_orderSensitiveChecksum;
        s_orderSensitiveChecksum = HasTopLevelOrderBy(benchmark.Sql);
        long rows;
        long checksum;
        try
        {
            s_lastResultChecksum = 0;
            rows = ExecuteSatsaviBenchmarkIteration(
                connection, pageCache, preparedCommand, preparedParameter,
                benchmark, options, 0);
            checksum = s_lastResultChecksum;
        }
        finally
        {
            s_orderSensitiveChecksum = previousOrderSensitivity;
        }
        if (benchmark.ParameterizedWrite)
        {
            ResetMutableBenchmark(connection, benchmark, options.Rows);
            s_writeSequence = 0;
        }
        return (rows, checksum);
    }

    private static (long Rows, long Checksum) ValidateSqliteBenchmark(
        SqliteConnection connection,
        SqliteCommand? preparedCommand,
        SqliteParameter? preparedParameter,
        BenchmarkCase benchmark,
        BenchmarkOptions options)
    {
        bool previousOrderSensitivity = s_orderSensitiveChecksum;
        s_orderSensitiveChecksum = HasTopLevelOrderBy(benchmark.Sql);
        long rows;
        long checksum;
        try
        {
            s_lastResultChecksum = 0;
            rows = ExecuteSqliteBenchmarkIteration(
                connection, preparedCommand, preparedParameter, benchmark, options, 0);
            checksum = s_lastResultChecksum;
        }
        finally
        {
            s_orderSensitiveChecksum = previousOrderSensitivity;
        }
        if (benchmark.ParameterizedWrite)
        {
            ResetMutableBenchmark(connection, benchmark, options.Rows);
            s_writeSequence = 0;
        }
        return (rows, checksum);
    }

    private static long ExecuteSatsaviBenchmarkIteration(
        SatsaviConnection connection,
        PCache? pageCache,
        SatsaviCommand? preparedCommand,
        SatsaviParameter? preparedParameter,
        BenchmarkCase benchmark,
        BenchmarkOptions options,
        int iteration)
    {
        if (benchmark.PageCacheHit)
            return ExecutePageCacheHit(pageCache!);
        if (benchmark.PageCacheMiss)
            return ExecutePageCacheMiss(pageCache!, options, iteration);
        if (benchmark.WalBatchedCommit)
            return ExecuteWalBatchedCommit(connection, options);
        if (benchmark.WalCheckpoint)
            return ExecuteWalCheckpoint(connection, options);
        if (benchmark.TransactionLifecycle)
            return ExecuteTransactionLifecycle(connection, benchmark);
        if (benchmark.ParserPrepare || benchmark.RecordDecodeSmall || benchmark.RecordDecodeLarge)
            return ExecuteIsolatedBenchmark(benchmark);
        if (benchmark.PrepareOnly)
            return ExecutePrepareOnly(connection, benchmark);
        if (benchmark.StepOnly)
            return ExecuteStepOnly(connection, benchmark);
        if (benchmark.PreparedPointLookup)
            return ExecutePreparedReadOnce(preparedCommand!, preparedParameter, benchmark, iteration);
        if (benchmark.NonQuery && benchmark.PreparedStatement)
            return ExecutePreparedNonQueryOnce(preparedCommand!, benchmark, options);
        if (benchmark.PreparedStatement)
            return ExecutePreparedReadOnce(preparedCommand!, preparedParameter, benchmark, iteration);
        return Execute(connection, benchmark, iteration);
    }

    private static long ExecuteSqliteBenchmarkIteration(
        SqliteConnection connection,
        SqliteCommand? preparedCommand,
        SqliteParameter? preparedParameter,
        BenchmarkCase benchmark,
        BenchmarkOptions options,
        int iteration)
    {
        if (benchmark.PrepareOnly)
            return ExecutePrepareOnly(connection, benchmark);
        if (benchmark.PreparedPointLookup)
            return ExecutePreparedReadOnce(preparedCommand!, preparedParameter, benchmark, iteration);
        if (benchmark.NonQuery && benchmark.PreparedStatement)
            return ExecutePreparedNonQueryOnce(preparedCommand!, benchmark, options);
        if (benchmark.PreparedStatement)
            return ExecutePreparedReadOnce(preparedCommand!, preparedParameter, benchmark, iteration);
        return Execute(connection, benchmark, iteration);
    }

    private static bool ShouldExtendWarmup(
        BenchmarkCase benchmark,
        BenchmarkOptions options,
        Stopwatch stopwatch)
    {
        if (!UsesDurationFloor(benchmark) || options.MinimumWarmupMilliseconds <= 0 ||
            stopwatch.Elapsed.TotalMilliseconds >= options.MinimumWarmupMilliseconds)
        {
            return false;
        }

        return true;
    }

    private static bool UsesDurationFloor(BenchmarkCase benchmark)
        => !benchmark.NonQuery &&
           !benchmark.WalBatchedCommit &&
           !benchmark.WalCheckpoint &&
           !benchmark.TransactionLifecycle &&
           !benchmark.ParserPrepare &&
           !benchmark.RecordDecodeSmall &&
           !benchmark.RecordDecodeLarge &&
           !benchmark.PageCacheHit &&
           !benchmark.PageCacheMiss &&
           !benchmark.SchemaOpen &&
           !benchmark.WalRecoveryOpen &&
           !benchmark.ConcurrentWrite;

    private static bool IsQualifiedWriteBenchmark(BenchmarkCase benchmark)
        => benchmark.Name is
            "insert_prepared" or
            "update_indexed" or
            "delete_indexed" or
            "update_rowid_pk" or
            "delete_rowid_pk" or
            "update_secondary_indexed" or
            "update_secondary_index_key" or
            "delete_secondary_indexed" or
            "unique_insert" or
            "foreign_key_insert";

    private static int GetMeaningfulWriteIterationLimit(
        BenchmarkCase benchmark, int rows)
        => benchmark.Name switch
        {
            "delete_indexed" or "delete_rowid_pk" => Math.Max(1, rows),
            "delete_secondary_indexed" => Math.Max(1, Math.Min(rows, 257)),
            _ => 2_000_000,
        };

    private static long ExecutePreparedReadOnce(
        SatsaviCommand command,
        SatsaviParameter? parameter,
        BenchmarkCase benchmark,
        int iteration)
    {
        if (benchmark.PreparedPointLookup)
            return ExecutePreparedOnce(command, parameter!, iteration);
        return benchmark.CountOnly
            ? ExecutePreparedCountOnce(command)
            : ExecutePreparedOnce(command);
    }

    private static long ExecutePreparedReadOnce(
        SqliteCommand command,
        SqliteParameter? parameter,
        BenchmarkCase benchmark,
        int iteration)
    {
        if (benchmark.PreparedPointLookup)
            return ExecutePreparedOnce(command, parameter!, iteration);
        return benchmark.CountOnly
            ? ExecutePreparedCountOnce(command)
            : ExecutePreparedOnce(command);
    }

    private static long ExecutePreparedRepeated(SatsaviCommand cmd, SatsaviParameter idParam, int iterations)
    {
        long rows = 0;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            idParam.SetInt64(1 + (iteration % 1000));
            using var reader = cmd.ExecuteReader();
            rows += ConsumeRows(reader);
        }

        return rows;
    }

    private static long ExecutePreparedOnce(SatsaviCommand cmd, SatsaviParameter idParam, int iteration)
    {
        idParam.SetInt64(1 + (iteration % 1000));
        using var reader = cmd.ExecuteReader();
        return ConsumeRows(reader);
    }

    private static long ExecutePreparedRepeated(SatsaviCommand cmd, int iterations)
    {
        long rows = 0;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            using var reader = cmd.ExecuteReader();
            rows += ConsumeRows(reader);
        }

        return rows;
    }

    private static long ExecutePreparedOnce(SatsaviCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        return ConsumeRows(reader);
    }

    private static long ExecutePreparedNonQueryRepeated(SatsaviCommand cmd, BenchmarkCase benchmark, BenchmarkOptions options, int iterations)
    {
        long rows = 0;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            BindWriteParameters(cmd, benchmark, options);
            rows += cmd.ExecuteNonQuery();
        }

        return rows;
    }

    private static long ExecutePreparedNonQueryOnce(SatsaviCommand cmd, BenchmarkCase benchmark, BenchmarkOptions options)
    {
        BindWriteParameters(cmd, benchmark, options);
        long changes = cmd.ExecuteNonQuery();
        s_lastResultChecksum = MixChecksum(ChecksumSeed, changes);
        return changes;
    }

    private static void ResetMutableBenchmark(
        SatsaviConnection connection,
        BenchmarkCase benchmark,
        int rows)
    {
        switch (benchmark.Name)
        {
            case "insert_prepared":
                Exec(connection, "DELETE FROM write_target");
                break;
            case "update_indexed":
            case "update_rowid_pk":
                Exec(connection, "UPDATE write_update SET amount = id");
                break;
            case "delete_indexed":
            case "delete_rowid_pk":
                ResetPrimaryDeleteBenchmark(connection, rows);
                break;
            case "update_secondary_indexed":
            case "update_secondary_index_key":
                Exec(connection, "UPDATE write_secondary_update SET category = id % 257, amount = id");
                break;
            case "delete_secondary_indexed":
                ResetSecondaryDeleteBenchmark(connection, rows);
                break;
            case "large_text_insert_prepared":
                Exec(connection, "DELETE FROM large_records");
                break;
            case "payload_replace_churn":
                ResetChurnBenchmark(connection);
                break;
            case "split_insert":
                Exec(connection, "DELETE FROM btree_split_target");
                break;
            case "unique_insert":
                Exec(connection, "DELETE FROM unique_target");
                break;
            case "foreign_key_insert":
                Exec(connection, "DELETE FROM child_target");
                break;
        }
    }

    private static void ResetMutableBenchmark(
        SqliteConnection connection,
        BenchmarkCase benchmark,
        int rows)
    {
        switch (benchmark.Name)
        {
            case "insert_prepared":
                Exec(connection, "DELETE FROM write_target");
                break;
            case "update_indexed":
            case "update_rowid_pk":
                Exec(connection, "UPDATE write_update SET amount = id");
                break;
            case "delete_indexed":
            case "delete_rowid_pk":
                ResetPrimaryDeleteBenchmark(connection, rows);
                break;
            case "update_secondary_indexed":
            case "update_secondary_index_key":
                Exec(connection, "UPDATE write_secondary_update SET category = id % 257, amount = id");
                break;
            case "delete_secondary_indexed":
                ResetSecondaryDeleteBenchmark(connection, rows);
                break;
            case "unique_insert":
                Exec(connection, "DELETE FROM unique_target");
                break;
            case "foreign_key_insert":
                Exec(connection, "DELETE FROM child_target");
                break;
        }
    }

    private static void ResetPrimaryDeleteBenchmark(SatsaviConnection connection, int rows)
    {
        Exec(connection, "DELETE FROM write_delete");
        Exec(connection, "BEGIN");
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO write_delete(id, amount) VALUES (?1, ?2)";
        command.Prepare();
        var id = command.Parameters.AddWithValue("?1", 0L);
        var amount = command.Parameters.AddWithValue("?2", 0L);
        for (int i = 1; i <= rows; i++)
        {
            id.SetInt64(i);
            amount.SetInt64(i);
            command.ExecuteNonQuery();
        }
        Exec(connection, "COMMIT");
    }

    private static void ResetPrimaryDeleteBenchmark(SqliteConnection connection, int rows)
    {
        Exec(connection, "DELETE FROM write_delete");
        Exec(connection, "BEGIN");
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO write_delete(id, amount) VALUES (?1, ?2)";
        var id = command.Parameters.Add("?1", SqliteType.Integer);
        var amount = command.Parameters.Add("?2", SqliteType.Integer);
        command.Prepare();
        for (int i = 1; i <= rows; i++)
        {
            id.Value = i;
            amount.Value = i;
            command.ExecuteNonQuery();
        }
        Exec(connection, "COMMIT");
    }

    private static void ResetChurnBenchmark(SatsaviConnection connection)
    {
        Exec(connection, "DELETE FROM churn_target");
        Exec(connection, "BEGIN");
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO churn_target(id, payload) VALUES (?1, ?2)";
        command.Prepare();
        var id = command.Parameters.AddWithValue("?1", 0L);
        var payload = command.Parameters.AddWithValue("?2", string.Empty);
        for (int i = 1; i <= 64; i++)
        {
            id.SetInt64(i);
            payload.SetText(LargePayload(1_200, i));
            command.ExecuteNonQuery();
        }
        Exec(connection, "COMMIT");
    }

    private static void ResetSecondaryDeleteBenchmark(SatsaviConnection connection, int rows)
    {
        Exec(connection, "DELETE FROM write_secondary_delete");
        Exec(connection, "BEGIN");
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO write_secondary_delete(id, category, amount) VALUES (?1, ?2, ?3)";
        command.Prepare();
        var id = command.Parameters.AddWithValue("?1", 0L);
        var category = command.Parameters.AddWithValue("?2", 0L);
        var amount = command.Parameters.AddWithValue("?3", 0L);
        for (int i = 1; i <= rows; i++)
        {
            id.SetInt64(i);
            category.SetInt64(i % 257);
            amount.SetInt64(i);
            command.ExecuteNonQuery();
        }
        Exec(connection, "COMMIT");
    }

    private static void ResetSecondaryDeleteBenchmark(SqliteConnection connection, int rows)
    {
        Exec(connection, "DELETE FROM write_secondary_delete");
        Exec(connection, "BEGIN");
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO write_secondary_delete(id, category, amount) VALUES (?1, ?2, ?3)";
        var id = command.Parameters.Add("?1", SqliteType.Integer);
        var category = command.Parameters.Add("?2", SqliteType.Integer);
        var amount = command.Parameters.Add("?3", SqliteType.Integer);
        command.Prepare();
        for (int i = 1; i <= rows; i++)
        {
            id.Value = i;
            category.Value = i % 257;
            amount.Value = i;
            command.ExecuteNonQuery();
        }
        Exec(connection, "COMMIT");
    }

    private static long Execute(SatsaviConnection conn, BenchmarkCase benchmark, int iteration)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = benchmark.Sql;
        if (benchmark.PreparedPointLookup)
        {
            cmd.Prepare();
            cmd.Parameters.AddWithValue("?1", 1 + (iteration % 1000));
        }
        if (benchmark.NonQuery)
        {
            long changes = cmd.ExecuteNonQuery();
            s_lastResultChecksum = MixChecksum(ChecksumSeed, changes);
            return changes;
        }

        using var reader = cmd.ExecuteReader();
        return benchmark.CountOnly
            ? CountRows(reader)
            : benchmark.Utf8Consume
                ? ConsumeRowsUtf8(reader)
                : benchmark.TypedConsume
                ? ConsumeRowsTyped(reader)
                : ConsumeRows(reader);
    }

    private static long ExecutePrepareOnly(SatsaviConnection conn, BenchmarkCase benchmark)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = benchmark.Sql;
        cmd.Prepare();
        s_lastResultChecksum = MixChecksum(ChecksumSeed, 1);
        return 1;
    }

    private static long ExecutePreparedCountOnce(SatsaviCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        return CountRows(reader);
    }

    private static long ExecuteStepOnly(SatsaviConnection conn, BenchmarkCase benchmark)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = benchmark.Sql;
        using var reader = cmd.ExecuteReader();
        return CountRows(reader);
    }

    private static long ExecuteIsolatedBenchmark(BenchmarkCase benchmark)
    {
        if (benchmark.ParserPrepare)
        {
            _ = new Parser(benchmark.Sql).ParseOne();
            return 1;
        }

        if (benchmark.RecordDecodeSmall)
        {
            var mem = new Mem();
            uint serialType = (uint)(s_recordCodecSmallText.Length * 2 + 13);
            VdbeMem.SerialGet(s_recordCodecSmallText, serialType, ref mem);
            return VdbeMem.IsStr(mem) ? 1 : 0;
        }

        if (benchmark.RecordDecodeLarge)
        {
            var mem = new Mem();
            uint serialType = (uint)(s_recordCodecLargeText.Length * 2 + 13);
            VdbeMem.SerialGet(s_recordCodecLargeText, serialType, ref mem);
            return VdbeMem.IsStr(mem) ? 1 : 0;
        }

        return 0;
    }

    private static long CountRows(SatsaviDataReader reader)
    {
        long rows = 0;
        while (reader.Read())
            rows++;
        s_lastResultChecksum = MixChecksum(ChecksumSeed, rows);
        return rows;
    }

    private static long ExecutePreparedRepeated(SqliteCommand cmd, SqliteParameter idParam, int iterations)
    {
        long rows = 0;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            idParam.Value = 1 + (iteration % 1000);
            using var reader = cmd.ExecuteReader();
            rows += ConsumeRows(reader);
        }

        return rows;
    }

    private static long ExecutePreparedOnce(SqliteCommand cmd, SqliteParameter idParam, int iteration)
    {
        idParam.Value = 1 + (iteration % 1000);
        using var reader = cmd.ExecuteReader();
        return ConsumeRows(reader);
    }

    private static long ExecuteWalBatchedCommit(SatsaviConnection conn, BenchmarkOptions options)
    {
        int batchSize = Math.Min(100, Math.Max(1, options.Rows));
        long rows = 0;
        Exec(conn, "BEGIN");
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO write_target(id, category, amount, name) VALUES (?1, ?2, ?3, ?4)";
            cmd.Prepare();
            for (int i = 0; i < batchSize; i++)
            {
                long sequence = ++s_writeSequence;
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", options.Rows + sequence);
                cmd.Parameters.AddWithValue("?2", sequence & 31);
                cmd.Parameters.AddWithValue("?3", sequence % 1000);
                cmd.Parameters.AddWithValue("?4", "wal-batch-" + sequence);
                rows += cmd.ExecuteNonQuery();
            }
        }
        Exec(conn, "COMMIT");
        return rows;
    }

    private static long ExecuteWalCheckpoint(SatsaviConnection conn, BenchmarkOptions options)
    {
        long rows = ExecuteWalBatchedCommit(conn, options);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint";
        using var reader = cmd.ExecuteReader();
        _ = ConsumeRows(reader);
        return rows;
    }

    private static long ExecuteTransactionLifecycle(SatsaviConnection conn, BenchmarkCase benchmark)
    {
        switch (benchmark.Name)
        {
            case "deferred_begin_commit":
                Exec(conn, "BEGIN");
                Exec(conn, "COMMIT");
                return 1;
            case "deferred_begin_rollback":
                Exec(conn, "BEGIN");
                Exec(conn, "ROLLBACK");
                return 1;
            case "immediate_begin_commit":
                Exec(conn, "BEGIN IMMEDIATE");
                Exec(conn, "COMMIT");
                return 1;
            default:
                throw new InvalidOperationException($"Unknown transaction lifecycle benchmark: {benchmark.Name}");
        }
    }

    private static long ExecutePageCacheHit(PCache cache)
    {
        var page = cache.Fetch(1, create: false);
        if (page == null)
            return 0;

        cache.Release(page);
        return 1;
    }

    private static long ExecutePageCacheMiss(PCache cache, BenchmarkOptions options, int iteration)
    {
        uint pgno = (uint)(options.Rows + 1024 + iteration);
        return cache.Fetch(pgno, create: false) == null ? 1 : 0;
    }

    private static long ExecutePreparedRepeated(SqliteCommand cmd, int iterations)
    {
        long rows = 0;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            using var reader = cmd.ExecuteReader();
            rows += ConsumeRows(reader);
        }

        return rows;
    }

    private static long ExecutePreparedOnce(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        return ConsumeRows(reader);
    }

    private static long ExecutePreparedCountOnce(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        return CountRows(reader);
    }

    private static long ExecutePrepareOnly(SqliteConnection conn, BenchmarkCase benchmark)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = benchmark.Sql;
        cmd.Prepare();
        s_lastResultChecksum = MixChecksum(ChecksumSeed, 1);
        return 1;
    }

    private static long ExecutePreparedNonQueryRepeated(SqliteCommand cmd, BenchmarkCase benchmark, BenchmarkOptions options, int iterations)
    {
        long rows = 0;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            BindWriteParameters(cmd, benchmark, options);
            rows += cmd.ExecuteNonQuery();
        }

        return rows;
    }

    private static long ExecutePreparedNonQueryOnce(SqliteCommand cmd, BenchmarkCase benchmark, BenchmarkOptions options)
    {
        BindWriteParameters(cmd, benchmark, options);
        long changes = cmd.ExecuteNonQuery();
        s_lastResultChecksum = MixChecksum(ChecksumSeed, changes);
        return changes;
    }

    private static long Execute(SqliteConnection conn, BenchmarkCase benchmark, int iteration)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = benchmark.Sql;
        if (benchmark.PreparedPointLookup)
        {
            cmd.Parameters.AddWithValue("?1", 1 + (iteration % 1000));
            cmd.Prepare();
        }
        if (benchmark.NonQuery)
        {
            long changes = cmd.ExecuteNonQuery();
            s_lastResultChecksum = MixChecksum(ChecksumSeed, changes);
            return changes;
        }

        using var reader = cmd.ExecuteReader();
        return benchmark.CountOnly ? CountRows(reader) : ConsumeRows(reader);
    }

    private static long CountRows(SqliteDataReader reader)
    {
        long rows = 0;
        while (reader.Read())
            rows++;
        s_lastResultChecksum = MixChecksum(ChecksumSeed, rows);
        return rows;
    }

    private static void BindWriteParameters(SatsaviCommand cmd, BenchmarkCase benchmark, BenchmarkOptions options)
    {
        long sequence = ++s_writeSequence;

        if (benchmark.Name == "insert_prepared")
        {
            long rowId = 1_000_000 + sequence;
            int category = (int)(sequence & 31);
            int amount = (int)((sequence * 37) % 1000);
            string name = "write-" + sequence;
            if (cmd.Parameters.Count == 0)
            {
                cmd.Parameters.AddWithValue("?1", rowId);
                cmd.Parameters.AddWithValue("?2", category);
                cmd.Parameters.AddWithValue("?3", amount);
                cmd.Parameters.AddWithValue("?4", name);
            }
            else
            {
                cmd.Parameters[0].SetInt64(rowId);
                cmd.Parameters[1].SetInt32(category);
                cmd.Parameters[2].SetInt32(amount);
                cmd.Parameters[3].SetText(name);
            }
            return;
        }

        if (benchmark.Name is "update_indexed" or "delete_indexed" or
            "update_rowid_pk" or "delete_rowid_pk")
        {
            int existingId = 1 + (int)(sequence % Math.Max(1, options.Rows));
            if (cmd.Parameters.Count == 0)
                cmd.Parameters.AddWithValue("?1", existingId);
            else
                cmd.Parameters[0].SetInt32(existingId);
            return;
        }

        if (benchmark.Name is "update_secondary_indexed" or "update_secondary_index_key" or
            "delete_secondary_indexed")
        {
            int value = (int)(sequence % 257);
            if (cmd.Parameters.Count == 0)
                cmd.Parameters.AddWithValue("?1", value);
            else
                cmd.Parameters[0].SetInt32(value);
            return;
        }

        if (benchmark.Name == "unique_insert")
        {
            long rowId = 1_000_000 + sequence;
            string uniqueName = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"unique-{sequence}");
            if (cmd.Parameters.Count == 0)
            {
                cmd.Parameters.AddWithValue("?1", rowId);
                cmd.Parameters.AddWithValue("?2", uniqueName);
            }
            else
            {
                cmd.Parameters[0].SetInt64(rowId);
                cmd.Parameters[1].SetText(uniqueName);
            }
            return;
        }

        if (benchmark.Name == "foreign_key_insert")
        {
            long rowId = 1_000_000 + sequence;
            int parentId = 1 + (int)(sequence % 32);
            if (cmd.Parameters.Count == 0)
            {
                cmd.Parameters.AddWithValue("?1", rowId);
                cmd.Parameters.AddWithValue("?2", parentId);
            }
            else
            {
                cmd.Parameters[0].SetInt64(rowId);
                cmd.Parameters[1].SetInt32(parentId);
            }
            return;
        }

        int parameterIndex = 0;
        AddWriteParameters((name, value) =>
        {
            if (parameterIndex < cmd.Parameters.Count)
                cmd.Parameters[parameterIndex].Value = value;
            else
                cmd.Parameters.AddWithValue(name, value);
            parameterIndex++;
        }, benchmark, options, sequence);
    }

    private static void BindWriteParameters(SqliteCommand cmd, BenchmarkCase benchmark, BenchmarkOptions options)
    {
        long sequence = ++s_writeSequence;
        int parameterIndex = 0;
        AddWriteParameters((name, value) =>
        {
            if (parameterIndex < cmd.Parameters.Count)
                cmd.Parameters[parameterIndex].Value = value;
            else
                cmd.Parameters.AddWithValue(name, value);
            parameterIndex++;
        }, benchmark, options, sequence);
    }

    private static void AddWriteParameters(Action<string, object?> add, BenchmarkCase benchmark, BenchmarkOptions options, long sequence)
    {
        long rowId = 1_000_000 + sequence;
        int existingId = 1 + (int)(sequence % Math.Max(1, options.Rows));
        int parentId = 1 + (int)(sequence % 32);

        switch (benchmark.Name)
        {
            case "insert_prepared":
                add("?1", rowId);
                add("?2", (int)(sequence & 31));
                add("?3", (int)((sequence * 37) % 1000));
                add("?4", "write-" + sequence);
                break;
            case "update_indexed":
            case "delete_indexed":
            case "update_rowid_pk":
            case "delete_rowid_pk":
                add("?1", existingId);
                break;
            case "update_secondary_indexed":
            case "update_secondary_index_key":
            case "delete_secondary_indexed":
                add("?1", (int)(sequence % 257));
                break;
            case "unique_insert":
                add("?1", rowId);
                add("?2", "unique-" + sequence);
                break;
            case "foreign_key_insert":
                add("?1", rowId);
                add("?2", parentId);
                break;
            case "large_text_insert_prepared":
                add("?1", rowId);
                add("?2", LargePayload(20_000, (int)sequence));
                break;
            case "payload_replace_churn":
                add("?1", existingId);
                add("?2", LargePayload(sequence % 2 == 0 ? 1_300 : 700, (int)sequence));
                break;
            case "split_insert":
                add("?1", rowId);
                add("?2", LargePayload(900, (int)sequence));
                break;
        }
    }

    private static bool IsRepeatableParameterizedUpdate(BenchmarkCase benchmark)
        => benchmark.Name is "update_indexed" or "update_rowid_pk" or
            "update_secondary_indexed" or "update_secondary_index_key";

    private static string LargePayload(int length, int seed)
    {
        var marker = (char)('a' + (seed % 26));
        var chars = new char[length];
        Array.Fill(chars, marker);
        chars[0] = 'S';
        chars[^1] = 'E';
        return new string(chars);
    }

    private static long ConsumeRows(SatsaviDataReader reader)
    {
        long rows = 0;
        long checksum = ChecksumSeed;
        while (reader.Read())
        {
            rows++;
            long rowChecksum = MixChecksum(ChecksumSeed, 0x52);
            for (int i = 0; i < reader.FieldCount; i++)
                rowChecksum = AddValueChecksum(rowChecksum, reader.GetValue(i));
            checksum = s_orderSensitiveChecksum
                ? MixChecksum(checksum, rowChecksum)
                : unchecked(checksum + MixChecksum(rowChecksum, 0x524F57));
        }

        s_lastResultChecksum = checksum;
        return rows;
    }

    private static void Exec(SatsaviConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long ConsumeRows(SqliteDataReader reader)
    {
        long rows = 0;
        long checksum = ChecksumSeed;
        while (reader.Read())
        {
            rows++;
            long rowChecksum = MixChecksum(ChecksumSeed, 0x52);
            for (int i = 0; i < reader.FieldCount; i++)
                rowChecksum = AddValueChecksum(rowChecksum, reader.GetValue(i));
            checksum = s_orderSensitiveChecksum
                ? MixChecksum(checksum, rowChecksum)
                : unchecked(checksum + MixChecksum(rowChecksum, 0x524F57));
        }

        s_lastResultChecksum = checksum;
        return rows;
    }

    private static long ConsumeRowsTyped(SatsaviDataReader reader)
    {
        long rows = 0;
        long checksum = ChecksumSeed;
        while (reader.Read())
        {
            rows++;
            long rowChecksum = MixChecksum(ChecksumSeed, 0x52);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                rowChecksum = reader.GetColumnType(i) switch
                {
                    ColumnType.Null => MixChecksum(rowChecksum, 0),
                    ColumnType.Integer => MixChecksum(
                        MixChecksum(rowChecksum, 1), reader.GetInt64(i)),
                    ColumnType.Float => MixChecksum(
                        MixChecksum(rowChecksum, 2),
                        BitConverter.DoubleToInt64Bits(reader.GetDouble(i))),
                    ColumnType.Text => AddTextChecksum(rowChecksum, reader.GetString(i)),
                    _ => AddValueChecksum(rowChecksum, reader.GetValue(i)),
                };
            }
            checksum = s_orderSensitiveChecksum
                ? MixChecksum(checksum, rowChecksum)
                : unchecked(checksum + MixChecksum(rowChecksum, 0x524F57));
        }

        s_lastResultChecksum = checksum;
        return rows;
    }

    private static long ConsumeRowsUtf8(SatsaviDataReader reader)
    {
        long rows = 0;
        long checksum = ChecksumSeed;
        while (reader.Read())
        {
            rows++;
            long rowChecksum = MixChecksum(ChecksumSeed, 0x52);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                rowChecksum = reader.GetColumnType(i) switch
                {
                    ColumnType.Null => MixChecksum(rowChecksum, 0),
                    ColumnType.Integer => MixChecksum(
                        MixChecksum(rowChecksum, 1), reader.GetInt64(i)),
                    ColumnType.Float => MixChecksum(
                        MixChecksum(rowChecksum, 2),
                        BitConverter.DoubleToInt64Bits(reader.GetDouble(i))),
                    ColumnType.Text => AddUtf8Checksum(rowChecksum, reader.GetUtf8Span(i)),
                    _ => AddValueChecksum(rowChecksum, reader.GetValue(i)),
                };
            }
            checksum = s_orderSensitiveChecksum
                ? MixChecksum(checksum, rowChecksum)
                : unchecked(checksum + MixChecksum(rowChecksum, 0x524F57));
        }

        s_lastResultChecksum = checksum;
        return rows;
    }

    private static long AddUtf8Checksum(long checksum, ReadOnlySpan<byte> utf8)
    {
        checksum = MixChecksum(checksum, 3);
        foreach (byte value in utf8)
            checksum = MixChecksum(checksum, value);
        return checksum;
    }

    private static long AddTextChecksum(long checksum, string? text)
    {
        if (text == null)
            return MixChecksum(checksum, 0);
        checksum = MixChecksum(checksum, 3);
        foreach (char character in text)
            checksum = MixChecksum(checksum, character);
        return checksum;
    }

    private const long ChecksumSeed = 1_469_598_103_934_665_603;

    private static long AddValueChecksum(long checksum, object? value)
    {
        if (value is null or DBNull)
            return MixChecksum(checksum, 0);
        if (value is byte[] bytes)
        {
            checksum = MixChecksum(checksum, 4);
            foreach (byte item in bytes)
                checksum = MixChecksum(checksum, item);
            return checksum;
        }
        if (value is string text)
        {
            checksum = MixChecksum(checksum, 3);
            foreach (char character in text)
                checksum = MixChecksum(checksum, character);
            return checksum;
        }
        if (value is float or double or decimal)
        {
            checksum = MixChecksum(checksum, 2);
            double number = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
            return MixChecksum(checksum, BitConverter.DoubleToInt64Bits(number));
        }

        checksum = MixChecksum(checksum, 1);
        return MixChecksum(
            checksum,
            Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
    }

    private static long MixChecksum(long checksum, long value)
        => unchecked((checksum ^ value) * 1_099_511_628_211L);

    private static bool HasTopLevelOrderBy(string sql)
    {
        int depth = 0;
        bool quoted = false;
        for (int i = 0; i < sql.Length; i++)
        {
            char current = sql[i];
            if (current == '\'')
            {
                if (quoted && i + 1 < sql.Length && sql[i + 1] == '\'')
                {
                    i++;
                    continue;
                }
                quoted = !quoted;
                continue;
            }
            if (quoted)
                continue;
            if (current == '(')
            {
                depth++;
                continue;
            }
            if (current == ')')
            {
                depth = Math.Max(0, depth - 1);
                continue;
            }
            if (depth != 0 || i + 8 > sql.Length ||
                !sql.AsSpan(i, 8).Equals("ORDER BY", StringComparison.OrdinalIgnoreCase))
                continue;

            bool beginsAtBoundary = i == 0 || !char.IsLetterOrDigit(sql[i - 1]);
            bool endsAtBoundary = i + 8 == sql.Length || !char.IsLetterOrDigit(sql[i + 8]);
            if (beginsAtBoundary && endsAtBoundary)
                return true;
        }
        return false;
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private readonly record struct BenchmarkCase(
        string Category,
        string Name,
        string Sql,
        bool PreparedPointLookup = false,
        bool PreparedStatement = false,
        bool CompareSqlite = true,
        string? SetupSql = null,
        bool NonQuery = false,
        bool ParameterizedWrite = false,
        bool WalBatchedCommit = false,
        bool WalCheckpoint = false,
        bool PageCacheHit = false,
        bool PageCacheMiss = false,
        bool SchemaOpen = false,
        bool WalRecoveryOpen = false,
        bool TransactionLifecycle = false,
        bool StepOnly = false,
        bool ParserPrepare = false,
        bool RecordDecodeSmall = false,
        bool RecordDecodeLarge = false,
        bool ConcurrentWrite = false,
        bool CountOnly = false,
        bool PrepareOnly = false,
        bool TypedConsume = false,
        bool Utf8Consume = false,
        int MinimumRows = 1);

    private sealed class BenchmarkOptions
    {
        public int Rows { get; private init; } = ReadInt("SATSAVI_BENCH_ROWS", 10_000);
        public int Iterations { get; private init; } = ReadInt("SATSAVI_BENCH_ITERATIONS", 10);
        public int WarmupIterations { get; private init; } = ReadInt("SATSAVI_BENCH_WARMUP", 2);
        public int MinimumSampleMilliseconds { get; private init; } =
            ReadInt("SATSAVI_BENCH_MIN_SAMPLE_MS", 0);
        public int MinimumWarmupMilliseconds { get; private init; } =
            ReadInt("SATSAVI_BENCH_MIN_WARMUP_MS", 0);
        public int Runs { get; private init; } = ReadInt("SATSAVI_BENCH_RUNS", 1);
        public bool CompareSqlite { get; private init; } = ReadBool("SATSAVI_BENCH_SQLITE");
        public bool ListOnly { get; private init; }
        public string? ScenarioFilter { get; private init; }
        public string StorageMode { get; private init; } = "memory";
        public string JournalMode { get; private init; } = "rollback";
        public string SynchronousMode { get; private init; } = "FULL";
        public int? CacheSize { get; private init; }
        public bool InstrumentVfs { get; private init; }
        public string EngineMode { get; private init; } = "both";
        public int[] ConcurrentWriterCounts { get; private init; } = [4];
        public int GroupCommitDelayMilliseconds { get; private init; } = -1;
        public int GroupCommitMaxBatchSize { get; private init; } = 64;

        public static BenchmarkOptions Parse(string[] args)
        {
            int rows = ReadInt("SATSAVI_BENCH_ROWS", 10_000);
            int iterations = ReadInt("SATSAVI_BENCH_ITERATIONS", 10);
            int warmup = ReadInt("SATSAVI_BENCH_WARMUP", 2);
            int minimumSampleMilliseconds = ReadInt("SATSAVI_BENCH_MIN_SAMPLE_MS", 0);
            int minimumWarmupMilliseconds = ReadInt("SATSAVI_BENCH_MIN_WARMUP_MS", 0);
            int runs = ReadInt("SATSAVI_BENCH_RUNS", 1);
            bool sqlite = ReadBool("SATSAVI_BENCH_SQLITE");
            bool listOnly = false;
            string? scenario = Environment.GetEnvironmentVariable("SATSAVI_BENCH_SCENARIO");
            string storageMode = Environment.GetEnvironmentVariable("SATSAVI_BENCH_STORAGE") ?? "memory";
            string journalMode = Environment.GetEnvironmentVariable("SATSAVI_BENCH_JOURNAL") ?? "rollback";
            string synchronousMode = Environment.GetEnvironmentVariable("SATSAVI_BENCH_SYNCHRONOUS") ?? "FULL";
            int? cacheSize = ReadNullableInt("SATSAVI_BENCH_CACHE_SIZE");
            bool instrumentVfs = ReadBool("SATSAVI_BENCH_INSTRUMENT_VFS");
            string engineMode = Environment.GetEnvironmentVariable("SATSAVI_BENCH_ENGINE") ?? "both";
            int[] writerCounts = ReadWriterCounts(
                Environment.GetEnvironmentVariable("SATSAVI_BENCH_WRITERS"));
            int groupCommitDelayMilliseconds = ReadInt("SATSAVI_BENCH_GROUP_COMMIT_DELAY_MS", -1);
            int groupCommitMaxBatchSize = ReadInt("SATSAVI_BENCH_GROUP_COMMIT_MAX_BATCH", 64);

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--rows" && i + 1 < args.Length && int.TryParse(args[++i], out var r)) rows = r;
                else if (args[i] == "--iterations" && i + 1 < args.Length && int.TryParse(args[++i], out var it)) iterations = it;
                else if (args[i] == "--warmup" && i + 1 < args.Length && int.TryParse(args[++i], out var w)) warmup = w;
                else if (args[i] == "--min-sample-ms" && i + 1 < args.Length && int.TryParse(args[++i], out var minimumMs)) minimumSampleMilliseconds = minimumMs;
                else if (args[i] == "--min-warmup-ms" && i + 1 < args.Length && int.TryParse(args[++i], out var minimumWarmupMs)) minimumWarmupMilliseconds = minimumWarmupMs;
                else if (args[i] == "--runs" && i + 1 < args.Length && int.TryParse(args[++i], out var runCount)) runs = runCount;
                else if (args[i] == "--scenario" && i + 1 < args.Length) scenario = args[++i];
                else if (args[i] == "--category" && i + 1 < args.Length) scenario = args[++i];
                else if (args[i] == "--list") listOnly = true;
                else if (args[i] == "--sqlite") sqlite = true;
                else if (args[i] == "--no-sqlite") sqlite = false;
                else if (args[i] == "--storage" && i + 1 < args.Length) storageMode = args[++i];
                else if (args[i] == "--journal" && i + 1 < args.Length) journalMode = args[++i];
                else if (args[i] == "--synchronous" && i + 1 < args.Length) synchronousMode = args[++i];
                else if (args[i] == "--cache-size" && i + 1 < args.Length && int.TryParse(args[++i], out var cs)) cacheSize = cs;
                else if (args[i] == "--instrument-vfs") instrumentVfs = true;
                else if (args[i] == "--no-instrument-vfs") instrumentVfs = false;
                else if (args[i] == "--engine" && i + 1 < args.Length) engineMode = args[++i];
                else if (args[i] == "--writers" && i + 1 < args.Length)
                    writerCounts = ReadWriterCounts(args[++i]);
                else if (args[i] == "--group-commit-delay-ms" && i + 1 < args.Length && int.TryParse(args[++i], out var delay))
                    groupCommitDelayMilliseconds = delay;
                else if (args[i] == "--group-commit-max-batch" && i + 1 < args.Length && int.TryParse(args[++i], out var maxBatch))
                    groupCommitMaxBatchSize = maxBatch;
            }

            storageMode = string.Equals(storageMode, "file", StringComparison.OrdinalIgnoreCase) ? "file" : "memory";
            journalMode = string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase) ? "wal" : "rollback";
            synchronousMode = synchronousMode.Trim().ToUpperInvariant();
            if (synchronousMode is not ("OFF" or "NORMAL" or "FULL" or "EXTRA"))
                synchronousMode = "FULL";
            engineMode = engineMode.Trim().ToLowerInvariant();
            if (engineMode is not ("both" or "satsavi" or "sqlite"))
                engineMode = "both";

            return new BenchmarkOptions
            {
                Rows = Math.Max(1, rows),
                Iterations = Math.Max(1, iterations),
                WarmupIterations = Math.Max(0, warmup),
                MinimumSampleMilliseconds = Math.Max(0, minimumSampleMilliseconds),
                MinimumWarmupMilliseconds = Math.Max(0, minimumWarmupMilliseconds),
                Runs = Math.Max(1, runs),
                CompareSqlite = sqlite,
                ListOnly = listOnly,
                ScenarioFilter = string.IsNullOrWhiteSpace(scenario) ? null : scenario.Trim(),
                StorageMode = storageMode,
                JournalMode = journalMode,
                SynchronousMode = synchronousMode,
                CacheSize = cacheSize.HasValue ? Math.Max(1, cacheSize.Value) : null,
                InstrumentVfs = instrumentVfs,
                EngineMode = engineMode,
                ConcurrentWriterCounts = writerCounts,
                GroupCommitDelayMilliseconds = Math.Max(-1, groupCommitDelayMilliseconds),
                GroupCommitMaxBatchSize = Math.Clamp(groupCommitMaxBatchSize, 1, 1024),
            };
        }

        private static int[] ReadWriterCounts(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return [4];
            var counts = value.Split(',', StringSplitOptions.RemoveEmptyEntries |
                    StringSplitOptions.TrimEntries)
                .Select(static item => int.TryParse(item, out int count)
                    ? Math.Clamp(count, 1, 256)
                    : 0)
                .Where(static count => count > 0)
                .Distinct()
                .ToArray();
            return counts.Length == 0 ? [4] : counts;
        }

        public bool ShouldRun(BenchmarkCase benchmark)
        {
            if ((benchmark.WalBatchedCommit || benchmark.WalCheckpoint || benchmark.WalRecoveryOpen || benchmark.ConcurrentWrite)
                && !(StorageMode == "file" && JournalMode == "wal"))
            {
                return false;
            }

            if (ScenarioFilter == null)
                return true;

            var filters = ScenarioFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var filter in filters)
            {
                if (filter == "*"
                    || string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(filter, benchmark.Category, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(filter, benchmark.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static int ReadInt(string name, int fallback)
            => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;

        private static int? ReadNullableInt(string name)
            => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : null;

        private static bool ReadBool(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return value is "1" or "true" or "TRUE" or "yes" or "YES";
        }
    }
}
