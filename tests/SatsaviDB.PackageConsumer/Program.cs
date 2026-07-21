using SatsaviDB;

string directory = Path.Combine(
    Path.GetTempPath(), $"SatsaviDB_PackageConsumer_{Guid.NewGuid():N}");
Directory.CreateDirectory(directory);

try
{
    string databasePath = Path.Combine(directory, "consumer.satsavi");

    using (var connection = new SatsaviConnection(databasePath))
    {
        connection.Open();
        connection.ExecuteNonQuery(
            "CREATE TABLE package_rows(id INTEGER PRIMARY KEY, value TEXT NOT NULL, payload BLOB)");

        using var transaction = connection.BeginTransaction();
        using var insert = connection.CreateCommand(
            "INSERT INTO package_rows VALUES (?1, ?2, ?3)");
        insert.Parameters.AddWithValue("?1", 1L);
        insert.Parameters.AddWithValue("?2", "package-only");
        insert.Parameters.AddWithValue("?3", new byte[] { 1, 2, 3, 4 });
        if (insert.ExecuteNonQuery() != 1)
            return 1;
        transaction.Commit();
    }

    using (var reopened = new SatsaviConnection(databasePath))
    {
        reopened.Open();
        using var query = reopened.CreateCommand(
            "SELECT id, value, payload FROM package_rows WHERE id = ?1");
        query.Parameters.AddWithValue("?1", 1L);
        using var reader = query.ExecuteReader();
        if (!reader.Read() || reader.GetInt64(0) != 1 ||
            reader.GetString(1) != "package-only" || reader.GetBlobLength(2) != 4)
        {
            return 2;
        }

        Span<byte> payload = stackalloc byte[4];
        if (reader.GetBytes(2, payload) != payload.Length ||
            !payload.SequenceEqual(new byte[] { 1, 2, 3, 4 }))
        {
            return 3;
        }

        if (reader.Read())
            return 4;
    }

    using (var integrity = new SatsaviConnection(databasePath))
    {
        integrity.Open();
        if (!string.Equals(
                integrity.ExecuteScalar("PRAGMA integrity_check")?.ToString(),
                "ok", StringComparison.OrdinalIgnoreCase))
        {
            return 5;
        }
    }

    Console.WriteLine("SatsaviDB package consumer smoke passed.");
    return 0;
}
finally
{
    try
    {
        Directory.Delete(directory, recursive: true);
    }
    catch
    {
        // A failed cleanup must not hide package compatibility evidence.
    }
}
