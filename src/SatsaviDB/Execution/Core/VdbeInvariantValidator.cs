using System;
using System.Collections.Generic;

namespace SatsaviDB.Execution;

internal static class VdbeInvariantValidator
{
    public static void Validate(Vdbe v)
    {
        if (v == null)
            throw Fail("program is null");

        int effectiveMem = Math.Max(v.NMem, v.AMem.Length > 0 ? v.AMem.Length - 1 : 0);
        ValidateProgram(v.AOp, v.NOp, effectiveMem, v.NCursor, "main", new HashSet<SubProgram>(ReferenceEqualityComparer.Instance));
    }

    private static void ValidateProgram(
        VdbeOp[] ops,
        int nOp,
        int nMem,
        int nCursor,
        string programName,
        HashSet<SubProgram> activeSubPrograms)
    {
        if (nOp < 0)
            throw Fail($"{programName}: negative opcode count");
        if (nMem < 0)
            throw Fail($"{programName}: negative register count");
        if (nCursor < 0)
            throw Fail($"{programName}: negative cursor count");
        if (ops == null)
            throw Fail($"{programName}: opcode array is null");
        if (nOp > ops.Length)
            throw Fail($"{programName}: opcode count {nOp} exceeds opcode array length {ops.Length}");

        int effectiveCursorCount = nCursor;
        for (int pc = 0; pc < nOp; pc++)
        {
            ref readonly var op = ref ops[pc];
            if (!OpcodeCatalog.TryGet(op.Opcode, out var metadata))
                throw Fail($"{programName}[{pc}]: unknown opcode value {(int)op.Opcode}");
            if (metadata.DeclaresCursor)
                effectiveCursorCount = Math.Max(effectiveCursorCount, op.P1 + 1);
        }

        for (int pc = 0; pc < nOp; pc++)
        {
            ref readonly var op = ref ops[pc];
            var metadata = OpcodeCatalog.Get(op.Opcode);
            if (!metadata.Supported)
                throw Fail($"{programName}[{pc}]: unsupported opcode {op.Opcode}");

            ValidateJumpTargets(op, pc, nOp, programName);
            ValidateRegisterOperands(op, pc, nMem, programName);
            ValidateCursorOperands(op, pc, effectiveCursorCount, programName);

            if (op.Opcode == Opcode.Program)
            {
                var sub = op.P4.PProgram;
                if (sub == null)
                    throw Fail($"{programName}[{pc}]: Program opcode has no subprogram");
                ValidateSubProgram(sub, $"{programName}[{pc}].subprogram", activeSubPrograms);
            }
        }
    }

    private static void ValidateSubProgram(SubProgram sub, string programName, HashSet<SubProgram> activeSubPrograms)
    {
        if (!activeSubPrograms.Add(sub))
            throw Fail($"{programName}: recursive subprogram reference");

        try
        {
            ValidateProgram(sub.AOp, sub.NOp, sub.NMem, sub.NCsr, programName, activeSubPrograms);
            if (sub.PNext != null)
                ValidateSubProgram(sub.PNext, $"{programName}.next", activeSubPrograms);
        }
        finally
        {
            activeSubPrograms.Remove(sub);
        }
    }

