using System;
using System.Collections.Generic;

namespace SatsaviDB.Execution;


internal class HashJoinSpec
{




    public int InnerCursor { get; set; }





    public int KeyExprReg { get; set; }





    public int ValueColumnCount { get; set; }





    public int HashTableId { get; set; }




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
