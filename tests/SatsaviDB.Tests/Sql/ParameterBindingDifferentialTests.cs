using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ParameterBindingDifferentialTests : IDisposable
{
    private readonly SatsaviConnection _satsavi = new(":memory:");
    private readonly SqliteConnection _sqlite = new("Data Source=:memory:");

    public ParameterBindingDifferentialTests()
    {
        Batteries_V2.Init();
        _satsavi.Open();
        _sqlite.Open();
        foreach (string sql in new[]
        {
            "CREATE TABLE p(a INTEGER, b INTEGER, c TEXT)",
            "INSERT INTO p VALUES (1, 10, 'x'), (2, 20, 'y'), (3, 30, 'z')",
        })
        {
            _satsavi.ExecuteNonQuery(sql);
            using SqliteCommand command = _sqlite.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        _satsavi.Dispose();
        _sqlite.Dispose();
    }

    public static TheoryData<string, string[], object?[]> NamedCases => new()
    {
        { "SELECT a FROM p WHERE a = @a AND b = @b", ["@b", "@a"], [20L, 2L] },
        { "SELECT @x, @x + 1, @x * 2", ["@x"], [5L] },
        { "SELECT a FROM p WHERE a = :v OR b = :v * 10 ORDER BY a", [":v"], [3L] },
        { "SELECT $first, $second, $first", ["$second", "$first"], ["s", "f"] },
        { "SELECT :a, @a, $a", ["$a", ":a", "@a"], [3L, 1L, 2L] },
        { "SELECT @a, @b, @a, @c", ["@c", "@a", "@b"], ["c", "a", "b"] },
        { "SELECT a FROM p WHERE c IN (@first, @second) AND a > @first_n ORDER BY a", ["@second", "@first_n", "@first"], ["z", 1L, "y"] },
        { "SELECT @a", ["a"], [7L] },
        { "SELECT ?2, ?1, ?2", ["?1", "?2"], [1L, 2L] },
        { "INSERT INTO p VALUES (@v, @v, @t) RETURNING a, b, c", ["@t", "@v"], ["t", 9L] },
        { "UPDATE p SET c = @t WHERE a = @id RETURNING a, c", ["@id", "@t"], [2L, "new"] },
        { "WITH w(v) AS (SELECT @n) SELECT v, @n + v FROM w", ["@n"], [4L] },
        { "SELECT @MixedCase, @mixedcase", ["@mixedcase", "@MixedCase"], [1L, 2L] },
        { "SELECT @a1 + @a10, @a2, @a3, @a4, @a5, @a6, @a7, @a8, @a9, :a10 FROM p WHERE a = 1", ["@a10", "a9", "@a8", "@a7", "@a6", "@a5", "@a4", "@a3", "@a2", "a1", ":a10"], [10L, 9L, 8L, 7L, 6L, 5L, 4L, 3L, 2L, 1L, 100L] },
    };

    [Theory]
    [MemberData(nameof(NamedCases))]
    public void NamedParameters_BindByNameLikeSqlite(string sql, string[] names, object?[] values)
    {
        List<string> expected = QuerySqlite(sql, names, values);
        List<string> actual = QuerySatsavi(sql, names, values);

        Assert.NotEmpty(expected);
        Assert.Equal(expected, actual);
    }

    public static TheoryData<string> SlotLayoutCases => new()
    {
        "SELECT ?, ?, ?",
        "SELECT ?3, ?1",
        "SELECT :a, ?, :a, ?",
        "SELECT :a, :a, ?2",
        "SELECT ?5, :name, ?",
        "SELECT @a, ?1, @b, ?",
        "SELECT ?2, @x, ?, @x",
        "SELECT $one, :one, @one, ?, $one",
        "SELECT @y AS \"a@b\", ? \u002F* :q ?9 */, ('$s?' IS NOT NULL) AS [c:d], @y -- @z",
        "SELECT @a1, @a2, @a3, @a4, @a5, @a6, @a7, @a8, @a9, @a10, @a3, ?",
    };

    [Theory]
    [MemberData(nameof(SlotLayoutCases))]
    public void ParameterSlots_AreNumberedLikeSqlite(string sql)
    {
        int count = SqliteSlotCount(sql);
        Assert.True(count > 0);
        var values = new long[count];
        for (int i = 0; i < count; i++)
            values[i] = (i + 1) * 11L;

        List<string> expected = QuerySqliteByIndex(sql, values);

        using SatsaviCommand command = _satsavi.CreateCommand(sql);
        for (int i = 0; i < count; i++)
            command.Parameters.Add(new SatsaviParameter(i + 1, values[i]));
        List<string> actual = ReadAll(command);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void RepeatedNamedParameter_IsOneSlot()
    {
        using SatsaviCommand command = _satsavi.CreateCommand("SELECT @x, @x, ?");
        command.Parameters.Add(new SatsaviParameter(1, 5L));
        command.Parameters.Add(new SatsaviParameter(2, 6L));

        Assert.Equal(["5|5|6"], ReadAll(command));
        Assert.Equal(2, SqliteSlotCount("SELECT @x, @x, ?"));
    }

    [Fact]
    public void UnnamedParameters_FillRemainingSlotsInOrder()
    {
        using SatsaviCommand command = _satsavi.CreateCommand("SELECT ?, @name, ?");
        command.Parameters.Add(new SatsaviParameter { Value = 1L });
        command.Parameters.AddWithValue("@name", "n");
        command.Parameters.Add(new SatsaviParameter { Value = 3L });

        Assert.Equal(["1|n|3"], ReadAll(command));
    }

    [Fact]
    public void UnknownNamedParameter_NeverFillsANamedSlot()
    {
        using SatsaviCommand command = _satsavi.CreateCommand("SELECT @a, @b IS NULL");
        command.Parameters.AddWithValue("@unused", 99L);
        command.Parameters.AddWithValue("@a", 1L);

        Assert.Equal(["1|1"], ReadAll(command));
    }

    [Fact]
    public void UnknownNamedParameters_FillAnonymousSlotsInOrder()
    {
        using SatsaviCommand command = _satsavi.CreateCommand("SELECT ?, @named, ?");
        command.Parameters.AddWithValue("@first", 1L);
        command.Parameters.AddWithValue("@named", "n");
        command.Parameters.AddWithValue("@second", 3L);

        Assert.Equal(["1|n|3"], ReadAll(command));
    }

    [Theory]
    [InlineData("SELECT @v, :v")]
    [InlineData("SELECT @a1, @a2, @a3, @a4, @a5, @a6, @a7, @a8, @a9, @v, $v")]
    public void UnprefixedNameMatchingSeveralParameters_ThrowsLikeMicrosoftDataSqlite(string sql)
    {
        Assert.Throws<InvalidOperationException>(() => QuerySqlite(sql, ["v"], [1L]));
        Assert.Throws<InvalidOperationException>(() => QuerySatsavi(sql, ["v"], [1L]));
    }

    [Fact]
    public void ReexecutionAfterClear_DoesNotKeepPreviousBindings()
    {
        using SatsaviCommand command = _satsavi.CreateCommand("SELECT @a IS NULL, @a");
        command.Parameters.AddWithValue("@a", 1L);
        Assert.Equal(["0|1"], ReadAll(command));

        command.Parameters.Clear();
        Assert.Equal(["1|NULL"], ReadAll(command));
    }

    [Fact]
    public void NamedBinding_IsIndependentOfPreparedPlanCache()
    {
        using (SatsaviCommand first = _satsavi.CreateCommand("SELECT @A, @a"))
        {
            first.Parameters.AddWithValue("@a", 1L);
            first.Parameters.AddWithValue("@A", 2L);
            Assert.Equal(["2|1"], ReadAll(first));
        }

        using SatsaviCommand second = _satsavi.CreateCommand("SELECT @a, @a");
        second.Parameters.AddWithValue("@a", 3L);
        Assert.Equal(["3|3"], ReadAll(second));
    }

    [Fact]
    public void CommentLedInsert_BindsNamedParameters()
    {
        using SatsaviCommand command = _satsavi.CreateCommand(
            "\u002F* lead */ INSERT INTO p VALUES (@v, @v, 'c') RETURNING a, b, c");
        command.Parameters.AddWithValue("@v", 8L);

        Assert.Equal(["8|8|c"], ReadAll(command));
    }

    private List<string> QuerySatsavi(string sql, string[] names, object?[] values)
    {
        using SatsaviCommand command = _satsavi.CreateCommand(sql);
        for (int i = 0; i < names.Length; i++)
            command.Parameters.AddWithValue(names[i], values[i]);
        return ReadAll(command);
    }

    private static List<string> ReadAll(SatsaviCommand command)
    {
        var rows = new List<string>();
        using SatsaviDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            var cells = new string[reader.FieldCount];
            for (int i = 0; i < cells.Length; i++)
                cells[i] = Format(reader.GetValue(i));
            rows.Add(string.Join("|", cells));
        }
        return rows;
    }

    private List<string> QuerySqlite(string sql, string[] names, object?[] values)
    {
        using SqliteTransaction transaction = _sqlite.BeginTransaction();
        using SqliteCommand command = _sqlite.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        for (int i = 0; i < names.Length; i++)
            command.Parameters.AddWithValue(names[i], values[i]);
        var rows = new List<string>();
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var cells = new string[reader.FieldCount];
                for (int i = 0; i < cells.Length; i++)
                    cells[i] = Format(reader.IsDBNull(i) ? null : reader.GetValue(i));
                rows.Add(string.Join("|", cells));
            }
        }
        transaction.Rollback();
        return rows;
    }

    private int SqliteSlotCount(string sql)
    {
        sqlite3_stmt statement = PrepareRaw(sql);
        using (statement)
            return raw.sqlite3_bind_parameter_count(statement);
    }

    private List<string> QuerySqliteByIndex(string sql, long[] values)
    {
        sqlite3_stmt statement = PrepareRaw(sql);
        using (statement)
        {
            for (int i = 0; i < values.Length; i++)
                Assert.Equal(raw.SQLITE_OK, raw.sqlite3_bind_int64(statement, i + 1, values[i]));
            var rows = new List<string>();
            while (raw.sqlite3_step(statement) == raw.SQLITE_ROW)
            {
                int columns = raw.sqlite3_column_count(statement);
                var cells = new string[columns];
                for (int i = 0; i < columns; i++)
                {
                    cells[i] = raw.sqlite3_column_type(statement, i) == raw.SQLITE_NULL
                        ? "NULL"
                        : raw.sqlite3_column_int64(statement, i).ToString(CultureInfo.InvariantCulture);
                }
                rows.Add(string.Join("|", cells));
            }
            return rows;
        }
    }

    private sqlite3_stmt PrepareRaw(string sql)
    {
        int rc = raw.sqlite3_prepare_v2(_sqlite.Handle, sql, out sqlite3_stmt statement);
        Assert.Equal(raw.SQLITE_OK, rc);
        return statement;
    }

    private static string Format(object? value) => value switch
    {
        null => "NULL",
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "NULL",
    };
}
