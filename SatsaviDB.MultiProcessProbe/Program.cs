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

        case "wal-checkpoint-preserve-reader":
            using (var connection = DbHelperOpen(dbPath))
            {
                connection.ExecuteNonQuery("PRAGMA journal_mode=WAL");
                var busy = Convert.ToInt32(connection.ExecuteScalar("PRAGMA wal_checkpoint"));
                return busy == 0 && new FileInfo(dbPath + "-wal").Length > 32 ? 0 : 3;
            }

        case "wal-write-loop" when args.Length >= 3:
            using (var connection = DbHelperOpen(dbPath))
            {
                connection.ExecuteNonQuery("PRAGMA journal_mode=WAL");
                connection.ExecuteNonQuery("PRAGMA wal_autocheckpoint=0");
                File.WriteAllText(args[2], "ready");
                long sequence = 0;
                while (true)
                {
                    int id = 2 + (int)(sequence % 32);
                    connection.ExecuteNonQuery(
                        $"INSERT OR REPLACE INTO items VALUES ({id}, 'commit-{sequence++}')");
                }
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
