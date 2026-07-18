using System;
using System.Collections.Generic;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Simd;

namespace SatsaviDB.Execution
{
    internal class BatchOperations
    {
        private const int DefaultBatchSize = 16;
        
        public static string[] MemToStringBatch(ReadOnlySpan<byte[]> byteArrays)
        {
            var results = new string[byteArrays.Length];
            
            for (int i = 0; i < byteArrays.Length; i++)
            {
                results[i] = System.Text.Encoding.UTF8.GetString(byteArrays[i]);
            }
            
            return results;
        }

        public static List<int> FilterInt32Rows(
            ReadOnlySpan<int> values,
            int threshold,
            SimdComparisons.ComparisonOp op)
        {
            var matches = new List<int>();
            var indices = SimdComparisons.FilterIndicesInt32(values, threshold, op);
            
            foreach (var idx in indices)
            {
                matches.Add(idx);
            }
            
            return matches;
        }

        public static long SumInt64Column(ReadOnlySpan<long> values)
        {
            return SimdComparisons.SumInt64Batch(values);
        }

        public static int CountMatchingRows(ReadOnlySpan<bool> predicates)
        {
            return SimdComparisons.CountBatch(predicates);
        }

        public static uint[] ComputeKeyHashesBatch(byte[][] keys)
        {
            var hashes = new uint[keys.Length];
            
            for (int i = 0; i < keys.Length; i++)
            {
                hashes[i] = SimdComparisons.BatchHashKey(keys[i]);
            }
            
            return hashes;
        }

        public static int[] CompareRowsBatch(
            ReadOnlySpan<int[]> rows1,
            ReadOnlySpan<int[]> rows2)
        {
            int count = Math.Min(rows1.Length, rows2.Length);
            var results = new int[count];
            
            for (int i = 0; i < count; i++)
            {
                results[i] = SimdComparisons.CompareInt32Arrays(rows1[i], rows2[i]);
            }
            
            return results;
        }
        
        public static int[] CompareMemoryBatch(
            ReadOnlySpan<byte[]> buffers1,
            ReadOnlySpan<byte[]> buffers2)
        {
            int count = Math.Min(buffers1.Length, buffers2.Length);
            var results = new int[count];
            
            for (int i = 0; i < count; i++)
            {
                results[i] = SimdComparisons.CompareMemory(buffers1[i], buffers2[i]);
            }
            
            return results;
        }
        
        public static T[] ProjectColumn<T>(T[][] rows, int columnIndex) where T : struct
        {
            if (rows.Length == 0) return Array.Empty<T>();
            
            var projected = new T[rows.Length];
            
            for (int i = 0; i < rows.Length; i++)
            {
                if (columnIndex < rows[i].Length)
                {
                    projected[i] = rows[i][columnIndex];
                }
            }
            
            return projected;
        }

        public static void FreeBatch<T>(T[] items) where T : IDisposable
        {
            if (items == null) return;
            
            for (int i = 0; i < items.Length; i++)
            {
                items[i]?.Dispose();
            }
        }

        public static bool[] EvaluatePredicateBatch(
            int[] rowIds,
            Func<int, bool> predicate)
        {
            var results = new bool[rowIds.Length];
            
            for (int i = 0; i < rowIds.Length; i++)
            {
                results[i] = predicate(rowIds[i]);
            }
            
            return results;
        }
        
        public static List<T[]> ChunkData<T>(ReadOnlySpan<T> data, int chunkSize = DefaultBatchSize)
        {
            var chunks = new List<T[]>();
            
            for (int i = 0; i < data.Length; i += chunkSize)
            {
                int len = Math.Min(chunkSize, data.Length - i);
                var chunk = new T[len];
                data.Slice(i, len).CopyTo(chunk);
                chunks.Add(chunk);
            }
            
            return chunks;
        }
    }
}
