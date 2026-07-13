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

        case "wal-insert-range" when args.Length >= 5:
            using (var connection = DbHelperOpen(dbPath))
            {
                connection.BusyTimeout = 250;
                connection.ExecuteNonQuery("PRAGMA journal_mode=WAL");
                connection.ExecuteNonQuery("PRAGMA wal_autocheckpoint=0");
                int start = int.Parse(args[2]);
                int count = int.Parse(args[3]);
                var random = new Random(int.Parse(args[4]));
                for (int offset = 0; offset < count; offset++)
                {
                    int retries = 0;
                    while (true)
                    {
                        try
                        {
                            int id = start + offset;
                            connection.ExecuteNonQuery(
                                $"INSERT INTO items VALUES ({id}, 'worker-{start}-{offset}')");
                            break;
                        }
                        catch (SatsaviException ex) when (
                            ex.SatsaviErrorCode == (int)ResultCode.Busy && retries++ < 500)
                        {
                            Thread.Sleep(random.Next(1, 5));
                        }
                    }
                    if ((offset & 7) == 0) Thread.Sleep(random.Next(0, 3));
                }
                return 0;
            }

        case "wal-read-checkpoint-loop" when args.Length >= 5:
            using (var connection = DbHelperOpen(dbPath))
            {
                connection.BusyTimeout = 100;
                connection.ExecuteNonQuery("PRAGMA journal_mode=WAL");
                var random = new Random(int.Parse(args[4]));
                File.WriteAllText(args[2], "ready");
                while (!File.Exists(args[3]))
                {
                    try
                    {
                        _ = connection.ExecuteScalar("SELECT COUNT(*) FROM items");
                        if (random.Next(4) == 0)
                            _ = connection.ExecuteScalar("PRAGMA wal_checkpoint");
                    }
                    catch (SatsaviException ex) when (ex.SatsaviErrorCode == (int)ResultCode.Busy) { }
                    Thread.Sleep(random.Next(0, 4));
                }
                return 0;
            }

        default:
            return 64;
    }
}
catch (Exception ex) when (ex is SatsaviException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(ex);
    return 2;
}

static SatsaviConnection DbHelperOpen(string dbPath)
{
    for (int attempt = 0; ; attempt++)
    {
        var conn = new SatsaviConnection(dbPath) { BusyTimeout = 250 };
        try
        {
            conn.Open();
            return conn;
        }
        catch (SatsaviException ex) when (
            attempt < 100 && ex.SatsaviErrorCode is (int)ResultCode.Busy or (int)ResultCode.CantOpen)
        {
            conn.Dispose();
            Thread.Sleep(5);
        }
    }
}
