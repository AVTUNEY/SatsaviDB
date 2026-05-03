using System;
using Xunit;
using SatsaviDB.Utils.Simd;

namespace SatsaviDB.Tests
{
    public class SimdComparisonTests
    {
        [Fact]
        public void CompareInt32Arrays_Equal_ReturnsZero()
        {
            var arr1 = new[] { 1, 2, 3, 4, 5 };
            var arr2 = new[] { 1, 2, 3, 4, 5 };
            
            int result = SimdComparisons.CompareInt32Arrays(arr1, arr2);
            
            Assert.Equal(0, result);
        }

        [Fact]
        public void CompareInt32Arrays_LessThan_ReturnsNegative()
        {
            var arr1 = new[] { 1, 2, 3 };
            var arr2 = new[] { 1, 3, 3 };
            
            int result = SimdComparisons.CompareInt32Arrays(arr1, arr2);
            
            Assert.True(result < 0);
        }

        [Fact]
        public void CompareInt32Arrays_GreaterThan_ReturnsPositive()
        {
            var arr1 = new[] { 1, 4, 3 };
            var arr2 = new[] { 1, 3, 3 };
            
            int result = SimdComparisons.CompareInt32Arrays(arr1, arr2);
            
            Assert.True(result > 0);
        }

        [Fact]
        public void CompareInt32Arrays_DifferentLengths()
        {
            var arr1 = new[] { 1, 2, 3 };
            var arr2 = new[] { 1, 2, 3, 4 };
            
            int result = SimdComparisons.CompareInt32Arrays(arr1, arr2);
            
            Assert.True(result < 0); // shorter array is less
        }

        [Fact]
        public void CompareLongArrays_Equal_ReturnsZero()
        {
            var arr1 = new long[] { 100L, 200L, 300L };
            var arr2 = new long[] { 100L, 200L, 300L };
            
            int result = SimdComparisons.CompareLongArrays(arr1, arr2);
            
            Assert.Equal(0, result);
        }

        [Fact]
        public void CompareMemory_Equal_ReturnsZero()
        {
            var mem1 = new byte[] { 1, 2, 3, 4, 5 };
            var mem2 = new byte[] { 1, 2, 3, 4, 5 };
            
            int result = SimdComparisons.CompareMemory(mem1, mem2);
            
            Assert.Equal(0, result);
        }

        [Fact]
        public void EqualsMemory_Equal_ReturnsTrue()
        {
            var mem1 = new byte[] { 1, 2, 3, 4 };
            var mem2 = new byte[] { 1, 2, 3, 4 };
            
            bool result = SimdComparisons.EqualsMemory(mem1, mem2);
            
            Assert.True(result);
        }

        [Fact]
        public void EqualsMemory_Different_ReturnsFalse()
        {
            var mem1 = new byte[] { 1, 2, 3, 4 };
            var mem2 = new byte[] { 1, 2, 3, 5 };
            
            bool result = SimdComparisons.EqualsMemory(mem1, mem2);
            
            Assert.False(result);
        }

        [Fact]
        public void EqualsMemory_DifferentLength_ReturnsFalse()
        {
            var mem1 = new byte[] { 1, 2, 3 };
            var mem2 = new byte[] { 1, 2, 3, 4 };
            
            bool result = SimdComparisons.EqualsMemory(mem1, mem2);
            
            Assert.False(result);
        }

        [Fact]
        public void CompareInt32Batch_LessThan_ReturnsCorrectMask()
        {
            var values = new[] { 1, 2, 3, 4, 5 };
            
            ulong mask = SimdComparisons.CompareInt32Batch(values, 3, SimdComparisons.ComparisonOp.LessThan);
            
            // Should match indices 0 and 1 (values 1 and 2)
            Assert.Equal(3UL, mask); // binary: 0011
        }