    private static void ValidateJumpTargets(in VdbeOp op, int pc, int nOp, string programName)
    {
        switch (op.Opcode)
        {
            case Opcode.Goto:
            case Opcode.Gosub:
            case Opcode.Once:
            case Opcode.If:
            case Opcode.IfNot:
            case Opcode.AggSkipsBareColumns:
            case Opcode.IfTriggerIgnoredRow:
            case Opcode.IfNullRow:
            case Opcode.IfPos:
            case Opcode.MustBeInt:
            case Opcode.DecrJumpZero:
            case Opcode.IfNotZero:
            case Opcode.Rewind:
            case Opcode.Last:
            case Opcode.Next:
            case Opcode.Prev:
            case Opcode.Sort:
            case Opcode.SorterNext:
            case Opcode.SorterSort:
            case Opcode.IsNull:
            case Opcode.NotNull:
            case Opcode.IsType:
            case Opcode.Found:
            case Opcode.NotFound:
            case Opcode.NotExists:
            case Opcode.SeekRowid:
            case Opcode.SeekGE:
            case Opcode.SeekGT:
            case Opcode.SeekLT:
            case Opcode.SeekLE:
            case Opcode.IdxGE:
            case Opcode.IdxGT:
            case Opcode.IdxLE:
            case Opcode.IdxLT:
            case Opcode.IndexColumnStringNe:
            case Opcode.EphHas:
            case Opcode.RowSetRead:
            case Opcode.RowidListRead:
            case Opcode.RowSetTest:
            case Opcode.IntSetTest:
            case Opcode.IsNullRowidResult:
            case Opcode.IndexRowidKeyResult:
            case Opcode.IndexRowidResult:
            case Opcode.IndexCoveredResult:
            case Opcode.IdxConflict:
            case Opcode.SorterCheck:
            case Opcode.SorterCheckColumnProduct:
            case Opcode.SorterCompare:
            case Opcode.NeNull:
            case Opcode.EqInt:
            case Opcode.NeInt:
            case Opcode.LtInt:
            case Opcode.LeInt:
            case Opcode.GtInt:
            case Opcode.GeInt:
            case Opcode.GroupAggRewind:
            case Opcode.GroupAggNext:
            case Opcode.RowidJoinGroupRewind:
            case Opcode.RowidJoinGroupNext:
            case Opcode.RowidRangeResult:
            case Opcode.EphTakeNext:
                CheckTarget(op.P2, pc, "P2", nOp, programName);
                break;
            case Opcode.Eq:
            case Opcode.Ne:
            case Opcode.Lt:
            case Opcode.Le:
            case Opcode.Gt:
            case Opcode.Ge:
                CheckTarget(op.P2, pc, "P2", nOp, programName);
                break;
            case Opcode.EphSeekFrom:
                CheckTarget(op.P3, pc, "P3", nOp, programName);
                break;
            case Opcode.Jump:
                CheckTarget(op.P1, pc, "P1", nOp, programName);
                CheckTarget(op.P2, pc, "P2", nOp, programName);
                CheckTarget(op.P3, pc, "P3", nOp, programName);
                break;
        }
    }

