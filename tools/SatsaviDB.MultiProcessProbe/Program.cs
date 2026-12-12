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

        case "exec" when args.Length >= 3:
            using (var connection = DbHelperOpen(dbPath))
            {
                for (int i = 2; i < args.Length; i++)
                    connection.ExecuteNonQuery(args[i]);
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

        case "durability-ack-loop" when args.Length >= 6:
            using (var connection = DbHelperOpen(dbPath))
            {
                string journalMode = args[4].ToUpperInvariant();
                int seed = int.Parse(args[5]);
                connection.ExecuteNonQuery($"PRAGMA journal_mode={journalMode}");
                connection.ExecuteNonQuery("PRAGMA synchronous=FULL");
                connection.ExecuteNonQuery("PRAGMA wal_autocheckpoint=0");

                int commitId = Convert.ToInt32(connection.ExecuteScalar(
                    "SELECT COALESCE(MAX(id), 0) + 1 FROM durability_commits"));
                var random = new Random(seed);
                using var receiptFile = new FileStream(args[3], FileMode.Append,
                    FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                using var receipts = new StreamWriter(receiptFile);
                File.WriteAllText(args[2], "ready");

                while (true)
                {
                    string token = $"{seed:x8}-{commitId:x8}";
                    connection.ExecuteNonQuery("BEGIN IMMEDIATE");
                    connection.ExecuteNonQuery(
                        $"INSERT INTO durability_commits VALUES ({commitId}, '{token}')");
                    for (int ordinal = 0; ordinal < 8; ordinal++)
                    {
                        int rowId = checked(commitId * 16 + ordinal);
                        char fill = (char)('a' + ((commitId + ordinal) % 26));
                        string payload = new(fill, 700);
                        connection.ExecuteNonQuery(
                            $"INSERT INTO durability_rows VALUES ({rowId}, {commitId}, {ordinal}, '{payload}')");
                    }
                    connection.ExecuteNonQuery("COMMIT");

                    receipts.WriteLine($"{commitId}|{token}|8");
                    receipts.Flush();
                    receiptFile.Flush(flushToDisk: true);
                    commitId++;
                    if ((commitId & 3) == 0)
                        Thread.Sleep(random.Next(0, 3));
                }
            }

        case "powercut-workload" when args.Length >= 4:
            using (var connection = DbHelperOpen(dbPath))
            {
                string journalMode = args[2].ToUpperInvariant();
                int seed = int.Parse(args[3]);
                connection.ExecuteNonQuery($"PRAGMA journal_mode={journalMode}");
                connection.ExecuteNonQuery("PRAGMA synchronous=FULL");
                connection.ExecuteNonQuery("PRAGMA wal_autocheckpoint=0");
                connection.ExecuteNonQuery(
                    "CREATE TABLE IF NOT EXISTS powercut_commits(id INTEGER PRIMARY KEY, token TEXT)");
                connection.ExecuteNonQuery(
                    "CREATE TABLE IF NOT EXISTS powercut_rows(id INTEGER PRIMARY KEY, commit_id INTEGER, ordinal INTEGER, payload TEXT)");

                int commitId = Convert.ToInt32(connection.ExecuteScalar(
                    "SELECT COALESCE(MAX(id), 0) + 1 FROM powercut_commits"));
                var random = new Random(seed);
                int checkpointInterval = 3 + random.Next(0, 6);
                Console.WriteLine("READY");
                Console.Out.Flush();
                while (true)
                {
                    string token = $"{seed:x8}-{commitId:x8}";
                    connection.ExecuteNonQuery("BEGIN IMMEDIATE");
                    connection.ExecuteNonQuery(
                        $"INSERT INTO powercut_commits VALUES ({commitId}, '{token}')");
                    for (int ordinal = 0; ordinal < 8; ordinal++)
                    {
                        int rowId = checked(commitId * 16 + ordinal);
                        char fill = (char)('a' + ((commitId + ordinal) % 26));
                        string payload = new(fill, 700);
                        connection.ExecuteNonQuery(
                            $"INSERT INTO powercut_rows VALUES ({rowId}, {commitId}, {ordinal}, '{payload}')");
                    }
                    connection.ExecuteNonQuery("COMMIT");
                    Console.WriteLine($"ACK|{commitId}|{token}|8");
                    Console.Out.Flush();
                    if (journalMode == "WAL" && commitId % checkpointInterval == 0)
                    {
                        string checkpointMode = (commitId / checkpointInterval % 3) switch
                        {
                            0 => "PASSIVE",
                            1 => "RESTART",
                            _ => "TRUNCATE",
                        };
                        connection.ExecuteNonQuery($"PRAGMA wal_checkpoint({checkpointMode})");
                    }

                    commitId++;
                    if ((commitId & 3) == 0)
                        Thread.Sleep(random.Next(0, 3));
                }
            }

        case "powercut-verify" when args.Length >= 3:
            using (var connection = DbHelperOpen(dbPath))
            {
                int verified = 0;
                foreach (string receipt in File.ReadLines(args[2]))
                {
                    string[] fields = receipt.Split('|');
                    if (fields.Length != 4 || fields[0] != "ACK") continue;
                    int commitId = int.Parse(fields[1]);
                    string? token = Convert.ToString(connection.ExecuteScalar(
                        $"SELECT token FROM powercut_commits WHERE id={commitId}"));
                    int rows = Convert.ToInt32(connection.ExecuteScalar(
                        $"SELECT COUNT(*) FROM powercut_rows WHERE commit_id={commitId}"));
                    if (token != fields[2] || rows != int.Parse(fields[3]))
                    {
                        Console.Error.WriteLine(
                            $"Missing acknowledged commit {commitId}: token={token}, rows={rows}");
                        return 5;
                    }
                    verified++;
                }
                if (Convert.ToString(connection.ExecuteScalar("PRAGMA integrity_check")) != "ok")
                    return 6;
                Console.WriteLine($"VERIFIED|{verified}");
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
    var deadline = DateTime.UtcNow.AddSeconds(15);
    for (int attempt = 0; ; attempt++)
    {
        var conn = new SatsaviConnection(dbPath) { BusyTimeout = 1_000 };
        try
        {
            conn.Open();
            return conn;
        }
        catch (SatsaviException ex) when (
            DateTime.UtcNow < deadline &&
            ex.SatsaviErrorCode is (int)ResultCode.Busy or (int)ResultCode.CantOpen)
        {
            conn.Dispose();
            Thread.Sleep(Math.Min(50, 5 + attempt));
        }
    }
}
