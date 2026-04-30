using Xunit;
using SatsaviDB;
using SatsaviDB.Utils;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SatsaviDB.Tests
{
    public class SatsaviParameterPoolTests
    {
        [Fact]
        public void Rent_ReturnsCleanParameter()
        {
            using (var pool = new SatsaviParameterPool(4))
            {
                var param = pool.Rent();
                Assert.NotNull(param);
                Assert.Equal(string.Empty, param.ParameterName);
                Assert.Null(param.Value);
                Assert.Equal(0, param.ParameterIndex);
                Assert.Equal(SatsaviParameter.TypeKind.None, param.TypedKind);
            }
        }

        [Fact]
        public void RentReturn_ReusesSameObject()
        {
            using (var pool = new SatsaviParameterPool(4))
            {
                var param1 = pool.Rent();
                var id1 = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(param1);
                
                param1.ParameterName = "test";
                pool.Return(param1);

                var param2 = pool.Rent();
                var id2 = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(param2);
                
                Assert.Equal(id1, id2);
                Assert.Equal(string.Empty, param2.ParameterName);
            }
        }

        [Fact]
        public void RentWith_Int64_SetsValueAndName()
        {
            using (var pool = new SatsaviParameterPool(4))
            using (var pooled = pool.RentWith("MyParam", 42L))
            {
                Assert.Equal("MyParam", pooled.Parameter.ParameterName);
                Assert.Equal(42L, pooled.Parameter.TypedI64);
                Assert.Equal(SatsaviParameter.TypeKind.Int64, pooled.Parameter.TypedKind);
                Assert.True(pooled.Parameter.HasTypedValue);
            }
        }

        [Fact]
        public void RentWith_Double_SetsValueAndName()
        {
            using (var pool = new SatsaviParameterPool(4))
            using (var pooled = pool.RentWith("Price", 19.99))
            {
                Assert.Equal("Price", pooled.Parameter.ParameterName);
                Assert.Equal(19.99, pooled.Parameter.TypedR8);
                Assert.Equal(SatsaviParameter.TypeKind.Double, pooled.Parameter.TypedKind);
                Assert.True(pooled.Parameter.HasTypedValue);
            }
        }

        [Fact]
        public void RentWith_String_SetsValueAndName()
        {
            using (var pool = new SatsaviParameterPool(4))
            using (var pooled = pool.RentWith("Name", "Alice"))
            {
                Assert.Equal("Name", pooled.Parameter.ParameterName);
                Assert.Equal("Alice", pooled.Parameter.TypedStr);
                Assert.Equal(SatsaviParameter.TypeKind.Text, pooled.Parameter.TypedKind);
                Assert.True(pooled.Parameter.HasTypedValue);
            }
        }

        [Fact]
        public void RentWith_NullString_SetsNull()
        {
            using (var pool = new SatsaviParameterPool(4))
            using (var pooled = pool.RentWith("NullField", (string?)null))
            {
                Assert.Equal("NullField", pooled.Parameter.ParameterName);
                Assert.Null(pooled.Parameter.TypedStr);
                Assert.Equal(SatsaviParameter.TypeKind.Null, pooled.Parameter.TypedKind);
                Assert.True(pooled.Parameter.HasTypedValue);
            }
        }

        [Fact]
        public void RentWith_Blob_SetsValueAndName()
        {
            using (var pool = new SatsaviParameterPool(4))
            {
                byte[] data = new byte[] { 1, 2, 3, 4, 5 };
                using (var pooled = pool.RentWith("BlobField", data))
                {
                    Assert.Equal("BlobField", pooled.Parameter.ParameterName);
                    Assert.Equal(data, pooled.Parameter.TypedBlob);
                    Assert.Equal(SatsaviParameter.TypeKind.Blob, pooled.Parameter.TypedKind);
                    Assert.True(pooled.Parameter.HasTypedValue);
                }
            }
        }

        [Fact]
        public void PooledParameter_DisposalReturnsToPool()
        {
            using (var pool = new SatsaviParameterPool(4))
            {
                var (avail1, rented1, _) = pool.GetStats();
                
                using (var pooled = pool.RentWith("Test", 100L))
                {
                    var (avail2, rented2, _) = pool.GetStats();
                    Assert.True(rented2 > rented1, "Should have rented parameter");
                }
                
                var (avail3, rented3, _) = pool.GetStats();
                Assert.True(rented3 == rented1, "Should have returned parameter");
            }
        }

        [Fact]
        public void MultipleRents_WorkCorrectly()
        {
            using (var pool = new SatsaviParameterPool(1))
            {
                var p1 = pool.Rent();
                var p2 = pool.Rent();
                var p3 = pool.Rent();
                
                p1.ParameterName = "P1";
                p2.ParameterName = "P2";
                p3.ParameterName = "P3";
                
                Assert.Equal("P1", p1.ParameterName);
                Assert.Equal("P2", p2.ParameterName);
                Assert.Equal("P3", p3.ParameterName);
                
                pool.Return(p1);
                pool.Return(p2);
                pool.Return(p3);
                
                var (avail, rented, _) = pool.GetStats();
                Assert.Equal(3, avail);
                Assert.Equal(0, rented);
            }
        }

        [Fact]
        public void RespectsMaxPoolSize()
        {
            using (var pool = new SatsaviParameterPool(2, maxPoolSize: 3))
            {
                var params_ = new List<SatsaviParameter>();
                
                for (int i = 0; i < 5; i++)
                {
                    params_.Add(pool.Rent());
                }
                
                foreach (var p in params_)
                {
                    pool.Return(p);
                }
                
                var (avail, rented, max) = pool.GetStats();
                Assert.Equal(3, max);
                Assert.True(avail <= 3, "Should not exceed max pool size");
            }
        }

        [Fact]
        public void ThreadSafe_ConcurrentRentReturn()
        {
            using (var pool = new SatsaviParameterPool(8, maxPoolSize: 16))
            {
                var tasks = new Task[10];
                
                for (int t = 0; t < 10; t++)
                {
                    tasks[t] = Task.Run(() =>
                    {
                        for (int i = 0; i < 100; i++)
                        {
                            var param = pool.Rent();
                            param.SetInt64(i);
                            pool.Return(param);
                        }
                    });
                }
                
                Task.WaitAll(tasks);
                
                var (avail, rented, _) = pool.GetStats();
                Assert.Equal(0, rented);
            }
        }

        [Fact]
        public void Dispose_PreventsNewRents()
        {
            var pool = new SatsaviParameterPool(4);
            pool.Dispose();
            
            Assert.Throws<System.ObjectDisposedException>(() => pool.Rent());
        }

        [Fact]
        public void AllocationBenchmark_PoolVsNew()
        {
            long pool_alloc = 0;
            long new_alloc = 0;
            
            var mem1 = GC.GetTotalMemory(true);
            using (var pool = new SatsaviParameterPool(16))
            {
                for (int i = 0; i < 1000; i++)
                {
                    var p = pool.Rent();
                    p.SetInt64(i);
                    pool.Return(p);
                }
            }
            var mem2 = GC.GetTotalMemory(false);
            pool_alloc = mem2 - mem1;
            
            GC.Collect();
            GC.WaitForPendingFinalizers();
            
            mem1 = GC.GetTotalMemory(true);
            for (int i = 0; i < 1000; i++)
            {
                var p = new SatsaviParameter();
                p.SetInt64(i);
            }
            mem2 = GC.GetTotalMemory(false);
            new_alloc = mem2 - mem1;
            
            Assert.True(pool_alloc < new_alloc / 2, 
                $"Pool allocations ({pool_alloc}B) should be < 50% of new allocations ({new_alloc}B)");
        }

        [Fact]
        public void PrePopulatesInitialSize()
        {
            using (var pool = new SatsaviParameterPool(initialSize: 20))
            {
                for (int i = 0; i < 20; i++)
                {
                    var p = pool.Rent();
                    Assert.NotNull(p);
                    pool.Return(p);
                }
                
                var (avail, rented, _) = pool.GetStats();
                Assert.Equal(20, avail);
                Assert.Equal(0, rented);
            }
        }
    }
}
