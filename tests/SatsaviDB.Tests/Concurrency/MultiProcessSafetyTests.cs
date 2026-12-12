using System;
using System.Diagnostics;
using System.IO;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class MultiProcessSafetyTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public MultiProcessSafetyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_MultiProcess_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.satsavi");

        using var conn = DbHelper.OpenFile(_dbPath);
        DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, value TEXT)");
        DbHelper.Exec(conn, "INSERT INTO items VALUES (1, 'one')");
    }

    public void Dispose()
    {
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Fact]
    public void SecondProcess_CanOpenDatabaseWhileCurrentProcessHasConnection()
    {
        using var owner = DbHelper.OpenFile(_dbPath);

        var exitCode = RunProbe("open", _dbPath);

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void SecondProcess_CanOpenDatabaseAfterCurrentProcessReleasesIt()
    {
        using (DbHelper.OpenFile(_dbPath))
        {
        }

        var exitCode = RunProbe("open", _dbPath);

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void CurrentProcess_CanOpenDatabaseWhileSecondProcessHasConnection()
    {
        var readyPath = Path.Combine(_tempDir, "ready.txt");
        var stopPath = Path.Combine(_tempDir, "stop.txt");
        using var child = StartProbe("hold", _dbPath, readyPath, stopPath);

        try
        {
            WaitForFile(readyPath, child);

            using var concurrent = DbHelper.OpenFile(_dbPath);
            Assert.Equal("one", DbHelper.Scalar(concurrent, "SELECT value FROM items WHERE id = 1"));
        }
        finally
        {
            File.WriteAllText(stopPath, "stop");
            if (!child.WaitForExit(5000))
                child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void LeavingWal_WhileSecondProcessHasConnection_FailsBusyAndKeepsWal()
    {
        using (var setup = DbHelper.OpenFile(_dbPath))
        {
            Assert.Equal("wal", DbHelper.Scalar(setup, "PRAGMA journal_mode=wal"));
        }

        var readyPath = Path.Combine(_tempDir, "wal-hold-ready.txt");
        var stopPath = Path.Combine(_tempDir, "wal-hold-stop.txt");
        using var child = StartProbe("hold", _dbPath, readyPath, stopPath);
        using var owner = DbHelper.OpenFile(_dbPath);
        owner.BusyTimeout = 0;

        try
        {
            WaitForFile(readyPath, child);
            DbHelper.Exec(owner, "INSERT INTO items VALUES (2, 'two')");

            var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(owner, "PRAGMA journal_mode=delete"));
            Assert.Equal(ResultCode.Busy, error.ResultCode);
            Assert.True(File.Exists(_dbPath + "-wal"));
            Assert.Equal("wal", DbHelper.Scalar(owner, "PRAGMA journal_mode"));
        }
        finally
        {
            File.WriteAllText(stopPath, "stop");
            if (!child.WaitForExit(5000))
                child.Kill(entireProcessTree: true);
        }

        Assert.Equal("delete", DbHelper.Scalar(owner, "PRAGMA journal_mode=delete"));
        Assert.False(File.Exists(_dbPath + "-wal"));
        Assert.Equal("two", DbHelper.Scalar(owner, "SELECT value FROM items WHERE id = 2"));
    }

    [Fact]
    public void RollbackMode_SecondProcessDdlAndUpdates_AreVisibleToOpenConnection()
    {
        using var owner = DbHelper.OpenFile(_dbPath);
        Assert.Equal("delete", DbHelper.Scalar(owner, "PRAGMA journal_mode"));
        Assert.Equal("one", DbHelper.Scalar(owner, "SELECT value FROM items WHERE id = 1"));

        int exitCode = RunProbe("exec", _dbPath,
            "CREATE TABLE extra(x)",
            "INSERT INTO extra VALUES (5)",
            "UPDATE items SET value = 'uno' WHERE id = 1");

        Assert.Equal(0, exitCode);
        Assert.Equal("5", DbHelper.Scalar(owner, "SELECT x FROM extra"));
        Assert.Equal("uno", DbHelper.Scalar(owner, "SELECT value FROM items WHERE id = 1"));
        DbHelper.Exec(owner, "CREATE TABLE IF NOT EXISTS extra(x)");
        DbHelper.Exec(owner, "INSERT INTO extra VALUES (6)");

        Assert.Equal(0, RunProbe("exec", _dbPath, "INSERT INTO extra VALUES (7)"));
        Assert.Equal("18", DbHelper.Scalar(owner, "SELECT sum(x) FROM extra"));
        Assert.Equal("ok", DbHelper.Scalar(owner, "PRAGMA integrity_check"));
        Assert.Equal("2", DbHelper.Scalar(owner, "SELECT count(*) FROM satsavi_master"));
    }

    [Fact]
    public void SecondProcessWriter_BlocksCurrentProcessWriter_ButAllowsReader()
    {
        var readyPath = Path.Combine(_tempDir, "writer-ready.txt");
        var stopPath = Path.Combine(_tempDir, "writer-stop.txt");
        using var child = StartProbe("hold-write", _dbPath, readyPath, stopPath);

        try
        {
            WaitForFile(readyPath, child);
            using var concurrent = DbHelper.OpenFile(_dbPath);

            Assert.Equal("one", DbHelper.Scalar(concurrent, "SELECT value FROM items WHERE id = 1"));
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(concurrent, "BEGIN IMMEDIATE"));
        }
        finally
        {
            File.WriteAllText(stopPath, "stop");
            if (!child.WaitForExit(5000))
                child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void WalCommit_FromSecondProcess_BecomesVisibleToExistingConnection()
    {
        using var existing = DbHelper.OpenFile(_dbPath);
        DbHelper.Exec(existing, "PRAGMA journal_mode=WAL");

        var exitCode = RunProbe("wal-insert", _dbPath);

        Assert.Equal(0, exitCode);
        Assert.True(new FileInfo(_dbPath + "-wal").Length > 32);
        Assert.Equal("two", DbHelper.Scalar(existing, "SELECT value FROM items WHERE id = 2"));
        using (var reopened = DbHelper.OpenFile(_dbPath))
            Assert.Equal("two", DbHelper.Scalar(reopened, "SELECT value FROM items WHERE id = 2"));
    }

    [Fact]
    public void WalCheckpoint_FromSecondProcess_RespectsActiveReader()
    {
        using var owner = DbHelper.OpenFile(_dbPath);
        DbHelper.Exec(owner, "PRAGMA journal_mode=WAL");
        DbHelper.Exec(owner, "INSERT INTO items VALUES (3, 'three')");

        using var command = owner.CreateCommand("SELECT id, value FROM items ORDER BY id");
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());

        Assert.Equal(0, RunProbe("wal-checkpoint-preserve-reader", _dbPath));

        reader.Dispose();
        var checkpoint = DbHelper.Query(owner, "PRAGMA wal_checkpoint");
        Assert.Equal("0", checkpoint[0][0]);
    }

    [Fact]
    public void CurrentProcess_CanOpenDatabaseAfterOwningProcessTerminates()
    {
        var readyPath = Path.Combine(_tempDir, "ready-terminated.txt");
        var stopPath = Path.Combine(_tempDir, "stop-terminated.txt");
        using var child = StartProbe("hold", _dbPath, readyPath, stopPath);

        WaitForFile(readyPath, child);
        child.Kill(entireProcessTree: true);
        Assert.True(child.WaitForExit(5000));

        using var reopened = DbHelper.OpenFile(_dbPath);

        Assert.Equal("one", DbHelper.Scalar(reopened, "SELECT value FROM items WHERE id = 1"));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(35)]
    [InlineData(75)]
    public void HardKill_DuringWalCommitLoop_RecoversIntegrity(int runMilliseconds)
    {
        var readyPath = Path.Combine(_tempDir, $"wal-kill-{runMilliseconds}.ready");
        using var child = StartProbe("wal-write-loop", _dbPath, readyPath);
        WaitForFile(readyPath, child);
        Thread.Sleep(runMilliseconds);
        child.Kill(entireProcessTree: true);
        Assert.True(child.WaitForExit(5000));

        using var recovered = new SatsaviConnection(_dbPath) { VerifyIntegrityOnOpen = true };
        recovered.Open();
        Assert.Equal("one", DbHelper.Scalar(recovered,
            "SELECT value FROM items WHERE id = 1"));
        Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
    }

    [Fact]
    public void SeededProcesses_WritersReadersAndCheckpointsPreserveEveryCommit()
    {
        const int writerCount = 4;
        const int writesPerWriter = 75;
        const int seed = 73021;
        using (var setup = DbHelper.OpenFile(_dbPath))
        {
            DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(setup, "PRAGMA wal_autocheckpoint=0");
        }

        string ready = Path.Combine(_tempDir, "campaign-reader.ready");
        string stop = Path.Combine(_tempDir, "campaign-reader.stop");
        using var reader = StartProbe(
            "wal-read-checkpoint-loop", _dbPath, ready, stop, seed.ToString());
        WaitForFile(ready, reader);

        var writers = new Process[writerCount];
        try
        {
            for (int writer = 0; writer < writerCount; writer++)
            {
                int start = 10_000 + writer * 1_000;
                writers[writer] = StartProbe("wal-insert-range", _dbPath,
                    start.ToString(), writesPerWriter.ToString(), (seed + writer).ToString());
            }
            foreach (var writer in writers)
            {
                Assert.True(writer.WaitForExit(30_000));
                Assert.True(writer.ExitCode == 0,
                    $"Writer probe exited with code {writer.ExitCode}: {writer.StandardError.ReadToEnd()}");
            }
        }
        finally
        {
            File.WriteAllText(stop, "stop");
            if (!reader.WaitForExit(5_000)) reader.Kill(entireProcessTree: true);
            foreach (var writer in writers) writer?.Dispose();
        }

        using var verified = new SatsaviConnection(_dbPath) { VerifyIntegrityOnOpen = true };
        verified.Open();
        Assert.Equal((1 + writerCount * writesPerWriter).ToString(),
            DbHelper.Scalar(verified, "SELECT COUNT(*) FROM items"));
        Assert.Equal("ok", DbHelper.Scalar(verified, "PRAGMA integrity_check"));
    }

    [Fact]
    public void SeededHardKillCampaign_AlwaysReopensWithIntegrity()
    {
        var random = new Random(912_443);
        for (int iteration = 0; iteration < 8; iteration++)
        {
            string ready = Path.Combine(_tempDir, $"seeded-kill-{iteration}.ready");
            using var child = StartProbe("wal-write-loop", _dbPath, ready);
            WaitForFile(ready, child);
            Thread.Sleep(random.Next(1, 80));
            child.Kill(entireProcessTree: true);
            Assert.True(child.WaitForExit(5_000));

            using var recovered = new SatsaviConnection(_dbPath) { VerifyIntegrityOnOpen = true };
            recovered.Open();
            Assert.Equal("one", DbHelper.Scalar(recovered,
                "SELECT value FROM items WHERE id = 1"));
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
        }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("truncate")]
    [InlineData("wal")]
    public void HardKill_AfterAcknowledgedCommits_PreservesExternalLedger(
        string journalMode)
    {
        string receiptsPath = Path.Combine(_tempDir,
            $"{journalMode}-acknowledged.log");
        using (var setup = DbHelper.OpenFile(_dbPath))
        {
            DbHelper.Exec(setup,
                "CREATE TABLE durability_commits(id INTEGER PRIMARY KEY, token TEXT)");
            DbHelper.Exec(setup,
                "CREATE TABLE durability_rows(id INTEGER PRIMARY KEY, commit_id INTEGER, ordinal INTEGER, payload TEXT)");
        }

        var random = new Random(0x5A75 + journalMode.Length);
        for (int iteration = 0; iteration < 5; iteration++)
        {
            int priorReceipts = ReadReceipts(receiptsPath).Length;
            string ready = Path.Combine(_tempDir,
                $"{journalMode}-ack-{iteration}.ready");
            using var child = StartProbe("durability-ack-loop", _dbPath,
                ready, receiptsPath, journalMode, (71_000 + iteration).ToString());
            WaitForFile(ready, child);
            WaitForReceiptCount(receiptsPath, priorReceipts + 1);
            Thread.Sleep(random.Next(0, 12));
            child.Kill(entireProcessTree: true);
            Assert.True(child.WaitForExit(5_000));

            var acknowledged = ReadReceipts(receiptsPath);
            Assert.True(acknowledged.Length > priorReceipts);
            using var recovered = new SatsaviConnection(_dbPath)
            {
                VerifyIntegrityOnOpen = true,
            };
            recovered.Open();
            foreach (var receipt in acknowledged)
            {
                string[] fields = receipt.Split('|');
                Assert.Equal(3, fields.Length);
                int commitId = int.Parse(fields[0]);
                Assert.Equal(fields[1], DbHelper.Scalar(recovered,
                    $"SELECT token FROM durability_commits WHERE id={commitId}"));
                Assert.Equal(fields[2], DbHelper.Scalar(recovered,
                    $"SELECT COUNT(*) FROM durability_rows WHERE commit_id={commitId}"));
            }
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
        }
    }

    private static int RunProbe(params string[] args)
    {
        using var process = StartProbe(args);
        Assert.True(process.WaitForExit(10000));
        return process.ExitCode;
    }

    private static Process StartProbe(params string[] args)
    {
        var probePath = ProbePath();
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(probePath);
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        var process = Process.Start(startInfo);
        Assert.NotNull(process);
        return process;
    }

    private static string ProbePath()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "..",
            "tools",
            "SatsaviDB.MultiProcessProbe",
            "bin",
            configuration,
            "net10.0",
            "SatsaviDB.MultiProcessProbe.dll"));

        Assert.True(File.Exists(path), $"Probe executable not found: {path}");
        return path;
    }

    private static void WaitForFile(string path, Process process)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
                return;
            if (process.HasExited)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Probe exited with code {process.ExitCode} before creating {path}: " +
                    process.StandardError.ReadToEnd());
            }
            Thread.Sleep(25);
        }

        throw new TimeoutException(
            $"Timed out waiting for {path}; probe pid={process.Id}, exited={process.HasExited}");
    }

    private static void WaitForReceiptCount(string path, int expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (ReadReceipts(path).Length >= expected)
                return;
            Thread.Sleep(10);
        }
        throw new TimeoutException(
            $"Timed out waiting for {expected} acknowledged commits in {path}");
    }

    private static string[] ReadReceipts(string path)
    {
        if (!File.Exists(path)) return [];
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
                lines.Add(line);
            return lines
                .Where(static line => line.Count(static c => c == '|') == 2)
                .ToArray();
        }
        catch (IOException)
        {
            return [];
        }
    }
}
