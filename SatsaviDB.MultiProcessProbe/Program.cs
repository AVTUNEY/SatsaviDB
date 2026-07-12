using SatsaviDB;

if (args.Length < 2)
    return 64;

var mode = args[0];
var dbPath = args[1];

try
{
    switch (mode)
    {
        case "open":
            using (DbHelperOpen(dbPath))
            {
                return 0;
            }

        case "hold" when args.Length >= 4:
            using (DbHelperOpen(dbPath))
            {
                File.WriteAllText(args[2], "ready");
                while (!File.Exists(args[3]))
                    Thread.Sleep(25);
                return 0;
            }

        case "hold-write" when args.Length >= 4:
            using (var connection = DbHelperOpen(dbPath))
            {
                connection.ExecuteNonQuery("BEGIN IMMEDIATE");
                File.WriteAllText(args[2], "ready");
                while (!File.Exists(args[3]))
                    Thread.Sleep(25);
                connection.ExecuteNonQuery("ROLLBACK");
                return 0;
            }

        case "wal-insert":
            using (var connection = DbHelperOpen(dbPath))
            {
                connection.ExecuteNonQuery("PRAGMA journal_mode=WAL");
                connection.ExecuteNonQuery("INSERT INTO items VALUES (2, 'two')");
                return 0;
            }

        case "wal-checkpoint-expect-busy":
            using (var connection = DbHelperOpen(dbPath))
            {
                connection.ExecuteNonQuery("PRAGMA journal_mode=WAL");
                var busy = Convert.ToInt32(connection.ExecuteScalar("PRAGMA wal_checkpoint"));
                return busy == 1 ? 0 : 3;
            }

        default:
            return 64;
    }
}
catch (Exception ex) when (ex is SatsaviException or IOException or UnauthorizedAccessException)
{
    return 2;
}

static SatsaviConnection DbHelperOpen(string dbPath)
{
    var conn = new SatsaviConnection(dbPath);
    conn.Open();
    return conn;
}
