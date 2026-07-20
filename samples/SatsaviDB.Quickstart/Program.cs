using SatsaviDB;

string databasePath = args.Length > 0 ? args[0] : "quickstart.satsavi";

using var connection = new SatsaviConnection(databasePath);
connection.Open();
connection.ExecuteNonQuery(
    "CREATE TABLE IF NOT EXISTS notes(id INTEGER PRIMARY KEY, body TEXT NOT NULL)");

using (var transaction = connection.BeginTransaction())
using (var insert = connection.CreateCommand(
           "INSERT INTO notes(body) VALUES (?1)"))
{
    insert.Parameters.AddWithValue("?1", "Hello from SatsaviDB");
    insert.ExecuteNonQuery();
    transaction.Commit();
}

using var query = connection.CreateCommand(
    "SELECT id, body FROM notes ORDER BY id DESC LIMIT 1");
using var reader = query.ExecuteReader();
if (reader.Read())
    Console.WriteLine($"{reader.GetInt64(0)}: {reader.GetString(1)}");
