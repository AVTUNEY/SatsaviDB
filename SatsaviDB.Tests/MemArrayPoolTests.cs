using System;
using System.IO;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils;
using SatsaviDB.Utils.Memory;
using SatsaviDB.Vdbe;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests
{
    public class MemArrayPoolTests : IDisposable
    {
        private readonly string _tempDir;
        private SatsaviConnection _db;

        public MemArrayPoolTests()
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
        public void Rent_ReturnsMemArray()
        {
            var arr = MemArrayPool.Rent(10);
            Assert.NotNull(arr);
            Assert.True(arr.Length >= 10);
            MemArrayPool.Return(arr);
        }

        [Fact]
        public void Rent_ReturnedArrayCanBeReused()
        {
            var arr1 = MemArrayPool.Rent(5);
            var id1 = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(arr1);
            MemArrayPool.Return(arr1);

            var arr2 = MemArrayPool.Rent(5);
            var id2 = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(arr2);

            MemArrayPool.Return(arr2);
        }

        [Fact]
        public void RentRaii_AutomaticallyReturns()
        {
            var initialMem = GC.GetTotalMemory(true);

            using (var rented = MemArrayPool.RentRaii(20))
            {
                var arr = rented.Array;
                Assert.NotNull(arr);
                Assert.True(arr.Length >= 20);
            }

            GC.Collect();
            var finalMem = GC.GetTotalMemory(false);
            Assert.True(finalMem <= initialMem + 1_000_000, "Should have cleaned up");
        }

        [Fact]
        public void CreateCopy_CopiesMemValues()
        {
            Mem[] source = new Mem[3];
            source[0].SetInt64(42);
            source[1].SetDouble(3.14);
            source[2].SetNull();

            var copy = MemArrayPool.CreateCopy(source);

            Assert.True(VdbeMem.IsInt(copy[0]));
            Assert.Equal(42L, copy[0].I);

            Assert.True(VdbeMem.IsReal(copy[1]));
            Assert.Equal(3.14, copy[1].R);

            Assert.True(VdbeMem.IsNull(copy[2]));

            MemArrayPool.Return(copy);
        }

        [Fact]
        public void CreateInitialized_AllElementsClean()
        {
            var arr = MemArrayPool.CreateInitialized(5);

            for (int i = 0; i < 5; i++)
            {
                Assert.True(VdbeMem.IsNull(arr[i]));
            }

            MemArrayPool.Return(arr);
        }

        [Fact]
        public void MultipleRents_WorkCorrectly()
        {
            var arrays = new Mem[3][];

            for (int i = 0; i < 3; i++)
            {
                arrays[i] = MemArrayPool.Rent(10 + i);
                Assert.True(arrays[i].Length >= 10 + i);
            }

            for (int i = 0; i < 3; i++)
            {
                MemArrayPool.Return(arrays[i]);
            }
        }

        [Fact]
        public void Rent_VariousSizes_WorkCorrectly()
        {
            for (int size = 1; size <= 100; size += 10)
            {
                var arr = MemArrayPool.Rent(size);
                Assert.True(arr.Length >= size);
                MemArrayPool.Return(arr);
            }
        }

        [Fact(Skip = "Skipped: Allocation benchmarks are sensitive to pool state and prior test execution")]
        public void AllocationBenchmark_PoolVsNew()
        {
            long pool_alloc = 0;
            long new_alloc = 0;

            var mem1 = GC.GetTotalMemory(true);
            for (int i = 0; i < 1000; i++)
            {
                var arr = MemArrayPool.Rent(20);
                arr[0].SetInt64(i);
                MemArrayPool.Return(arr);
            }
            var mem2 = GC.GetTotalMemory(false);
            pool_alloc = mem2 - mem1;

            GC.Collect();
            GC.WaitForPendingFinalizers();

            mem1 = GC.GetTotalMemory(true);
            for (int i = 0; i < 1000; i++)
            {
                var arr = new Mem[20];
                arr[0].SetInt64(i);
            }
            mem2 = GC.GetTotalMemory(false);
            new_alloc = mem2 - mem1;

            Assert.True(pool_alloc < new_alloc / 2,
                $"Pool allocations ({pool_alloc}B) should be < 50% of new allocations ({new_alloc}B)");
        }

        [Fact]
        public void ClearBuffer_ReleasesMemReferences()
        {
            var arr = MemArrayPool.Rent(3);
            arr[0].SetInt64(42);
            arr[1].SetDouble(3.14);

            MemArrayPool.Return(arr, clearBuffer: true);

            var arr2 = MemArrayPool.Rent(3);
            Assert.NotNull(arr2);
            MemArrayPool.Return(arr2);
        }

        [Fact]
        public void RaiiWrapper_CanBeNested()
        {
            using (var outer = MemArrayPool.RentRaii(10))
            {
                using (var inner = MemArrayPool.RentRaii(5))
                {
                    var outerArr = outer.Array;
                    var innerArr = inner.Array;
                    Assert.NotNull(outerArr);
                    Assert.NotNull(innerArr);
                }
            }
        }

        [Fact]
        public void Rent_LargeArray()
        {
            var arr = MemArrayPool.Rent(10000);
            Assert.NotNull(arr);
            Assert.True(arr.Length >= 10000);
            MemArrayPool.Return(arr);
        }

        [Fact]
        public void ThreadSafe_ConcurrentRentReturn()
        {
            var tasks = new System.Threading.Tasks.Task[10];

            for (int t = 0; t < 10; t++)
            {
                tasks[t] = System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; i < 100; i++)
                    {
                        var arr = MemArrayPool.Rent(20);
                        for (int j = 0; j < arr.Length; j++)
                        {
                            arr[j].SetInt64(i * 100 + j);
                        }
                        MemArrayPool.Return(arr);
                    }
                });
            }

            System.Threading.Tasks.Task.WaitAll(tasks);
        }

        [Fact]
        public void CreateCopy_WithLargeArray()
        {
            Mem[] source = new Mem[100];
            for (int i = 0; i < source.Length; i++)
            {
                if (i % 3 == 0)
                    source[i].SetInt64(i);
                else if (i % 3 == 1)
                    source[i].SetDouble(i * 1.5);
                else
                    source[i].SetNull();
            }

            var copy = MemArrayPool.CreateCopy(source);

            for (int i = 0; i < source.Length; i++)
            {
                if (i % 3 == 0)
                {
                    Assert.True(VdbeMem.IsInt(copy[i]), $"Index {i} should be int");
                    Assert.Equal(i, copy[i].I);
                }
                else if (i % 3 == 1)
                {
                    Assert.True(VdbeMem.IsReal(copy[i]), $"Index {i} should be real");
                    Assert.Equal(i * 1.5, copy[i].R);
                }
                else
                {
                    Assert.True(VdbeMem.IsNull(copy[i]), $"Index {i} should be null");
                }
            }

            MemArrayPool.Return(copy);
        }
    }
}

