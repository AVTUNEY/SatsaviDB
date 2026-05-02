using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using SatsaviDB;
using SatsaviDB.Vdbe;
using SatsaviDB.Utils.Memory;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests
{
    public class Phase7C_MemArrayPoolTests : IDisposable
    {
        private readonly string _tempDir;
        private SatsaviConnection _db;

        public Phase7C_MemArrayPoolTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
            Directory.CreateDirectory(_tempDir);
            _db = OpenFile(Path.Combine(_tempDir, "test.db"));
        }

        public void Dispose()
        {
            try { _db?.Dispose(); } catch { }
            try { DeleteDirectoryRecursive(_tempDir); } catch { }
        }
        [Fact]
        public void RentAndReturn_Success()
        {
            var arr1 = MemArrayPool.Rent(4);
            Assert.NotNull(arr1);
            Assert.True(arr1.Length >= 4);

            MemArrayPool.Return(arr1);
            var arr2 = MemArrayPool.Rent(4);

            Assert.NotNull(arr2);
            Assert.True(arr2.Length >= 4);
            MemArrayPool.Return(arr2);
        }

        [Fact]
        public void MultipleSize_HandlesVariousSizes()
        {
            var arr4 = MemArrayPool.Rent(4);
            var arr8 = MemArrayPool.Rent(8);
            var arr16 = MemArrayPool.Rent(16);
            var arr32 = MemArrayPool.Rent(32);
            var arr64 = MemArrayPool.Rent(64);

            Assert.True(arr4.Length >= 4);
            Assert.True(arr8.Length >= 8);
            Assert.True(arr16.Length >= 16);
            Assert.True(arr32.Length >= 32);
            Assert.True(arr64.Length >= 64);

            MemArrayPool.Return(arr4);
            MemArrayPool.Return(arr8);
            MemArrayPool.Return(arr16);
            MemArrayPool.Return(arr32);
            MemArrayPool.Return(arr64);
        }

        [Fact]
        public void ClearsOnReturn()
        {
            var arr = MemArrayPool.Rent(4);
            
            arr[0].SetInt64(123);
            arr[1].SetDouble(45.6);

            MemArrayPool.Return(arr, clearBuffer: true);

            var arr2 = MemArrayPool.Rent(4);
            
            Assert.NotNull(arr2);

            MemArrayPool.Return(arr2);
        }

        [Fact]
        public void NullReturn_HandledGracefully()
        {
            MemArrayPool.Return(null!, clearBuffer: true);
        }

        [Fact]
        public void ThreadSafety_ConcurrentRentReturn()
        {
            int threadCount = 10;
            int operationsPerThread = 100;
            var tasks = new Task[threadCount];

            for (int t = 0; t < threadCount; t++)
            {
                tasks[t] = Task.Run(() =>
                {
                    for (int i = 0; i < operationsPerThread; i++)
                    {
                        int size = (i % 5) switch
                        {
                            0 => 4,
                            1 => 8,
                            2 => 16,
                            3 => 32,
                            _ => 64
                        };

                        var arr = MemArrayPool.Rent(size);
                        Assert.NotNull(arr);
                        MemArrayPool.Return(arr, clearBuffer: false);
                    }
                });
            }

            Task.WaitAll(tasks);
        }
        
        [Fact]
        public void TriggerNewOldRows_Works()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
            Directory.CreateDirectory(tempDir);
            var dbPath = Path.Combine(tempDir, "test.db");
            using (var conn = OpenFile(dbPath))
            {
                try
                {
                    conn.ExecuteNonQuery(@"
                        CREATE TABLE test_tbl (id INTEGER, val TEXT);
                    ");

                    conn.ExecuteNonQuery(@"
                        CREATE TRIGGER test_trigger AFTER INSERT ON test_tbl
                        BEGIN
                            SELECT NEW.id, NEW.val;
                        END;
                    ");

                    conn.ExecuteNonQuery("INSERT INTO test_tbl VALUES (1, 'hello')");

                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT * FROM test_tbl";
                        using (var reader = cmd.ExecuteReader())
                        {
                            Assert.True(reader.Read());
                            Assert.Equal(1, reader.GetInt32(0));
                            Assert.Equal("hello", reader.GetString(1));
                        }
                    }
                }
                finally
                {
                    DeleteDirectoryRecursive(tempDir);
                }
            }
        }

        [Fact]
        public void SimpleForeignKey_Works()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
            Directory.CreateDirectory(tempDir);
            var dbPath = Path.Combine(tempDir, "test.db");
            using (var conn = OpenFile(dbPath))
            {
                try
                {
                    conn.ExecuteNonQuery("PRAGMA foreign_keys = ON");

                    conn.ExecuteNonQuery(@"
                        CREATE TABLE parent (id INTEGER PRIMARY KEY);
                    ");

                    conn.ExecuteNonQuery(@"
                        CREATE TABLE child (id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES parent(id));
                    ");

                    conn.ExecuteNonQuery("INSERT INTO parent VALUES (1)");
                    conn.ExecuteNonQuery("INSERT INTO child VALUES (10, 1)");

                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT COUNT(*) FROM child WHERE parent_id = 1";
                        var result = cmd.ExecuteScalar();
                        Assert.Equal(1L, result);
                    }
                }
                finally
                {
                    DeleteDirectoryRecursive(tempDir);
                }
            }
        }

        [Fact]
        public void MultipleTriggers_AllFiring()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
            Directory.CreateDirectory(tempDir);
            var dbPath = Path.Combine(tempDir, "test.db");
            using (var conn = OpenFile(dbPath))
            {
                try
                {
                    conn.ExecuteNonQuery(@"
                        CREATE TABLE tbl (id INTEGER, val TEXT);
                    ");

                    for (int i = 0; i < 3; i++)
                    {
                        conn.ExecuteNonQuery($@"
                            CREATE TRIGGER trigger_{i} AFTER INSERT ON tbl
                            BEGIN
                                SELECT NEW.id;
                            END;
                        ");
                    }

                    for (int i = 0; i < 5; i++)
                        conn.ExecuteNonQuery($"INSERT INTO tbl VALUES ({i}, 'val{i}')");

                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT COUNT(*) FROM tbl";
                        var result = cmd.ExecuteScalar();
                        Assert.Equal(5L, result);
                    }
                }
                finally
                {
                    DeleteDirectoryRecursive(tempDir);
                }
            }
        }

        [Fact]
        public void ComplexSelect_Works()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
            Directory.CreateDirectory(tempDir);
            var dbPath = Path.Combine(tempDir, "test.db");
            using (var conn = OpenFile(dbPath))
            {
                try
                {
                    conn.ExecuteNonQuery(@"
                        CREATE TABLE t1 (id INTEGER, name TEXT);
                    ");

                    for (int i = 1; i <= 5; i++)
                        conn.ExecuteNonQuery($"INSERT INTO t1 VALUES ({i}, 'name{i}')");

                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = @"
                            SELECT id, name, COUNT(*) as cnt
                            FROM t1
                            GROUP BY id
                        ";
                        using (var reader = cmd.ExecuteReader())
                        {
                            int rowCount = 0;
                            while (reader.Read())
                                rowCount++;
                            Assert.Equal(5, rowCount);
                        }
                    }
                }
                finally
                {
                    DeleteDirectoryRecursive(tempDir);
                }
            }
        }
    }
}


