using System;
using System.Collections.Generic;

namespace SatsaviDB.Vdbe;

/// <summary>
/// Specification for building a hash table from a cursor.
/// Used by BuildHashTable opcode to construct join hash tables at runtime.
/// </summary>
public class HashJoinSpec
{
    /// <summary>
    /// Cursor ID that provides rows for the hash table.
    /// Must be opened and positioned before use.
    /// </summary>
    public int InnerCursor { get; set; }

    /// <summary>
    /// Register containing the compiled key expression.
    /// BuildHashTable will evaluate this for each row and use the result as the key.
    /// </summary>
    public int KeyExprReg { get; set; }

    /// <summary>
    /// Total number of columns to extract from the inner table.
    /// Used to allocate the values array in RowData.
    /// </summary>
    public int ValueColumnCount { get; set; }

    /// <summary>
    /// Hash table ID (unique per query execution).
    /// Used to store/retrieve the hash table in VdbeExecutor.
    /// </summary>
    public int HashTableId { get; set; }

    /// <summary>
    /// Estimated number of rows in the inner table (for hash table sizing).
    /// </summary>
    public int EstimatedRows { get; set; } = 10_000;

    public HashJoinSpec()
    {
    }

    public HashJoinSpec(int innerCursor, int keyExprReg, int valueColumnCount, int hashTableId)
    {
        InnerCursor = innerCursor;
        KeyExprReg = keyExprReg;
        ValueColumnCount = valueColumnCount;
        HashTableId = hashTableId;
    }
}
