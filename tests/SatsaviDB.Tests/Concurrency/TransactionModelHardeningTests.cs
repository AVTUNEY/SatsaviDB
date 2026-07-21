using System.Globalization;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class TransactionModelHardeningTests
{
    [Fact]
    public void RandomizedTransactions_MatchReferenceModel()
    {
        int seed = ReadPositiveEnvironmentInt("SATSAVI_TRANSACTION_SEED", 0x71A5A);
        int steps = ReadPositiveEnvironmentInt("SATSAVI_TRANSACTION_STEPS", 1_500);
        var random = new Random(seed);
        var (connection, tempDirectory) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDirectory, "test.satsavi");

        try
        {
            // Durability is qualified by the dedicated crash/fault suite. This
            // campaign qualifies transaction state and cross-connection
            // visibility, so avoid turning every modeled step into an fsync.
            connection.DurabilityMode = SatsaviDurabilityMode.Off;
            DbHelper.Exec(connection, "CREATE TABLE model_rows(id INTEGER PRIMARY KEY, value INTEGER NOT NULL)");
            using var observer = DbHelper.OpenFile(path);
            var committed = new SortedDictionary<int, int>();
            var visible = Clone(committed);
            var savepoints = new Stack<(string Name, SortedDictionary<int, int> Snapshot)>();
            bool inTransaction = false;
            int nextSavepoint = 0;

            for (int step = 0; step < steps; step++)
            {
                string operation = "";
                try
                {
                    int choice = random.Next(100);
                    if (!inTransaction && choice < 18)
                    {
                        operation = "BEGIN";
                        DbHelper.Exec(connection, operation);
                        visible = Clone(committed);
                        savepoints.Clear();
                        inTransaction = true;
                    }
                    else if (inTransaction && choice < 10)
                    {
                        operation = "COMMIT";
                        DbHelper.Exec(connection, operation);
                        committed = Clone(visible);
                        savepoints.Clear();
                        inTransaction = false;
                    }
                    else if (inTransaction && choice < 18)
                    {
                        operation = "ROLLBACK";
                        DbHelper.Exec(connection, operation);
                        visible = Clone(committed);
                        savepoints.Clear();
                        inTransaction = false;
                    }
                    else if (inTransaction && choice < 25)
                    {
                        string name = $"sp_{nextSavepoint++}";
                        operation = $"SAVEPOINT {name}";
                        DbHelper.Exec(connection, operation);
                        savepoints.Push((name, Clone(visible)));
                    }
                    else if (inTransaction && savepoints.Count > 0 && choice < 31)
                    {
                        var savepoint = savepoints.Peek();
                        operation = $"ROLLBACK TO {savepoint.Name}";
                        DbHelper.Exec(connection, operation);
                        visible = Clone(savepoint.Snapshot);
                    }
                    else if (inTransaction && savepoints.Count > 0 && choice < 37)
                    {
                        var savepoint = savepoints.Pop();
                        operation = $"RELEASE {savepoint.Name}";
                        DbHelper.Exec(connection, operation);
                    }
                    else
                    {
                        ApplyRandomMutation(connection, random, visible, out operation);
                        if (!inTransaction)
                            committed = Clone(visible);
                    }

                    AssertRows(connection, visible, seed, step, operation, "writer");
                    AssertRows(observer, committed, seed, step, operation, "observer");
                }
                catch (Exception exception) when (exception is not Xunit.Sdk.XunitException)
                {
                    throw new Xunit.Sdk.XunitException(
                        $"Transaction model failed for seed {seed}, step {step}, operation: {operation}" +
                        $"{Environment.NewLine}{exception}");
                }
            }

            if (inTransaction)
            {
                DbHelper.Exec(connection, "ROLLBACK");
                visible = Clone(committed);
            }

            connection.Dispose();
            using var reopened = DbHelper.OpenFile(path);
            AssertRows(reopened, committed, seed, steps, "REOPEN", "reopened database");
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDirectory);
        }
    }

    private static void ApplyRandomMutation(
        SatsaviConnection connection,
        Random random,
        SortedDictionary<int, int> model,
        out string operation)
    {
        int id = random.Next(1, 129);
        switch (random.Next(3))
        {
            case 0:
            {
                int value = random.Next(-10_000, 10_001);
                operation = $"INSERT INTO model_rows(id, value) VALUES ({id}, {value}) " +
                            "ON CONFLICT(id) DO UPDATE SET value=excluded.value";
                DbHelper.Exec(connection, operation);
                model[id] = value;
                break;
            }
            case 1:
            {
                int delta = random.Next(-100, 101);
                operation = $"UPDATE model_rows SET value = value + ({delta}) WHERE id = {id}";
                DbHelper.Exec(connection, operation);
                if (model.TryGetValue(id, out int value))
                    model[id] = value + delta;
                break;
            }
            default:
                operation = $"DELETE FROM model_rows WHERE id = {id}";
                DbHelper.Exec(connection, operation);
                model.Remove(id);
                break;
        }
    }

    private static void AssertRows(
        SatsaviConnection connection,
        SortedDictionary<int, int> expected,
        int seed,
        int step,
        string operation,
        string source)
    {
        var actual = DbHelper.Query(connection, "SELECT id, value FROM model_rows ORDER BY id")
            .Select(row => (Id: int.Parse(row[0], CultureInfo.InvariantCulture),
                Value: int.Parse(row[1], CultureInfo.InvariantCulture)))
            .ToArray();
        var wanted = expected.Select(pair => (Id: pair.Key, Value: pair.Value)).ToArray();
        if (!wanted.SequenceEqual(actual))
        {
            throw new Xunit.Sdk.XunitException(
                $"{source} disagreed with the model for seed {seed}, step {step}, operation: {operation}. " +
                $"Expected [{string.Join(", ", wanted)}], actual [{string.Join(", ", actual)}].");
        }
    }

    private static SortedDictionary<int, int> Clone(SortedDictionary<int, int> source) => new(source);

    private static int ReadPositiveEnvironmentInt(string name, int fallback)
    {
        string? text = Environment.GetEnvironmentVariable(name);
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0
            ? value
            : fallback;
    }
}
