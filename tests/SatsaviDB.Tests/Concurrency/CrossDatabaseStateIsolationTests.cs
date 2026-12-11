using System.Buffers;
using System.Text;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CrossDatabaseStateIsolationTests : IDisposable
{
    private const int SeededBufferCount = 64;
    private readonly string _tempDir;

    public CrossDatabaseStateIsolationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Isolation_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch (IOException) { }
    }

    [Fact]
    public void NewMemoryDatabase_DoesNotReadPageBytesLeftInSharedBuffersByAnotherDatabase()
    {
        string dbPath = Path.Combine(_tempDir, "donor.db");
        using (SatsaviConnection donor = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(donor, "CREATE TABLE leaked_users(id INTEGER PRIMARY KEY, name TEXT)");
        }

        byte[] donorPageOne = ReadPageOne(dbPath);
        Assert.Contains("leaked_users", Encoding.ASCII.GetString(donorPageOne));
        SeedSharedBuffers(donorPageOne);

        using var memory = new SatsaviConnection(":memory:");
        memory.Open();

        Assert.Equal("0", DbHelper.Scalar(memory, "SELECT count(*) FROM satsavi_master"));
        DbHelper.Exec(memory, "CREATE TABLE leaked_users(id INTEGER PRIMARY KEY, name TEXT)");
        Assert.Equal("ok", DbHelper.Scalar(memory, "PRAGMA integrity_check"));
    }

    [Fact]
    public void OpenReaderValue_IsNotOverwrittenWhenAnotherConnectionOnTheSameThreadDecodesNullThenText()
    {
        using var first = new SatsaviConnection(":memory:");
        first.Open();
        using var second = new SatsaviConnection(":memory:");
        second.Open();
        DbHelper.Exec(first, "CREATE TABLE a(v TEXT)");
        DbHelper.Exec(first, "INSERT INTO a VALUES ('aa')");
        DbHelper.Exec(second, "CREATE TABLE b(id INTEGER PRIMARY KEY, v TEXT)");
        DbHelper.Exec(second, "INSERT INTO b VALUES (1, 'aa'), (2, NULL), (3, 'zz')");
        for (int i = 0; i < 3; i++)
            Assert.Equal("aa", DbHelper.Scalar(first, "SELECT v FROM a"));

        using SatsaviCommand readerCommand = first.CreateCommand("SELECT v FROM a");
        using SatsaviDataReader reader = readerCommand.ExecuteReader();
        Assert.True(reader.Read());

        using (SatsaviCommand scan = second.CreateCommand("SELECT v FROM b ORDER BY id"))
        using (SatsaviDataReader scanReader = scan.ExecuteReader())
        {
            while (scanReader.Read())
            {
            }
        }

        Assert.Equal("aa", reader.GetString(0));
    }

    private static byte[] ReadPageOne(string path)
    {
        byte[] header = new byte[100];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            stream.ReadExactly(header);
        }

        int pageSize = (header[16] << 8) | header[17];
        if (pageSize == 1)
            pageSize = 65536;
        byte[] page = new byte[pageSize];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            stream.ReadExactly(page);
        }

        return page;
    }

    private static void SeedSharedBuffers(byte[] image)
    {
        byte[][] buffers = new byte[SeededBufferCount][];
        for (int i = 0; i < buffers.Length; i++)
        {
            buffers[i] = ArrayPool<byte>.Shared.Rent(image.Length);
            image.CopyTo(buffers[i], 0);
        }

        for (int i = 0; i < buffers.Length; i++)
            ArrayPool<byte>.Shared.Return(buffers[i]);
    }
}