        [Fact]
        public void CompareInt32Batch_Equal_ReturnsCorrectMask()
        {
            var values = new[] { 1, 2, 3, 2, 5 };
            
            ulong mask = SimdComparisons.CompareInt32Batch(values, 2, SimdComparisons.ComparisonOp.Equal);
            
            // Should match indices 1 and 3
            Assert.Equal(10UL, mask); // binary: 01010
        }

        [Fact]
        public void CompareDoubleArrays_Equal_ReturnsZero()
        {
            var arr1 = new double[] { 1.5, 2.5, 3.5 };
            var arr2 = new double[] { 1.5, 2.5, 3.5 };
            
            int result = SimdComparisons.CompareDoubleArrays(arr1, arr2);
            
            Assert.Equal(0, result);
        }

        [Fact]
        public void CompareDoubleArrays_LessThan_ReturnsNegative()
        {
            var arr1 = new double[] { 1.5, 2.5 };
            var arr2 = new double[] { 1.5, 3.5 };
            
            int result = SimdComparisons.CompareDoubleArrays(arr1, arr2);
            
            Assert.True(result < 0);
        }

        [Fact]
        public void FilterIndicesInt32_ReturnsCorrectMatches()
        {
            var values = new[] { 10, 20, 15, 30, 12 };
            
            int[] indices = SimdComparisons.FilterIndicesInt32(values, 25, SimdComparisons.ComparisonOp.LessThan);
            
            // Should match indices with values < 25: 0 (10), 1 (20), 2 (15), 4 (12)
            Array.Sort(indices);
            Assert.Equal(new[] { 0, 1, 2, 4 }, indices);
        }

        [Fact]
        public void SumInt64Batch_CorrectlyComputes()
        {
            var values = new long[] { 10L, 20L, 30L, 40L };
            
            long sum = SimdComparisons.SumInt64Batch(values);
            
            Assert.Equal(100L, sum);
        }

        [Fact]
        public void CountBatch_ReturnsCorrectCount()
        {
            var flags = new[] { true, false, true, true, false };
            
            int count = SimdComparisons.CountBatch(flags);
            
            Assert.Equal(3, count);
        }

        [Fact]
        public void BatchHashKey_ProducesHash()
        {
            var key = new byte[] { 1, 2, 3, 4, 5 };
            
            uint hash = SimdComparisons.BatchHashKey(key);
            
            Assert.NotEqual(0u, hash);
        }

        [Fact]
        public void BatchHashKey_SameKeyProducesSameHash()
        {
            var key1 = new byte[] { 1, 2, 3, 4, 5 };
            var key2 = new byte[] { 1, 2, 3, 4, 5 };
            
            uint hash1 = SimdComparisons.BatchHashKey(key1);
            uint hash2 = SimdComparisons.BatchHashKey(key2);
            
            Assert.Equal(hash1, hash2);
        }

        [Fact]
        public void CompareInt32Arrays_LargeArray_Performance()
        {
            // Test with arrays larger than typical vector size
            var arr1 = new int[1024];
            var arr2 = new int[1024];
            
            // Fill with same values
            for (int i = 0; i < 1024; i++)
            {
                arr1[i] = i;
                arr2[i] = i;
            }
            
            int result = SimdComparisons.CompareInt32Arrays(arr1, arr2);
            
            Assert.Equal(0, result);
        }

        [Fact]
        public void CompareInt32Arrays_EmptyArrays()
        {
            var arr1 = Array.Empty<int>();
            var arr2 = Array.Empty<int>();
            
            int result = SimdComparisons.CompareInt32Arrays(arr1, arr2);
            
            Assert.Equal(0, result);
        }

        [Fact]
        public void CompareInt32Arrays_OneEmpty()
        {
            var arr1 = new[] { 1, 2, 3 };
            var arr2 = Array.Empty<int>();
            
            int result = SimdComparisons.CompareInt32Arrays(arr1, arr2);
            
            Assert.True(result > 0);
        }
    }
}
