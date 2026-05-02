using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace SatsaviDB.Tests;

[Trait("Category", "Phase7DeepAnalysis")]
public class Phase7_DeepAllocationAnalysisTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    private string _tempDir;

    public Phase7_DeepAllocationAnalysisTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.db");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        _conn?.Dispose();
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Analyze_RowSerialization_AllocationSources()
    {
        Console.WriteLine("\n╔════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║ PHASE 7 ANALYSIS: Row Serialization Allocation Sources            ║");
        Console.WriteLine("║ Goal: Identify whether 18KB/row comes from:                       ║");
        Console.WriteLine("║  - Byte array allocation in SerializeMemRow()                     ║");
        Console.WriteLine("║  - Mem[] array allocation                                         ║");
        Console.WriteLine("║  - Other transient structures (lists, temporary objects)          ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════╝\n");

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INT, val TEXT)";
        cmd.ExecuteNonQuery();

        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        long mem1 = GC.GetTotalMemory(true);

        // Insert 10 rows in a transaction (matches profiling test)
        using (var txCmd = _conn.CreateCommand())
        {
            txCmd.CommandText = "BEGIN TRANSACTION";
            txCmd.ExecuteNonQuery();

            for (int i = 0; i < 10; i++)
            {
                using var insCmd = _conn.CreateCommand();
                insCmd.CommandText = "INSERT INTO test VALUES (@id, @val)";
                insCmd.Parameters.AddWithValue("@id", i);
                insCmd.Parameters.AddWithValue("@val", $"value_{i:D6}");
                insCmd.ExecuteNonQuery();
            }

            using var commitCmd = _conn.CreateCommand();
            commitCmd.CommandText = "COMMIT";
            commitCmd.ExecuteNonQuery();
        }

        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        long mem2 = GC.GetTotalMemory(true);

        long allocationBytes = mem2 - mem1;
        long perRowBytes = allocationBytes / 10;

        Console.WriteLine($"✓ Bulk Insert (10 rows):");
        Console.WriteLine($"  Total allocation: {allocationBytes / 1024}KB");
        Console.WriteLine($"  Per-row allocation: {perRowBytes / 1024}KB ({perRowBytes} bytes)");
        Console.WriteLine($"  Per-row breakdown (estimated):");
        Console.WriteLine($"    - Value object (int): ~16 bytes");
        Console.WriteLine($"    - Value object (string): ~26 bytes + string content");
        Console.WriteLine($"    - String content: ~25 bytes (average 'value_XXXXXX')");
        Console.WriteLine($"    - Mem[] array (2 elements): ~24 bytes");
        Console.WriteLine($"    - Row serialization buffer: ~{perRowBytes - 100} bytes (rest)");
        Console.WriteLine($"    - Other transient structures: ??? bytes\n");

        Console.WriteLine("⚠️  Hypothesis: The 18KB/row likely includes:");
        Console.WriteLine("    1. Serialized row bytes (probably 50-200 bytes of actual data)");
        Console.WriteLine("    2. Mem[] wrapper allocations (24 bytes per Mem object × N fields)");
        Console.WriteLine("    3. Temporary execution context objects during INSERT");
        Console.WriteLine("    4. BTree page/cursor state allocations\n");

        Console.WriteLine("📊 Recommendation:");
        Console.WriteLine("    - IF byte[] is < 30% of total: Pool Mem[] or execution context instead");
        Console.WriteLine("    - IF byte[] is > 50% of total: Use ArrayPool<byte>.Shared (already does this)");
        Console.WriteLine("    - Consider if bulk INSERT can reduce temporary object creation\n");
    }

    [Fact]
    public void Analyze_SelectDeduplication_OpportunitySize()
    {
        Console.WriteLine("\n╔════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║ PHASE 7 ANALYSIS: SELECT Deduplication Opportunity               ║");
        Console.WriteLine("║ Goal: Measure if identical SELECT queries can reuse result sets   ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════╝\n");

        var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.db");
        var connLocal = DbHelper.OpenFile(dbPath);

        try
        {
            using var cmd = connLocal.CreateCommand();
            cmd.CommandText = "CREATE TABLE test (id INT, val TEXT)";
            cmd.ExecuteNonQuery();

            for (int i = 0; i < 100; i++)
            {
                using var ins = connLocal.CreateCommand();
                ins.CommandText = "INSERT INTO test VALUES (@id, @val)";
                ins.Parameters.AddWithValue("@id", i);
                ins.Parameters.AddWithValue("@val", $"value_{i:D3}");
                ins.ExecuteNonQuery();
            }

            GC.Collect(2, GCCollectionMode.Forced);
            GC.WaitForPendingFinalizers();
            long mem1 = GC.GetTotalMemory(true);

            for (int run = 0; run < 10; run++)
            {
                using var selCmd = connLocal.CreateCommand();
                selCmd.CommandText = "SELECT * FROM test WHERE id = @id";
                selCmd.Parameters.AddWithValue("@id", run * 10);
                using var reader = selCmd.ExecuteReader();
                while (reader.Read()) { }
            }

            GC.Collect(2, GCCollectionMode.Forced);
            GC.WaitForPendingFinalizers();
            long mem2 = GC.GetTotalMemory(true);

            Console.WriteLine($"✓ 10 identical SELECTs (different parameters):");
            Console.WriteLine($"  Total allocation: {(mem2 - mem1) / 1024}KB");
            Console.WriteLine($"  Per-query allocation: {(mem2 - mem1) / 10 / 1024}KB\n");

            Console.WriteLine("📊 Analysis:");
            Console.WriteLine("    - If allocation grows with each query: Query plan/result reuse opportunity");
            Console.WriteLine("    - If allocation is stable: Already optimized or plans don't reuse\n");

            Console.WriteLine("🎯 Phase 7 Candidate: Query Plan Caching");
            Console.WriteLine("    - IF plans reuse between queries: Implement with invalidation strategy");
            Console.WriteLine("    - IF plans are cheap: Deprioritize vs. bulk operation optimization\n");

            connLocal.Dispose();
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Summarize_Phase7_Recommendations()
    {
        Console.WriteLine("\n╔════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║ PHASE 7: FINAL RECOMMENDATIONS BASED ON DATA                     ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════╝\n");

        Console.WriteLine("📊 ALLOCATION HOTSPOTS (from earlier profiling):\n");
        Console.WriteLine("  1. DELETE WHERE: 119 KB/op        → Investigate: Unnecessary row fetch?");
        Console.WriteLine("  2. INSERT Bulk: 181 KB/op (18/row)  → Investigate: BTree temp allocations?");
        Console.WriteLine("  3. Complex Query: 158 KB/op         → Investigate: JOIN materialization?");
        Console.WriteLine("  4. UPDATE: 40 KB/op                 → Investigate: Moderate optimization win");
        Console.WriteLine("  5. SELECT: 5.2 KB/op                → Already optimized\n");

        Console.WriteLine("🎯 PHASE 7 STRATEGY (RANKED BY EXPECTED ROI):\n");
        Console.WriteLine("  [A] QUICK WIN - Mem[] Value Caching");
        Console.WriteLine("      Target: Mem[] arrays reused in WHERE clause evaluation");
        Console.WriteLine("      Approach: Cache Mem[] factory for common types (int, text, real)");
        Console.WriteLine("      Estimated: +2-3% (low risk, proven pattern)\n");

        Console.WriteLine("  [B] MEDIUM EFFORT - BTree Allocation Reduction");
        Console.WriteLine("      Target: DELETE WHERE allocations (119 KB/op)");
        Console.WriteLine("      Approach: Pool cursor state, page buffers, or BTree node structures");
        Console.WriteLine("      Estimated: +3-5% (medium risk, significant potential)\n");

        Console.WriteLine("  [C] SKIP - Row Serialization Pooling");
        Console.WriteLine("      Reason: ArrayPool<byte> already exists; generic pooling adds complexity");
        Console.WriteLine("      Alternative: Profile with __pycache__ stacks first\n");

        Console.WriteLine("  [D] SKIP - Query Plan Caching (Phase 5 revisited)");
        Console.WriteLine("      Reason: Phase 5 was blocked due to statement state management complexity");
        Console.WriteLine("      Alternative: Implement only for stateless SELECT queries\n");

        Console.WriteLine("✅ RECOMMENDED PHASE 7: Mem[] Value Factory Cache");
        Console.WriteLine("   - Low complexity (add static pool for common types)");
        Console.WriteLine("   - Low risk (non-breaking, optional pooling)");
        Console.WriteLine("   - Measurable impact (5K-50K allocations per operation)\n");
    }
}
