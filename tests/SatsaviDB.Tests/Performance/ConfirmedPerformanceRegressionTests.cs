using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ConfirmedPerformanceRegressionTests
{
    [Fact]
    public void Reopen_SimpleSchemaFastPathPreservesColumnConstraints()
    {
        string directory = Path.Combine(
            Path.GetTempPath(), $"satsavidb-simple-schema-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "simple.satsavi");
        try
        {
            using (var connection = new SatsaviConnection(path))
            {
                connection.Open();
                connection.ExecuteNonQuery(
                    "CREATE TABLE simple_rows(" +
                    "id INTEGER PRIMARY KEY, code TEXT NOT NULL, amount INTEGER)");
                connection.ExecuteNonQuery(
                    "INSERT INTO simple_rows VALUES (1, 'one', 7)");
            }

            using var reopened = new SatsaviConnection(path);
            reopened.Open();
            var table = reopened.Schema.FindTable("simple_rows");
            Assert.NotNull(table);
            Assert.Equal(0, table.PkColumnIndex);
            Assert.True(table.Columns[0].PrimaryKey);
            Assert.True(table.Columns[1].NotNull);
            Assert.Equal("one", reopened.ExecuteScalar(
                "SELECT code FROM simple_rows WHERE id = 1"));
            Assert.Throws<SatsaviException>(() => reopened.ExecuteNonQuery(
                "INSERT INTO simple_rows VALUES (2, NULL, 8)"));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public void Reopen_SimpleSchemaStringSharingPreservesMetadataCasing()
    {
        string directory = Path.Combine(
            Path.GetTempPath(), $"satsavidb-schema-casing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "casing.satsavi");
        try
        {
            using (var connection = new SatsaviConnection(path))
            {
                connection.Open();
                connection.ExecuteNonQuery(
                    "CREATE TABLE lower_names(id INTEGER PRIMARY KEY, value TEXT)");
                connection.ExecuteNonQuery(
                    "CREATE TABLE mixed_names(Id integer PRIMARY KEY, Value text)");
            }

            using var reopened = new SatsaviConnection(path);
            reopened.Open();
            var lower = reopened.Schema.FindTable("lower_names");
            var mixed = reopened.Schema.FindTable("mixed_names");
            Assert.NotNull(lower);
            Assert.NotNull(mixed);
            Assert.Equal("id", lower.Columns[0].Name);
            Assert.Equal("INTEGER", lower.Columns[0].TypeName);
            Assert.Equal("Id", mixed.Columns[0].Name);
            Assert.Equal("integer", mixed.Columns[0].TypeName);
            Assert.Equal("Value", mixed.Columns[1].Name);
            Assert.Equal("text", mixed.Columns[1].TypeName);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public void Reopen_PreservesColumnMetadataAndRowidSeekPlan()
    {
        string directory = Path.Combine(
            Path.GetTempPath(), $"satsavidb-schema-reopen-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "reopen.satsavi");
        try
        {
            using (var connection = new SatsaviConnection(path))
            {
                connection.Open();
                connection.ExecuteNonQuery(
                    "CREATE TABLE reopen_rows(" +
                    "id INTEGER PRIMARY KEY, value TEXT NOT NULL, amount INTEGER DEFAULT 7)");
                connection.ExecuteNonQuery("INSERT INTO reopen_rows(id, value) VALUES (1, 'one')");
            }

            using var reopened = new SatsaviConnection(path);
            reopened.Open();
            var table = reopened.Schema.FindTable("reopen_rows");
            Assert.NotNull(table);
            Assert.True(table.Columns[0].PrimaryKey);
            Assert.True(table.Columns[1].NotNull);
            Assert.NotNull(table.Columns[2].DefaultExpr);

            var details = reopened.ExecuteQuery(
                    "EXPLAIN QUERY PLAN SELECT value FROM reopen_rows WHERE id = 1")
                .Select(row => Convert.ToString(row.Values.ElementAt(3)) ?? string.Empty)
                .ToArray();
            Assert.Contains(details, detail =>
                detail.Contains("ROWID", StringComparison.OrdinalIgnoreCase) ||
                detail.Contains("INTEGER PRIMARY KEY", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public void ExecuteQuery_ReturnsEveryRow()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery("CREATE TABLE rows_test(id INTEGER PRIMARY KEY, value TEXT)");
        connection.ExecuteNonQuery(
            "INSERT INTO rows_test VALUES (1, 'a'), (2, 'b'), (3, 'c')");

        var rows = connection.ExecuteQuery(
            "SELECT id, value FROM rows_test ORDER BY id");

        Assert.Equal(3, rows.Count);
        Assert.Equal([1L, 2L, 3L], rows.Select(row => row["id"]));
        Assert.Equal(["a", "b", "c"], rows.Select(row => row["value"]));
    }

    [Fact]
    public void Reader_ThrowsWhenExecutionFailsAfterReturningARow()
    {
        var vdbe = new SatsaviDB.Execution.Vdbe();
        var builder = new VdbeBuilder(vdbe);
        int resultRegister = builder.AllocReg();
        builder.AddOp2(Opcode.Integer, 1, resultRegister);
        builder.AddOp2(Opcode.ResultRow, resultRegister, 1);
        builder.AddOp4Str(Opcode.Halt, (int)ResultCode.Constraint, 0, 0, "forced failure");
        builder.SetNumCols(1);
        builder.FinalizeProgram();

        using var statement = new SatsaviStatement(vdbe);
        using var reader = new SatsaviDataReader(statement, static () => { });

        Assert.True(reader.Read());
        var error = Assert.Throws<SatsaviException>(() => reader.Read());
        Assert.NotEqual((int)ResultCode.OK, error.SatsaviErrorCode);
        Assert.Contains("forced failure", error.Message);
    }

    [Fact]
    public void ExecuteScalar_ThrowsForMutationError()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery(
            "CREATE TABLE scalar_error(id INTEGER PRIMARY KEY, value TEXT UNIQUE)");
        connection.ExecuteNonQuery("INSERT INTO scalar_error VALUES (1, 'duplicate')");

        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO scalar_error VALUES (2, 'duplicate') RETURNING id";

        var error = Assert.Throws<SatsaviException>(() => command.ExecuteScalar());
        Assert.NotEqual((int)ResultCode.OK, error.SatsaviErrorCode);
        Assert.Equal(1L, connection.ExecuteScalar("SELECT COUNT(*) FROM scalar_error"));
    }

    [Fact]
    public void TriggerOpcodes_ReuseTheirCompiledCommandWithinOneExecution()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery("CREATE TABLE trigger_audit(value INTEGER)");

        var vdbe = new SatsaviDB.Execution.Vdbe
        {
            Db = connection,
            Btree = connection.Btree,
        };
        var builder = new VdbeBuilder(vdbe);
        const string encoded = "\x01\x02INSERT INTO trigger_audit VALUES (1)";
        for (int i = 0; i < 200; i++)
            builder.AddOp4Str(Opcode.VCallStmt, 0, 0, 0, encoded);
        builder.AddOp0(Opcode.Halt);
        builder.FinalizeProgram();

        long before = GC.GetAllocatedBytesForCurrentThread();
        using (var statement = new SatsaviStatement(vdbe))
        {
            while (statement.Step() == StepResult.Row)
            {
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(200L,
            connection.ExecuteScalar("SELECT COUNT(*) FROM trigger_audit"));
        Assert.True(allocated < 500_000,
            $"Repeated trigger opcodes allocated {allocated:N0} bytes.");
    }

    [Fact]
    public void TableStatistics_AreScopedToEachDatabaseSchema()
    {
        using var first = new SatsaviConnection(":memory:");
        using var second = new SatsaviConnection(":memory:");
        first.Open();
        second.Open();
        first.ExecuteNonQuery("CREATE TABLE shared_name(id INTEGER)");
        second.ExecuteNonQuery("CREATE TABLE shared_name(id INTEGER)");
        first.ExecuteNonQuery("INSERT INTO shared_name VALUES (1)");
        second.ExecuteNonQuery(
            "INSERT INTO shared_name VALUES (1), (2), (3), (4), (5)");

        first.RefreshTableStatistics();
        long? firstRows = first.Schema.FindTable("shared_name")?.Statistics?.RowCount;
        second.RefreshTableStatistics();

        Assert.Equal(1, firstRows);
        Assert.Equal(1, first.Schema.FindTable("shared_name")?.Statistics?.RowCount);
        Assert.Equal(5, second.Schema.FindTable("shared_name")?.Statistics?.RowCount);
    }

    [Fact]
    public void Analyze_RecordsExactMultiLevelTableCardinalityAndRefreshesStaleStatistics()
    {
        using var connection = DbHelper.OpenTemporaryFile();
        connection.ExecuteNonQuery(
            "CREATE TABLE analyzed_rows(id INTEGER PRIMARY KEY, value TEXT)");
        connection.ExecuteNonQuery(
            "CREATE TABLE analyzed_empty(id INTEGER PRIMARY KEY, value TEXT)");

        connection.ExecuteNonQuery("BEGIN");
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO analyzed_rows VALUES (?1, ?2)";
            insert.Prepare();
            var id = insert.Parameters.AddWithValue("?1", 0L);
            var value = insert.Parameters.AddWithValue("?2", string.Empty);
            for (int i = 1; i <= 5_000; i++)
            {
                id.SetInt64(i);
                value.SetText($"value-{i:D5}");
                insert.ExecuteNonQuery();
            }
        }
        connection.ExecuteNonQuery("COMMIT");

        connection.ExecuteNonQuery("ANALYZE");
        Assert.Equal(5_000,
            connection.Schema.FindTable("analyzed_rows")?.Statistics?.RowCount);
        Assert.Equal(0,
            connection.Schema.FindTable("analyzed_empty")?.Statistics?.RowCount);
        Assert.Contains(
            connection.ExecuteQuery("EXPLAIN QUERY PLAN SELECT * FROM analyzed_rows"),
            row => (Convert.ToString(row.Values.ElementAt(3)) ?? string.Empty)
                .Contains("rows=5000", StringComparison.OrdinalIgnoreCase));

        connection.ExecuteNonQuery(
            "INSERT INTO analyzed_rows VALUES (5001, 'new-row')");
        Assert.Equal(5_000,
            connection.Schema.FindTable("analyzed_rows")?.Statistics?.RowCount);

        connection.ExecuteNonQuery("ANALYZE");
        Assert.Equal(5_001,
            connection.Schema.FindTable("analyzed_rows")?.Statistics?.RowCount);
    }

    [Fact]
    public void Analyze_PersistsDatabaseScopedTableAndIndexStatisticsAcrossReopen()
    {
        string directory = Path.Combine(
            Path.GetTempPath(), $"satsavidb-stats-reopen-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "statistics.satsavi");
        try
        {
            using (var connection = new SatsaviConnection(path))
            {
                connection.Open();
                connection.ExecuteNonQuery(
                    "CREATE TABLE measured(id INTEGER PRIMARY KEY, category INTEGER)");
                connection.ExecuteNonQuery(
                    "CREATE INDEX ix_measured_category ON measured(category)");
                connection.ExecuteNonQuery("BEGIN");
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO measured VALUES (?1, ?2)";
                insert.Prepare();
                var id = insert.Parameters.AddWithValue("?1", 0L);
                var category = insert.Parameters.AddWithValue("?2", 0L);
                for (int i = 1; i <= 1_000; i++)
                {
                    id.SetInt64(i);
                    category.SetInt64(i % 10);
                    insert.ExecuteNonQuery();
                }
                connection.ExecuteNonQuery("COMMIT");
                connection.ExecuteNonQuery("ANALYZE");
                Assert.NotNull(connection.Schema.FindTable(SchemaTableNames.StatTable1));
                Assert.Equal(
                    ["index:ix_measured_category", "table:measured"],
                    connection.ExecuteQuery(
                            $"SELECT stat_key FROM {SchemaTableNames.StatTable1} ORDER BY stat_key")
                        .Select(row => Convert.ToString(row.Values.First()))
                        .Select(static value => value ?? string.Empty)
                        .ToArray());
            }

            using var reopened = new SatsaviConnection(path);
            reopened.Open();
            Assert.Equal(1_000,
                reopened.Schema.FindTable("measured")?.Statistics?.RowCount);
            var indexStats = reopened.Schema.FindIndex("ix_measured_category")?.Statistics;
            Assert.NotNull(indexStats);
            Assert.Equal(1_000, indexStats.RowCount);
            Assert.Equal(10, indexStats.DistinctPrefixCounts[0]);
            Assert.Contains(
                reopened.ExecuteQuery(
                    "EXPLAIN QUERY PLAN SELECT id FROM measured WHERE category = 3"),
                row => (Convert.ToString(row.Values.ElementAt(3)) ?? string.Empty)
                    .Contains("rows=100", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public void PreparedComputedGroupBy_ReusesBoundedEntryBuffers()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery(
            "CREATE TABLE grouped_rows(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        connection.ExecuteNonQuery("BEGIN");
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO grouped_rows VALUES (?1, ?2, ?3)";
            insert.Prepare();
            var id = insert.Parameters.AddWithValue("?1", 0L);
            var category = insert.Parameters.AddWithValue("?2", 0L);
            var amount = insert.Parameters.AddWithValue("?3", 0L);
            for (int i = 1; i <= 1_000; i++)
            {
                id.SetInt64(i);
                category.SetInt64(i % 32);
                amount.SetInt64(i % 1_000);
                insert.ExecuteNonQuery();
            }
        }
        connection.ExecuteNonQuery("COMMIT");

        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT category, amount / 100, COUNT(*), SUM(amount) " +
            "FROM grouped_rows GROUP BY category, amount / 100";
        command.Prepare();

        for (int i = 0; i < 5; i++)
            Assert.Equal(320, CountRows(command));

        const int iterations = 20;
        long rows = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
            rows += CountRows(command);
        long allocatedPerExecution =
            (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;

        Assert.Equal(320L * iterations, rows);

        Assert.True(allocatedPerExecution < 1_024,
            $"Computed GROUP BY allocated {allocatedPerExecution:N0} bytes per execution.");

        static int CountRows(SatsaviCommand prepared)
        {
            int count = 0;
            using var reader = prepared.ExecuteReader();
            while (reader.Read())
                count++;
            return count;
        }
    }

    [Fact]
    public void PreparedSecondaryIndexUpdate_ReusesMemoryWriteSnapshot()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery(
            "CREATE TABLE updated_rows(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        connection.ExecuteNonQuery(
            "CREATE INDEX ix_updated_rows_category ON updated_rows(category)");
        connection.ExecuteNonQuery("BEGIN");
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO updated_rows VALUES (?1, ?2, ?3)";
            insert.Prepare();
            var id = insert.Parameters.AddWithValue("?1", 0L);
            var category = insert.Parameters.AddWithValue("?2", 0L);
            var amount = insert.Parameters.AddWithValue("?3", 0L);
            for (int i = 1; i <= 1_000; i++)
            {
                id.SetInt64(i);
                category.SetInt64(i % 32);
                amount.SetInt64(i);
                insert.ExecuteNonQuery();
            }
        }
        connection.ExecuteNonQuery("COMMIT");

        using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE updated_rows SET amount = amount + 1 WHERE category = ?1";
        command.Prepare();
        command.Parameters.AddWithValue("?1", 7L);

        for (int i = 0; i < 50; i++)
            Assert.Equal(32, command.ExecuteNonQuery());

        const int iterations = 100;
        long before = GC.GetAllocatedBytesForCurrentThread();
        int changes = 0;
        for (int i = 0; i < iterations; i++)
            changes += command.ExecuteNonQuery();
        long allocatedPerExecution =
            (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;

        Assert.Equal(3_200, changes);
        Assert.True(allocatedPerExecution < 1_024,
            $"Secondary-index update allocated {allocatedPerExecution:N0} bytes per execution.");

        long committed = Convert.ToInt64(connection.ExecuteScalar(
            "SELECT amount FROM updated_rows WHERE id = 7"));
        connection.ExecuteNonQuery("BEGIN");
        Assert.Equal(32, command.ExecuteNonQuery());
        connection.ExecuteNonQuery("ROLLBACK");
        Assert.Equal(committed, Convert.ToInt64(connection.ExecuteScalar(
            "SELECT amount FROM updated_rows WHERE id = 7")));
    }

    [Fact]
    public void PreparedIdentityUpdateOfSecondaryIndexKey_IsAllocationFreeAfterWarmup()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery(
            "CREATE TABLE identity_rows(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        connection.ExecuteNonQuery(
            "CREATE INDEX ix_identity_rows_category ON identity_rows(category)");
        connection.ExecuteNonQuery("BEGIN");
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO identity_rows VALUES (?1, ?2, ?3)";
            insert.Prepare();
            var id = insert.Parameters.AddWithValue("?1", 0L);
            var category = insert.Parameters.AddWithValue("?2", 0L);
            var amount = insert.Parameters.AddWithValue("?3", 0L);
            for (int i = 1; i <= 1_000; i++)
            {
                id.SetInt64(i);
                category.SetInt64(i % 32);
                amount.SetInt64(i);
                insert.ExecuteNonQuery();
            }
        }
        connection.ExecuteNonQuery("COMMIT");

        using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE identity_rows SET category = category WHERE category = ?1";
        command.Prepare();
        var parameter = command.Parameters.AddWithValue("?1", 0L);

        for (int i = 0; i < 32; i++)
        {
            parameter.SetInt64(i % 32);
            Assert.InRange(command.ExecuteNonQuery(), 31, 32);
        }

        const int iterations = 100;
        long before = GC.GetAllocatedBytesForCurrentThread();
        int changes = 0;
        for (int i = 0; i < iterations; i++)
        {
            parameter.SetInt64(i % 32);
            changes += command.ExecuteNonQuery();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(3_127, changes);
        Assert.Equal(0, allocated);
        Assert.Equal(1_000L, Convert.ToInt64(connection.ExecuteScalar(
            "SELECT COUNT(*) FROM identity_rows")));
        Assert.Equal(1_000L, Convert.ToInt64(connection.ExecuteScalar(
            "SELECT COUNT(*) FROM identity_rows INDEXED BY ix_identity_rows_category")));
    }

    [Fact]
    public void RepeatedUnpreparedSelfJoin_ReusesCursorLookupCaches()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery(
            "CREATE TABLE joined_rows(id INTEGER PRIMARY KEY, amount INTEGER)");
        connection.ExecuteNonQuery("BEGIN");
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO joined_rows VALUES (?1, ?2)";
            insert.Prepare();
            var id = insert.Parameters.AddWithValue("?1", 0L);
            var amount = insert.Parameters.AddWithValue("?2", 0L);
            for (int i = 1; i <= 1_000; i++)
            {
                id.SetInt64(i);
                amount.SetInt64(i);
                insert.ExecuteNonQuery();
            }
        }
        connection.ExecuteNonQuery("COMMIT");

        const string sql =
            "SELECT a.id, b.id FROM joined_rows a " +
            "JOIN joined_rows b ON b.id = a.id + 1 WHERE a.id < 1000";
        for (int i = 0; i < 32; i++)
            Assert.Equal(999, ExecuteAndCountRows(connection, sql));

        const int iterations = 100;
        long rows = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
            rows += ExecuteAndCountRows(connection, sql);
        long allocatedPerExecution =
            (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;

        Assert.Equal(999L * iterations, rows);

        Assert.True(allocatedPerExecution < 1_024,
            $"Unprepared self join allocated {allocatedPerExecution:N0} bytes per execution.");
    }

    [Fact]
    public void RepeatedUnpreparedPragmaTableInfo_ReusesUtf8ConversionCache()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery(
            "CREATE TABLE metadata_rows(" +
            "id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, name TEXT, payload TEXT)");
        const string sql =
            "SELECT name, type, pk FROM pragma_table_info('metadata_rows')";

        for (int i = 0; i < 32; i++)
            Assert.Equal(5, ExecuteAndCountRows(connection, sql));

        const int iterations = 100;
        long rows = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
            rows += ExecuteAndCountRows(connection, sql);
        long allocatedPerExecution =
            (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;

        Assert.Equal(5L * iterations, rows);

        Assert.True(allocatedPerExecution < 2_048,
            $"Unprepared pragma_table_info allocated {allocatedPerExecution:N0} bytes per execution.");
    }

    private static int ExecuteAndCountRows(SatsaviConnection connection, string sql)
    {
        using var command = connection.CreateCommand(sql);
        using var reader = command.ExecuteReader();
        int count = 0;
        while (reader.Read())
            count++;
        return count;
    }
}
