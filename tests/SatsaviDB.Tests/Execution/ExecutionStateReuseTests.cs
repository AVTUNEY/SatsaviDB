using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ExecutionStateReuseTests
{
    [Fact]
    public void CloneTemplate_ResetsEveryRegisterFieldOfAReusedClone()
    {
        var template = new Vdbe { AMem = new Mem[3], AVar = new Mem[2] };
        Vdbe first = template.CloneTemplate();
        byte[] previousOwnerBytes = [1, 2, 3];
        first.AMem[1] = new Mem { Z = previousOwnerBytes, N = 3, Flags = MemFlags.Null, Obj = new object(), I = 7 };
        first.AVar[0] = new Mem { Z = previousOwnerBytes, N = 3, Flags = MemFlags.Int, XDel = static _ => { } };
        first.ReturnObjectToPool();

        Vdbe second = template.CloneTemplate();

        Assert.Same(first, second);
        foreach (Mem register in second.AMem)
            AssertPristine(register);
        foreach (Mem variable in second.AVar)
            AssertPristine(variable);
    }

    [Fact]
    public void BindingTextAfterABlob_DoesNotWriteIntoTheCallersArray()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        byte[] callerBlob = [1, 2, 3, 4, 5, 6, 7, 8];
        using SatsaviCommand command = connection.CreateCommand("SELECT typeof(@p), length(@p)");
        SatsaviParameter parameter = command.Parameters.AddWithValue("@p", callerBlob);
        Assert.Equal("blob", command.ExecuteScalar());

        parameter.Value = "XYZ";
        Assert.Equal("text", command.ExecuteScalar());
        parameter.Value = "a-text-value-longer-than-the-blob";
        Assert.Equal("text", command.ExecuteScalar());

        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, callerBlob);
    }

    [Fact]
    public void ReboundText_ReplacesThePreviousTextCompletely()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using SatsaviCommand command = connection.CreateCommand("SELECT @p || '|'");
        SatsaviParameter parameter = command.Parameters.AddWithValue("@p", "a-long-first-value");
        Assert.Equal("a-long-first-value|", command.ExecuteScalar());

        parameter.Value = "short";
        Assert.Equal("short|", command.ExecuteScalar());
        parameter.Value = "\u00e9t\u00e9";
        Assert.Equal("\u00e9t\u00e9|", command.ExecuteScalar());
    }

    [Fact]
    public void ReexecutedCommand_EvaluatesScalarSubqueryAgainstCurrentData()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE t(x INTEGER)");
        DbHelper.Exec(connection, "CREATE TABLE u(y INTEGER)");
        DbHelper.Exec(connection, "INSERT INTO t VALUES (1)");
        DbHelper.Exec(connection, "INSERT INTO u VALUES (10)");
        using SatsaviCommand query = connection.CreateCommand("SELECT y, (SELECT max(x) FROM t) FROM u");
        query.Prepare();
        Assert.Equal(1L, ReadSecondColumn(query));

        DbHelper.Exec(connection, "INSERT INTO t VALUES (99)");

        Assert.Equal(99L, ReadSecondColumn(query));
    }

    [Fact]
    public void ReexecutedCommand_EvaluatesInSubqueryAgainstCurrentData()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE t(x INTEGER)");
        DbHelper.Exec(connection, "CREATE TABLE u(y INTEGER)");
        DbHelper.Exec(connection, "INSERT INTO t VALUES (1)");
        DbHelper.Exec(connection, "INSERT INTO u VALUES (1), (2)");
        using SatsaviCommand query = connection.CreateCommand(
            "SELECT count(*) FROM u WHERE y + 0 IN (SELECT x + 0 FROM t)");
        query.Prepare();
        Assert.Equal(1L, query.ExecuteScalar());

        DbHelper.Exec(connection, "INSERT INTO t VALUES (2)");

        Assert.Equal(2L, query.ExecuteScalar());
    }

    [Fact]
    public void ReturningAStatementWithInSubqueries_HandsEachPooledSetBackOnce()
    {
        using (var connection = new SatsaviConnection(":memory:"))
        {
            connection.Open();
            DbHelper.Exec(connection, "CREATE TABLE t(x INTEGER)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES (1), (2)");
            using SatsaviCommand query = connection.CreateCommand(
                "SELECT count(*) FROM t WHERE x + 0 IN (SELECT x + 0 FROM t) AND x - 0 IN (SELECT x + 0 FROM t)");
            Assert.Equal(2L, query.ExecuteScalar());
        }

        var rented = new List<EphemeralStringSet>();
        try
        {
            for (int i = 0; i < 8; i++)
            {
                EphemeralStringSet set = EphemeralSetPool.Rent();
                Assert.DoesNotContain(rented, existing => ReferenceEquals(existing, set));
                rented.Add(set);
            }
        }
        finally
        {
            foreach (EphemeralStringSet set in rented)
                EphemeralSetPool.Return(set);
        }
    }

    [Fact]
    public void ReexecutedJoin_SeesRowsChangedByAnotherConnection()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Reuse_{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "join.db");
        try
        {
            using SatsaviConnection reader = DbHelper.OpenFile(path);
            using SatsaviCommand join = PrepareRepeatedRowidJoin(reader);
            Assert.Equal("old,old,old,old", join.ExecuteScalar());

            using (SatsaviConnection writer = DbHelper.OpenFile(path))
                DbHelper.Exec(writer, "UPDATE customers SET name = 'new' WHERE id = 1");

            Assert.Equal("new,new,new,new", join.ExecuteScalar());
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void ReexecutedJoin_SeesRowsChangedByAStatementNotClassifiedAsDml()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using SatsaviCommand join = PrepareRepeatedRowidJoin(connection);
        Assert.Equal("old,old,old,old", join.ExecuteScalar());

        DbHelper.Exec(connection, "WITH v(n) AS (SELECT 'new') UPDATE customers SET name = (SELECT n FROM v) WHERE id = 1");

        Assert.Equal("new,new,new,new", join.ExecuteScalar());
    }

    [Fact]
    public void ReexecutedJoin_SeesARowReplacedUnderTheSameRowid()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using SatsaviCommand join = PrepareRepeatedRowidJoin(connection);
        Assert.Equal("old,old,old,old", join.ExecuteScalar());

        DbHelper.Exec(connection, "INSERT OR REPLACE INTO customers VALUES (1, 'new')");

        Assert.Equal("new,new,new,new", join.ExecuteScalar());
    }

    [Fact]
    public void ReexecutedStatement_ReadsTheBtreeItIsBoundToNow()
    {
        using var first = new SatsaviConnection(":memory:");
        first.Open();
        using var second = new SatsaviConnection(":memory:");
        second.Open();
        DbHelper.Exec(first, "CREATE TABLE t(v TEXT)");
        DbHelper.Exec(first, "INSERT INTO t VALUES ('first')");
        DbHelper.Exec(second, "CREATE TABLE t(v TEXT)");
        DbHelper.Exec(second, "INSERT INTO t VALUES ('second')");

        SatsaviStatement statement = first.Prepare("SELECT v FROM t");
        try
        {
            Assert.Equal(StepResult.Row, statement.Step());
            Assert.Equal("first", statement.ColumnText(0));
            statement.Reset();

            statement.Vdbe.Btree = second.Btree;
            statement.Vdbe.Db = second;

            Assert.Equal(StepResult.Row, statement.Step());
            Assert.Equal("second", statement.ColumnText(0));
            statement.Reset();
        }
        finally
        {
            StatementPool.Return(statement);
        }
    }

    [Fact]
    public void ReexecutedAttachedRead_DoesNotLeaveCursorsOpenOnTheAttachedBtree()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Attach_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using SatsaviConnection connection = DbHelper.OpenFile(Path.Combine(directory, "main.db"));
            string attachedPath = Path.Combine(directory, "aux.db").Replace("'", "''");
            DbHelper.Exec(connection, $"ATTACH DATABASE '{attachedPath}' AS aux");
            DbHelper.Exec(connection, "CREATE TABLE aux.data(x INTEGER)");
            DbHelper.Exec(connection, "INSERT INTO aux.data VALUES (99)");
            using SatsaviCommand query = connection.CreateCommand("SELECT x FROM aux.data");
            query.Prepare();

            for (int i = 0; i < 5; i++)
                Assert.Equal(99L, query.ExecuteScalar());

            BTree attached = connection.GetAttachedBtree("aux")!;
            Assert.InRange(CountOpenCursors(attached), 0, 1);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void ReturnedStatement_RejectsEveryUseAndNoLongerReachesItsProgram()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE t(v TEXT)");
        DbHelper.Exec(connection, "INSERT INTO t VALUES ('owned')");
        SatsaviStatement statement = connection.Prepare("SELECT v FROM t");
        Vdbe program = statement.Vdbe;
        Assert.Equal(StepResult.Row, statement.Step());

        StatementPool.Return(statement);

        Assert.Throws<ObjectDisposedException>(() => statement.Reset());
        Assert.Throws<ObjectDisposedException>(() => statement.ColumnText(0));
        Assert.Throws<ObjectDisposedException>(() => statement.ColumnValue(0));
        Assert.Throws<ObjectDisposedException>(() => statement.ColumnInt64(0));
        Assert.Throws<ObjectDisposedException>(() => statement.BindText(1, "x"));
        Assert.Throws<ObjectDisposedException>(() => statement.Vdbe);
        Assert.Throws<ObjectDisposedException>(() => statement.Step());

        SatsaviStatement rented = StatementPool.Rent(new Vdbe());
        try
        {
            Assert.NotSame(program, rented.Vdbe);
        }
        finally
        {
            StatementPool.Return(rented);
        }
    }

    [Fact]
    public void ReleasedFrame_DropsTheFunctionContextsRegistersAndConnection()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        var frame = new ExecutionFrame(new Vdbe { AMem = new Mem[2] });
        Mem[] registers = frame.Program.AMem;
        frame.FunctionContext.Reset(registers, 1, 1, connection);

        frame.ReleaseProgramResources();

        Assert.Null(frame.FunctionContext.Db);
        Assert.Equal(0, frame.FunctionContext.ArgCount);
        Assert.Throws<IndexOutOfRangeException>(() => frame.FunctionContext.Result.I);
    }

    [Fact]
    public void AggregateWithManyAccumulators_StartsFromScratchAfterAFailedExecution()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE t(v INTEGER, p TEXT)");
        DbHelper.Exec(connection, "INSERT INTO t VALUES (1, 'a'), (2, 'a')");
        DbHelper.Exec(connection, $"INSERT INTO t VALUES (3, '{new string('a', 60_000)}')");
        string accumulators = string.Join(", ", Enumerable.Range(0, 33).Select(static i => $"total(v + {i})"));
        using SatsaviCommand query = connection.CreateCommand($"SELECT {accumulators}, total('a' LIKE p) FROM t");
        query.Prepare();
        Assert.Throws<SatsaviException>(() => query.ExecuteScalar());

        DbHelper.Exec(connection, "DELETE FROM t WHERE v = 3");

        Assert.Equal(3.0, query.ExecuteScalar());
    }

    [Fact]
    public void ReaderDisposedBeforeTheLastGroup_ReleasesTheGroupingStateForTheNextCommand()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE t(g INTEGER, v INTEGER)");
        DbHelper.Exec(connection, "INSERT INTO t VALUES (1, 1), (1, 2), (2, 10), (3, 100)");
        using SatsaviCommand grouped = connection.CreateCommand("SELECT g, group_concat(v) FROM t GROUP BY g");
        using (SatsaviDataReader reader = grouped.ExecuteReader())
            Assert.True(reader.Read());

        Assert.Equal(4L, connection.ExecuteScalar("SELECT count(*) FROM t"));
        using (SatsaviDataReader again = grouped.ExecuteReader())
        {
            Assert.True(again.Read());
            Assert.Equal("1,2", again.GetString(1));
        }
    }

    [Fact]
    public void RowidJoin_KeepsCachedPayloadHeadersIntactWhenOtherRowsAreDecoded()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE customers(id INTEGER PRIMARY KEY, code INTEGER, name TEXT, tag TEXT)");
        DbHelper.Exec(connection, "CREATE TABLE orders(id INTEGER PRIMARY KEY, customer_id INTEGER)");
        DbHelper.Exec(connection, "INSERT INTO customers VALUES (1, 7, 'a', 'first'), (2, 70000, 'bbbbbbbbbbbbbbbb', 'second')");
        int[] sequence = [1, 1, 1, 1, 2, 1, 1, 2, 2, 1];
        for (int i = 0; i < sequence.Length; i++)
            DbHelper.Exec(connection, $"INSERT INTO orders VALUES ({i + 1}, {sequence[i]})");

        string expected = string.Join(",", sequence.Select(static id => id == 1 ? "first" : "second"));
        Assert.Equal(expected, connection.ExecuteScalar(
            "SELECT group_concat(c.tag, ',') FROM orders o JOIN customers c ON c.id = o.customer_id"));
    }

    [Fact]
    public void CursorLeavingACachedPayloadHeader_GetsItsOwnHeaderArraysBack()
    {
        uint[] ownTypes = new uint[16];
        uint[] ownOffsets = new uint[16];
        var cursor = new VdbeCursor { AType = ownTypes, AOffset = ownOffsets };
        var shared = new RowidPayloadHeader([13, 15], [2, 3], 2);

        cursor.UsePayloadHeader(shared);
        Assert.Same(shared.Types, cursor.AType);
        cursor.EnsureOwnedRowHeader();

        Assert.Same(ownTypes, cursor.AType);
        Assert.Same(ownOffsets, cursor.AOffset);
        Assert.False(cursor.RowHeaderUsesPayloadCache);
        Assert.Equal(new uint[] { 13, 15 }, shared.Types);
        Assert.Equal(new uint[] { 2, 3 }, shared.Offsets);
    }

    private static int CountOpenCursors(BTree btree)
    {
        int count = 0;
        for (BtCursor? cursor = btree.Bt!.Cursors; cursor != null; cursor = cursor.Next)
            count++;
        return count;
    }

    private static SatsaviCommand PrepareRepeatedRowidJoin(SatsaviConnection connection)
    {
        DbHelper.Exec(connection, "CREATE TABLE customers(id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(connection, "CREATE TABLE orders(id INTEGER PRIMARY KEY, customer_id INTEGER)");
        DbHelper.Exec(connection, "INSERT INTO customers VALUES (1, 'old')");
        DbHelper.Exec(connection, "INSERT INTO orders VALUES (1, 1), (2, 1), (3, 1), (4, 1)");
        SatsaviCommand join = connection.CreateCommand(
            "SELECT group_concat(c.name, ',') FROM orders o JOIN customers c ON c.id = o.customer_id");
        join.Prepare();
        return join;
    }

    private static object? ReadSecondColumn(SatsaviCommand command)
    {
        using SatsaviDataReader reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return reader.GetValue(1);
    }

    private static void AssertPristine(Mem mem)
    {
        Assert.Equal(MemFlags.Null, mem.Flags);
        Assert.Null(mem.Z);
        Assert.Equal(0, mem.N);
        Assert.Null(mem.Obj);
        Assert.Null(mem.XDel);
        Assert.Null(mem.RowSet);
        Assert.Equal(0L, mem.I);
    }
}