    private static void ValidateRegisterOperands(in VdbeOp op, int pc, int nMem, string programName)
    {
        switch (op.Opcode)
        {
            case Opcode.Integer:
            case Opcode.Int64:
            case Opcode.Real:
            case Opcode.String8:
            case Opcode.String:
            case Opcode.Blob:
            case Opcode.SoftNull:
            case Opcode.Variable:
                CheckReg(op.P2, pc, "P2", nMem, programName);
                break;
            case Opcode.Null:
                CheckRegRange(op.P2, op.P3 >= op.P2 ? op.P3 - op.P2 + 1 : 1, pc, "P2..P3", nMem, programName);
                break;
            case Opcode.Copy:
            case Opcode.Move:
                CheckRegRange(op.P1, op.P3 + 1, pc, "P1", nMem, programName);
                CheckRegRange(op.P2, op.P3 + 1, pc, "P2", nMem, programName);
                break;
            case Opcode.SCopy:
            case Opcode.IntCopy:
            case Opcode.Not:
            case Opcode.GetSubtype:
                CheckReg(op.P1, pc, "P1", nMem, programName);
                CheckReg(op.P2, pc, "P2", nMem, programName);
                break;
            case Opcode.Add:
            case Opcode.Subtract:
            case Opcode.Multiply:
            case Opcode.Divide:
            case Opcode.Remainder:
            case Opcode.BitAnd:
            case Opcode.BitOr:
            case Opcode.ShiftLeft:
            case Opcode.ShiftRight:
            case Opcode.Concat:
            case Opcode.And:
            case Opcode.Or:
            case Opcode.ZeroOrNull:
            case Opcode.Eq:
            case Opcode.Ne:
            case Opcode.Lt:
            case Opcode.Le:
            case Opcode.Gt:
            case Opcode.Ge:
            case Opcode.NeNull:
                CheckReg(op.P1, pc, "P1", nMem, programName);
                CheckReg(op.P3, pc, "P3", nMem, programName);
                if (op.Opcode is not (Opcode.Eq or Opcode.Ne or Opcode.Lt or Opcode.Le or Opcode.Gt or Opcode.Ge or Opcode.NeNull))
                    CheckReg(op.P2, pc, "P2", nMem, programName);
                break;
            case Opcode.AddImm:
            case Opcode.Negative:
            case Opcode.AbsValue:
            case Opcode.BitNot:
            case Opcode.MustBeInt:
            case Opcode.RealAffinity:
            case Opcode.If:
            case Opcode.IfNot:
            case Opcode.AggSkipsBareColumns:
            case Opcode.IfPos:
            case Opcode.IfNotZero:
            case Opcode.DecrJumpZero:
            case Opcode.ClrSubtype:
                CheckReg(op.P1, pc, "P1", nMem, programName);
                break;
            case Opcode.ResultRow:
            case Opcode.ResultRow2:
            case Opcode.ResultRow3:
                CheckRegRange(op.P1, op.P2, pc, "P1 result range", nMem, programName);
                break;
            case Opcode.Column:
            case Opcode.FastColumn:
                CheckReg(op.P3, pc, "P3", nMem, programName);
                break;
            case Opcode.Rowid:
            case Opcode.Count:
            case Opcode.RowData:
            case Opcode.IdxRowid:
            case Opcode.EphCount:
            case Opcode.GroupAggLoad:
            case Opcode.RowidJoinGroupLoad:
                CheckReg(op.P2, pc, "P2", nMem, programName);
                break;
            case Opcode.MakeRecord:
                CheckRegRange(op.P1, op.P2, pc, "P1", nMem, programName);
                CheckReg(op.P3, pc, "P3", nMem, programName);
                break;
            case Opcode.PatchRecord:
                CheckReg(op.P2, pc, "P2", nMem, programName);
                CheckReg(op.P3, pc, "P3", nMem, programName);
                break;
            case Opcode.SorterInsert:
                CheckRegRange(op.P2, Math.Max(op.P3, 1), pc, "P2", nMem, programName);
                break;
            case Opcode.SorterData:
            case Opcode.SorterKeys:
                CheckRegRange(op.P2, Math.Max(op.P3, 1), pc, "P2", nMem, programName);
                break;
            case Opcode.WindowRow:
                CheckRegRange(op.P3, WindowRowRegisters.Count, pc, "P3", nMem, programName);
                break;
            case Opcode.WindowFrame:
                CheckRegRange(op.P3, WindowFrameRegisters.Count, pc, "P3", nMem, programName);
                break;
            case Opcode.WindowFrameOffset:
                CheckReg(op.P1, pc, "P1", nMem, programName);
                break;
            case Opcode.WindowAggregate:
                CheckReg(op.P2, pc, "P2", nMem, programName);
                CheckReg(op.P3, pc, "P3", nMem, programName);
                break;
            case Opcode.WindowValue:
            case Opcode.NewRowid:
            case Opcode.EphSeekFrom:
                CheckReg(op.P2, pc, "P2", nMem, programName);
                break;
            case Opcode.FtsScan:
                CheckReg(op.P2, pc, "P2", nMem, programName);
                break;
            case Opcode.RowidListAdd:
                CheckReg(op.P1, pc, "P1", nMem, programName);
                CheckReg(op.P2, pc, "P2", nMem, programName);
                break;
            case Opcode.RowidListRead:
                CheckReg(op.P1, pc, "P1", nMem, programName);
                CheckReg(op.P3, pc, "P3", nMem, programName);
                break;
            case Opcode.Insert:
            case Opcode.InsertInt:
                CheckReg(op.P2, pc, "P2", nMem, programName);
                CheckReg(op.P3, pc, "P3", nMem, programName);
                break;
            case Opcode.Found:
            case Opcode.NotFound:
            case Opcode.NotExists:
            case Opcode.SeekRowid:
            case Opcode.SeekGE:
            case Opcode.SeekGT:
            case Opcode.SeekLT:
            case Opcode.SeekLE:
            case Opcode.IdxGE:
            case Opcode.IdxGT:
            case Opcode.IdxLE:
            case Opcode.IdxLT:
            case Opcode.IdxConflict:
            case Opcode.EphHas:
            case Opcode.EphAdd:
            case Opcode.IntSetTest:
            case Opcode.RowSetTest:
            case Opcode.Filter:
            case Opcode.FilterAdd:
                CheckReg(op.P3, pc, "P3", nMem, programName);
                break;
        }
    }

