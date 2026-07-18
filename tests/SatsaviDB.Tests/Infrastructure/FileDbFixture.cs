using System;
using System.IO;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public class FileDbFixture : IDisposable
{
    private string _tempDir;
    protected SatsaviConnection _conn;

    public FileDbFixture()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public SatsaviConnection Connection => _conn;

    public void Dispose()
    {
        try
        {
            _conn?.Dispose();
        }
        catch { }

        try
        {
            DbHelper.DeleteDirectoryRecursive(_tempDir);
        }
        catch { }
    }
}

public class AsyncFileDbFixture : IAsyncLifetime
{
    private string _tempDir;
    protected SatsaviConnection _conn;

    public SatsaviConnection Connection => _conn;

    public Task InitializeAsync()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try
        {
            _conn?.Dispose();
        }
        catch { }

        try
        {
            DbHelper.DeleteDirectoryRecursive(_tempDir);
        }
        catch { }

        return Task.CompletedTask;
    }
}
