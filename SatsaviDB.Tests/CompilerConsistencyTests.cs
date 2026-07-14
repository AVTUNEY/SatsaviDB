using System.Globalization;
using SatsaviDB;
using SatsaviDB.Compiler;
using SatsaviDB.Vdbe;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CompilerConsistencyTests : IDisposable
{
    private readonly SatsaviConnection _connection = DbHelper.OpenTemporaryFile();

    public CompilerConsistencyTests()
    {
        DbHelper.Exec(_connection,
            "CREATE TABLE consistency_items(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, name TEXT, note TEXT)");
        DbHelper.Exec(_connection, "CREATE INDEX consistency_category_idx ON consistency_items(category)");
        DbHelper.Exec(_connection, "CREATE INDEX consistency_amount_idx ON consistency_items(amount)");
        DbHelper.Exec(_connection, "BEGIN");
        for (var id = 1; id <= 200; id++)
        {
            var note = id % 5 == 0 ? "NULL" : $"'note-{id % 7}'";
            DbHelper.Exec(_connection,
                $"INSERT INTO consistency_items VALUES ({id}, {id % 11}, {(id * 37) % 503}, 'name-{id:D3}', {note})");
        }
        DbHelper.Exec(_connection, "COMMIT");
    }

    public void Dispose() => _connection.Dispose();

    [Fact]
    public void OptimizedAndFallbackCompilers_ProduceIdenticalRows()
    {
        const int seed = 0xC01151;
        var random = new Random(seed);
        for (var iteration = 0; iteration < 150; iteration++)
        {
            var low = random.Next(0, 450);
            var high = random.Next(low, 504);
            var category = random.Next(0, 11);
            var limit = random.Next(1, 30);
            var sql = random.Next(7) switch
            {
                0 => $"SELECT id, name FROM consistency_items WHERE id >= {random.Next(1, 180)} ORDER BY id LIMIT {limit}",
                1 => $"SELECT id, amount FROM consistency_items WHERE category = {category} ORDER BY id",
                2 => $"SELECT id, name FROM consistency_items WHERE amount BETWEEN {low} AND {high} ORDER BY id LIMIT {limit}",
                3 => $"SELECT id, category FROM consistency_items WHERE id IN ({random.Next(1, 50)}, {random.Next(51, 120)}, {random.Next(121, 201)}) ORDER BY id",
                4 => $"SELECT id, note FROM consistency_items WHERE note IS NULL ORDER BY id LIMIT {limit}",
                5 => $"SELECT id, amount FROM consistency_items WHERE amount >= {low} ORDER BY amount, id LIMIT {limit}",
                _ => $"SELECT id, name FROM consistency_items WHERE category = {category} AND amount <= {high} ORDER BY id LIMIT {limit}",
            };

            var optimized = DbHelper.Query(_connection, sql);
            var fallback = ExecuteFallback(sql);
            Assert.True(optimized.SequenceEqual(fallback, RowComparer.Instance),
                $"Compiler mismatch for seed {seed}, iteration {iteration}. SQL: {sql}");
        }
    }

    private List<string[]> ExecuteFallback(string sql)
    {
        var parsed = Assert.IsType<Select>(new Parser(sql).ParseOne());
        var vdbe = new Vdbe.Vdbe { ZSql = sql, Btree = _connection.Btree, Db = _connection };
        var builder = new VdbeBuilder(vdbe);
        PhysicalPlanCompiler.CompileFallback(parsed, builder, _connection.Schema, caseSensitiveLike: _connection.CaseSensitiveLike);
        builder.AddOp0(Opcode.Halt);
        builder.FinalizeProgram();

        using var statement = new SatsaviStatement(vdbe);
        var rows = new List<string[]>();
        while (statement.Step() == StepResult.Row)
        {
            var row = new string[statement.ColumnCount];
            for (var column = 0; column < row.Length; column++)
                row[column] = Format(statement.ColumnValue(column));
            rows.Add(row);
            Assert.True(rows.Count <= 1_000,
                $"Fallback compiler produced an unbounded result. SQL: {sql}");
        }
        return rows;
    }

    private static string Format(object? value) => value switch
    {
        null => "null",
        byte[] => "(blob)",
        double real => real.ToString("G15", CultureInfo.InvariantCulture),
        float real => real.ToString("G15", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "null",
    };

    private sealed class RowComparer : IEqualityComparer<string[]>
    {
        internal static readonly RowComparer Instance = new();
        public bool Equals(string[]? left, string[]? right) =>
            ReferenceEquals(left, right) ||
            left != null && right != null && left.SequenceEqual(right, StringComparer.Ordinal);
        public int GetHashCode(string[] row) => 0;
    }
}