    private static void ValidateCursorOperands(in VdbeOp op, int pc, int nCursor, string programName)
    {
        switch (op.Opcode)
        {
            case Opcode.OpenRead:
            case Opcode.OpenWrite:
            case Opcode.OpenDup:
            case Opcode.OpenAutoindex:
            case Opcode.OpenEphemeral:
            case Opcode.OpenPseudo:
            case Opcode.ReopenIdx:
            case Opcode.SorterOpen:
            case Opcode.OpenIndex:
            case Opcode.Close:
            case Opcode.Rewind:
            case Opcode.Last:
            case Opcode.Next:
            case Opcode.Prev:
            case Opcode.Sort:
            case Opcode.SorterSort:
            case Opcode.SorterNext:
            case Opcode.IfEmpty:
            case Opcode.IfNullRow:
            case Opcode.IfNotOpen:
            case Opcode.Column:
            case Opcode.FastColumn:
            case Opcode.RowData:
            case Opcode.Rowid:
            case Opcode.NullRow:
            case Opcode.Insert:
            case Opcode.InsertInt:
            case Opcode.Delete:
            case Opcode.RowCell:
            case Opcode.NewRowid:
            case Opcode.Count:
            case Opcode.IdxInsert:
            case Opcode.IdxDelete:
            case Opcode.IdxRowid:
            case Opcode.IdxLE:
            case Opcode.IdxGT:
            case Opcode.IdxLT:
            case Opcode.IdxGE:
            case Opcode.SorterCheck:
            case Opcode.SorterCheckColumnProduct:
            case Opcode.SorterInsert:
            case Opcode.SorterData:
            case Opcode.SorterKeys:
            case Opcode.SorterRow:
            case Opcode.WindowRow:
            case Opcode.WindowFrame:
            case Opcode.WindowAggregate:
            case Opcode.WindowValue:
            case Opcode.SorterCompare:
            case Opcode.SeekLT:
            case Opcode.SeekLE:
            case Opcode.SeekGE:
            case Opcode.SeekGT:
            case Opcode.SeekRowid:
            case Opcode.NotExists:
            case Opcode.NotFound:
            case Opcode.Found:
            case Opcode.EphTakeNext:
            case Opcode.EphSeekFrom:
            case Opcode.EphCount:
            case Opcode.EphClear:
            case Opcode.ResetSorter:
            case Opcode.RTreeFilter:
            case Opcode.FtsScan:
            case Opcode.PatchRecord:
                CheckCursor(op.P1, pc, "P1", nCursor, programName);
                break;
        }
    }

    private static void CheckTarget(int target, int pc, string operand, int nOp, string programName)
    {
        if (target < 0 || target > nOp)
            throw Fail($"{programName}[{pc}]: invalid jump target {operand}={target}");
    }

    private static void CheckReg(int reg, int pc, string operand, int nMem, string programName)
    {
        if (reg <= 0 || reg > nMem)
            throw Fail($"{programName}[{pc}]: invalid register {operand}={reg}");
    }

    private static void CheckRegRange(int firstReg, int count, int pc, string operand, int nMem, string programName)
    {
        if (count <= 0)
            throw Fail($"{programName}[{pc}]: invalid register range {operand} count={count}");
        if (firstReg <= 0 || firstReg > nMem || firstReg + count - 1 > nMem)
            throw Fail($"{programName}[{pc}]: invalid register range {operand}={firstReg} count={count}");
    }

    private static void CheckCursor(int cursor, int pc, string operand, int nCursor, string programName)
    {
        if (cursor < 0 || cursor >= nCursor)
            throw Fail($"{programName}[{pc}]: invalid cursor {operand}={cursor}");
    }

    private static SatsaviException Fail(string message)
        => new($"VDBE invariant validation failure: {message}");
}
