using SatsaviDB;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: SatsaviDB.FixtureGenerator <destination.satsavi>");
    return 2;
}

string destination = Path.GetFullPath(args[0]);
Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
DeleteArtifacts(destination, includeDatabase: true);

using (var connection = new SatsaviConnection(destination))
{
    connection.Open();
    Execute(connection, "PRAGMA journal_mode=WAL");
    Execute(connection, "PRAGMA user_version=10000");
    Execute(connection, "PRAGMA application_id=1396790358");
    Execute(connection, "CREATE TABLE fixture_rows(id INTEGER PRIMARY KEY, value TEXT NOT NULL)");
    Execute(connection, "CREATE INDEX ix_fixture_value ON fixture_rows(value)");
    Execute(connection, "INSERT INTO fixture_rows VALUES(1, 'v1-compatible')");
    connection.Checkpoint(SatsaviCheckpointMode.Truncate);
}

DeleteArtifacts(destination, includeDatabase: false);

Console.WriteLine(destination);
return 0;

static void Execute(SatsaviConnection connection, string sql)
{
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
}

static void DeleteArtifacts(string path, bool includeDatabase)
{
    string[] suffixes =
    {
        "-wal", "-shm", "-shm.writer-lock", "-shm.coord-lock",
        ".lock", ".lock.writer", ".lock.pending", ".writer-owner",
    };
    if (includeDatabase && File.Exists(path)) File.Delete(path);
    foreach (string suffix in suffixes)
    {
        string candidate = path + suffix;
        if (File.Exists(candidate)) File.Delete(candidate);
    }
}
