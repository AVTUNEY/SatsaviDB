using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils;
using SatsaviDB.Utils.Memory;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests
{
    public class SatsaviParameterPoolTests : IDisposable
    {
        private readonly string _tempDir;
        private SatsaviConnection _db;

        public SatsaviParameterPoolTests()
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
        public void Rent_ReturnsCleanParameter()
        {
            var param = SatsaviParameterPool.Rent();
            Assert.NotNull(param);
            Assert.Equal(string.Empty, param.ParameterName);
            Assert.Null(param.Value);
            Assert.Equal(0, param.ParameterIndex);
            Assert.Equal(SatsaviParameter.TypeKind.None, param.TypedKind);
            SatsaviParameterPool.Return(param);
        }

        [Fact]
        public void RentReturn_ReusesSameObject()
        {
            var param1 = SatsaviParameterPool.Rent();
            var id1 = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(param1);

            param1.ParameterName = "test";
            SatsaviParameterPool.Return(param1);

            var param2 = SatsaviParameterPool.Rent();
            var id2 = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(param2);

            Assert.Equal(id1, id2);
            Assert.Equal(string.Empty, param2.ParameterName);
            SatsaviParameterPool.Return(param2);
        }

        [Fact]
        public void Rent_ResetsStateOnReturn()
        {
            var p1 = SatsaviParameterPool.Rent();
            p1.ParameterName = "TestParam";
            p1.SetInt64(42);
            Assert.Equal("TestParam", p1.ParameterName);

            SatsaviParameterPool.Return(p1);

            var p2 = SatsaviParameterPool.Rent();

            Assert.Equal(string.Empty, p2.ParameterName);
            Assert.Equal(SatsaviParameter.TypeKind.None, p2.TypedKind);
            SatsaviParameterPool.Return(p2);
        }

        [Fact]
        public void MultipleRents_WorkCorrectly()
        {
            var p1 = SatsaviParameterPool.Rent();
            var p2 = SatsaviParameterPool.Rent();
            var p3 = SatsaviParameterPool.Rent();

            p1.ParameterName = "P1";
            p2.ParameterName = "P2";
            p3.ParameterName = "P3";

            Assert.Equal("P1", p1.ParameterName);
            Assert.Equal("P2", p2.ParameterName);
            Assert.Equal("P3", p3.ParameterName);

            SatsaviParameterPool.Return(p1);
            SatsaviParameterPool.Return(p2);
            SatsaviParameterPool.Return(p3);
        }

        [Fact]
        public void Rent_SetInt64()
        {
            var p = SatsaviParameterPool.Rent();
            p.SetInt64(42);
            Assert.Equal(42L, p.TypedI64);
            Assert.Equal(SatsaviParameter.TypeKind.Int64, p.TypedKind);
            SatsaviParameterPool.Return(p);
        }

        [Fact]
        public void Rent_SetDouble()
        {
            var p = SatsaviParameterPool.Rent();
            p.SetDouble(3.14);
            Assert.Equal(3.14, p.TypedR8);
            Assert.Equal(SatsaviParameter.TypeKind.Double, p.TypedKind);
            SatsaviParameterPool.Return(p);
        }

        [Fact]
        public void Rent_SetText()
        {
            var p = SatsaviParameterPool.Rent();
            p.SetText("Hello");
            Assert.Equal("Hello", p.TypedStr);
            Assert.Equal(SatsaviParameter.TypeKind.Text, p.TypedKind);
            SatsaviParameterPool.Return(p);
        }

        [Fact]
        public void Rent_SetBlob()
        {
            var p = SatsaviParameterPool.Rent();
            var data = new byte[] { 1, 2, 3, 4, 5 };
            p.SetBlob(data);
            Assert.Equal(data, p.TypedBlob);
            Assert.Equal(SatsaviParameter.TypeKind.Blob, p.TypedKind);
            SatsaviParameterPool.Return(p);
        }

        [Fact]
        public void ThreadSafe_ConcurrentRentReturn()
        {
            var tasks = new Task[10];

            for (int t = 0; t < 10; t++)
            {
                tasks[t] = Task.Run(() =>
                {
                    for (int i = 0; i < 100; i++)
                    {
                        var param = SatsaviParameterPool.Rent();
                        param.SetInt64(i);
                        SatsaviParameterPool.Return(param);
                    }
                });
            }

            Task.WaitAll(tasks);
            Assert.True(true);
        }

        [Fact(Skip = "Skipped: Allocation benchmarks are sensitive to pool state and prior test execution")]
        public void AllocationBenchmark_PoolVsNew()
        {
            long pool_alloc = 0;
            long new_alloc = 0;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var mem1 = GC.GetTotalMemory(true);
            for (int i = 0; i < 1000; i++)
            {
                var p = SatsaviParameterPool.Rent();
                p.SetInt64(i);
                SatsaviParameterPool.Return(p);
            }
            var mem2 = GC.GetTotalMemory(false);
            pool_alloc = mem2 - mem1;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            mem1 = GC.GetTotalMemory(true);
            for (int i = 0; i < 1000; i++)
            {
                var p = new SatsaviParameter();
                p.SetInt64(i);
            }
            mem2 = GC.GetTotalMemory(false);
            new_alloc = mem2 - mem1;

            Assert.True(pool_alloc < new_alloc,
                $"Pool allocations ({pool_alloc}B) should be < new allocations ({new_alloc}B)");
        }

        [Fact]
        public void RentedParameter_CanBeModified()
        {
            var p = SatsaviParameterPool.Rent();

            p.ParameterName = "MyParam";
            p.SetInt64(100);
            p.ParameterIndex = 1;

            Assert.Equal("MyParam", p.ParameterName);
            Assert.Equal(100L, p.TypedI64);
            Assert.Equal(1, p.ParameterIndex);

            SatsaviParameterPool.Return(p);
        }

        [Fact]
        public void SetNull_WorksCorrectly()
        {
            var p = SatsaviParameterPool.Rent();
            p.ParameterName = "NullParam";
            p.SetNull();

            Assert.Equal(SatsaviParameter.TypeKind.Null, p.TypedKind);
            Assert.Null(p.Value);

            SatsaviParameterPool.Return(p);
        }
    }
}

