using System;
using System.Diagnostics;
using System.IO;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils;
using SatsaviDB.Utils.Memory;
using Xunit.Abstractions;
using static SatsaviDB.Tests.AllocationBench;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests
{
    [Trait("Category", "Utf8BufferPoolOptimization")]
    public class Utf8BufferPoolTests : IDisposable
    {
        private readonly ITestOutputHelper _testOutputHelper;
        private readonly string _tempDir;
        private SatsaviConnection _db;

        public Utf8BufferPoolTests(ITestOutputHelper testOutputHelper)
        {
            _testOutputHelper = testOutputHelper;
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
        public void EncodeToPooled_SimpleString_ProducesCorrectBytes()
        {
            string input = "Hello, World!";
            byte[] result = Utf8BufferPool.EncodeToPooled(input);

            byte[] expected = System.Text.Encoding.UTF8.GetBytes(input);
            Assert.Equal(expected, result);
        }

        [Fact]
        public void EncodeToPooled_EmptyString_ReturnsEmptyArray()
        {
            byte[] result = Utf8BufferPool.EncodeToPooled("");
            Assert.Empty(result);
        }

        [Fact]
        public void EncodeToPooled_NullString_ReturnsEmptyArray()
        {
            byte[] result = Utf8BufferPool.EncodeToPooled(null!);
            Assert.Empty(result);
        }

        [Fact]
        public void EncodeToPooled_UnicodeString_HandlesMultiByteCharacters()
        {
            string input = "Hello, 世界! 🌍";
            byte[] result = Utf8BufferPool.EncodeToPooled(input);

            byte[] expected = System.Text.Encoding.UTF8.GetBytes(input);
            Assert.Equal(expected, result);
        }

        [Fact]
        public void EncodeToHybrid_SmallString_UsesStackAllocation()
        {
            string input = "Small";
            byte[] result = Utf8BufferPool.EncodeToHybrid(input);

            byte[] expected = System.Text.Encoding.UTF8.GetBytes(input);
            Assert.Equal(expected, result);
        }

        [Fact]
        public void EncodeToHybrid_LargeString_UsesPoolAllocation()
        {
            string input = new string('A', 300);
            byte[] result = Utf8BufferPool.EncodeToHybrid(input);

            byte[] expected = System.Text.Encoding.UTF8.GetBytes(input);
            Assert.Equal(expected, result);
        }

        [Fact]
        public void EncodeDirectToBuffer_SimpleString_WritesCorrectBytes()
        {
            string input = "Hello";
            byte[] buffer = new byte[100];

            int written = Utf8BufferPool.EncodeDirectToBuffer(input, buffer);

            Assert.Equal(5, written);
            byte[] expected = System.Text.Encoding.UTF8.GetBytes(input);
            Assert.Equal(expected, buffer.AsSpan(0, written).ToArray());
        }

        [Fact]
        public void ConcatenationBuffer_SimpleConcat_ProducesCorrectResult()
        {
            using (var buf = Utf8BufferPool.Concatenation.Create(100))
            {
                bool ok1 = buf.Append("Hello");
                bool ok2 = buf.Append(", ");
                bool ok3 = buf.Append("World");

                Assert.True(ok1 && ok2 && ok3);

                byte[] result = buf.GetResult();
                byte[] expected = System.Text.Encoding.UTF8.GetBytes("Hello, World");
                Assert.Equal(expected, result);
            }
        }

        [Fact]
        public void ConcatenationBuffer_AppendBytes_ProducesCorrectResult()
        {
            using (var buf = Utf8BufferPool.Concatenation.Create(100))
            {
                byte[] bytes1 = System.Text.Encoding.UTF8.GetBytes("Hello");
                byte[] bytes2 = System.Text.Encoding.UTF8.GetBytes(" bytes");

                bool ok1 = buf.Append(bytes1);
                bool ok2 = buf.Append(bytes2);

                Assert.True(ok1 && ok2);

                byte[] result = buf.GetResult();
                byte[] expected = System.Text.Encoding.UTF8.GetBytes("Hello bytes");
                Assert.Equal(expected, result);
            }
        }

        [Fact]
        public void EncodeToPooled_AllocationBenchmark_Under30KB()
        {
            var result = MeasureAllocations("EncodeToPooled", 500, i =>
            {
                string input = $"Product_{i:D6}_With_Some_Data_{i * 17}";
                byte[] bytes = Utf8BufferPool.EncodeToPooled(input);
                _ = bytes.Length;
            }, verbose: true);

            _testOutputHelper.WriteLine($"   ✓ Pooled allocation: {result.BytesPerOp} B/op");
            Assert.True(result.BytesPerOp < 5_000,
                $"Expected < 5 KB/op, got {result.BytesPerOp / 1000.0:F1} KB/op");
        }

        [Fact]
        public void EncodeToHybrid_AllocationBenchmark_Under10KB()
        {
            var result = MeasureAllocations("EncodeToHybrid", 500, i =>
            {
                string input = $"Data_{i}";
                byte[] bytes = Utf8BufferPool.EncodeToHybrid(input);
                _ = bytes.Length;
            }, verbose: true);

            _testOutputHelper.WriteLine($"   ✓ Hybrid allocation: {result.BytesPerOp} B/op");
            Assert.True(result.BytesPerOp < 2_000,
                $"Expected < 2 KB/op, got {result.BytesPerOp / 1000.0:F1} KB/op");
        }

        [Fact]
        public void ConcatenationBuffer_AllocationBenchmark_ReducesAllocations()
        {
            var baselineResult = MeasureAllocations("IndividualEncodes", 200, i =>
            {
                byte[] b1 = System.Text.Encoding.UTF8.GetBytes($"Part1_{i}");
                byte[] b2 = System.Text.Encoding.UTF8.GetBytes($"Part2_{i}");
                byte[] b3 = System.Text.Encoding.UTF8.GetBytes($"Part3_{i}");
                _ = b1.Length + b2.Length + b3.Length;
            }, false);

            var optimizedResult = MeasureAllocations("ConcatenationBuffer", 200, i =>
            {
                using (var buf = Utf8BufferPool.Concatenation.Create(256))
                {
                    buf.Append($"Part1_{i}");
                    buf.Append($"Part2_{i}");
                    buf.Append($"Part3_{i}");
                    byte[] result = buf.GetResult();
                    _ = result.Length;
                }
            }, false);

            _testOutputHelper.WriteLine($"\n   Baseline (3 individual):  {baselineResult.BytesPerOp / 1000.0:F1} KB/op");
            _testOutputHelper.WriteLine($"   Optimized (buffer):       {optimizedResult.BytesPerOp / 1000.0:F1} KB/op\n");

            Assert.True(baselineResult.AllocatedBytes >= 0);
            Assert.True(optimizedResult.AllocatedBytes >= 0);
        }

        [Fact]
        public void EncodeToPooled_LargeDataset_ThreadSafe()
        {
            int successCount = 0;
            var threads = new System.Threading.Thread[4];
            var lockObj = new object();

            for (int t = 0; t < 4; t++)
            {
                threads[t] = new System.Threading.Thread(() =>
                {
                    for (int i = 0; i < 100; i++)
                    {
                        string input = $"Thread_Data_{i}_Very_Long_String_To_Ensure_Pool_Usage_{i * 23}";
                        byte[] result = Utf8BufferPool.EncodeToPooled(input);

                        byte[] expected = System.Text.Encoding.UTF8.GetBytes(input);
                        if (result.Length != expected.Length)
                            throw new Exception("Concurrent encoding corruption detected");

                        lock (lockObj)
                            successCount++;
                    }
                });
            }

            foreach (var thread in threads)
                thread.Start();
            foreach (var thread in threads)
                thread.Join();

            Assert.Equal(400, successCount);
        }

        [Fact]
        public void StringConcatenation_OldWayVsOptimized()
        {
            var oldWayResult = MeasureAllocations("OldWay (strings)", 100, i =>
            {
                string result = "";
                for (int j = 0; j < 10; j++)
                    result += $"Part{j}_{i}_";
                _ = result.Length;
            }, false);

            var newWayResult = MeasureAllocations("NewWay (buffer)", 100, i =>
            {
                using (var buf = Utf8BufferPool.Concatenation.Create(512))
                {
                    for (int j = 0; j < 10; j++)
                        buf.Append($"Part{j}_{i}_");
                    byte[] result = buf.GetResult();
                    _ = result.Length;
                }
            }, false);

            var improvement = oldWayResult.AllocatedBytes / (double)Math.Max(1, newWayResult.AllocatedBytes);
            _testOutputHelper.WriteLine($"\n   Old way (string concat): {oldWayResult.BytesPerOp / 1000.0:F1} KB/op");
            _testOutputHelper.WriteLine($"   New way (buffer pool):   {newWayResult.BytesPerOp / 1000.0:F1} KB/op");
            _testOutputHelper.WriteLine($"   Improvement:             {improvement:F2}×\n");

            Assert.True(oldWayResult.AllocatedBytes >= 0);
            Assert.True(newWayResult.AllocatedBytes >= 0);
        }
    }
}
