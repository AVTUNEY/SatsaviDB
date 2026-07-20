using SatsaviDB;

string databasePath = args.Length > 0 ? args[0] : "operations.satsavi";
string backupPath = args.Length > 1 ? args[1] : $"{databasePath}.backup";

using var connection = new SatsaviConnection(databasePath)
{
    VerifyIntegrityOnOpen = true
};
connection.Open();
connection.ExecuteNonQuery(
    "CREATE TABLE IF NOT EXISTS operational_events(id INTEGER PRIMARY KEY, note TEXT)");

connection.BackupDatabase(backupPath);
SatsaviDatabaseHealth health = connection.GetHealthSnapshot();
string integrity = connection.ExecuteScalar("PRAGMA integrity_check")?.ToString()
    ?? "no result";

Console.WriteLine($"Health: {health.Status} ({health.DurabilityMode})");
Console.WriteLine($"Integrity: {integrity}");
Console.WriteLine($"Backup: {Path.GetFullPath(backupPath)}");
