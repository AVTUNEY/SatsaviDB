using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed class VdbeBuilder
{
    private readonly Vdbe _v;
    private readonly VdbeRegisterPool _regPool;
    private Mem[]? _rentedRegs;
    private int _nReg;
    private readonly List<int> _fixup = new();

    private int[] _aLabel = new int[8];
    private int _nLabel = 1;

    public VdbeBuilder(Vdbe v, VdbeRegisterPool? regPool = null)
    {
        _v = v;
        _regPool = regPool ?? v.RegPool ?? new VdbeRegisterPool();
    }

    public Vdbe Vdbe => _v;

    public int NextCursorSlot => _v.NCursor;

    public int AllocReg(int n = 1)
    {
        int first = _nReg + 1;
        _nReg += n;
        EnsureRegCapacity(_nReg);
        return first;
    }

    private void EnsureRegCapacity(int needed)
    {
        int requiredSize = needed + 1 + 32;
        if (_v.AMem.Length < requiredSize)
        {

            var pooledArr = _regPool.Rent(requiredSize);
            if (_v.AMem.Length > 0)
                _v.AMem.CopyTo(pooledArr, 0);


            for (int i = _v.AMem.Length; i < pooledArr.Length; i++)
                pooledArr[i] = new Mem();


            if (_rentedRegs != null && _rentedRegs.Length > 0)
                _regPool.Return(_rentedRegs);

            _rentedRegs = pooledArr;
            _v.AMem = pooledArr;
        }
        _v.NMem = needed;
    }

    private int GrowOps()
    {
        if (_v.NOp >= _v.AOp.Length)
        {
            int newSize = Math.Max(16, _v.AOp.Length * 2);
            Array.Resize(ref _v.AOp, newSize);
        }
        return _v.NOp++;
    }

    private void TrackOpFeatures(Opcode op)
    {
        if (op == Opcode.OpenEphemeral || op == Opcode.OpenAutoindex)
            _v.HasEphemeralCursors = true;
        else if (op == Opcode.SorterOpen)
            _v.HasSorterCursors = true;
    }

    public int AddOp0(Opcode op)
    {
        TrackOpFeatures(op);
        int addr = GrowOps();
        _v.AOp[addr] = new VdbeOp { Opcode = op };
        return addr;
    }

    public int AddOp1(Opcode op, int p1)
    {
        TrackOpFeatures(op);
        int addr = GrowOps();
        _v.AOp[addr] = new VdbeOp { Opcode = op, P1 = p1 };
        return addr;
    }

    public int AddOp2(Opcode op, int p1, int p2)
    {
        TrackOpFeatures(op);
        int addr = GrowOps();
        _v.AOp[addr] = new VdbeOp { Opcode = op, P1 = p1, P2 = p2 };
        return addr;
    }

    public int AddOp3(Opcode op, int p1, int p2, int p3)
    {
        TrackOpFeatures(op);
        int addr = GrowOps();
        _v.AOp[addr] = new VdbeOp { Opcode = op, P1 = p1, P2 = p2, P3 = p3 };
        return addr;
    }

    public int AddOp4(Opcode op, int p1, int p2, int p3, P4Union p4, P4Type p4type = P4Type.NotUsed)
    {
        TrackOpFeatures(op);
        int addr = GrowOps();
        _v.AOp[addr] = new VdbeOp { Opcode = op, P1 = p1, P2 = p2, P3 = p3, P4 = p4, P4Type = p4type };
        return addr;
    }

    public int AddOp4Int(Opcode op, int p1, int p2, int p3, int p4)
    {
        return AddOp4(op, p1, p2, p3, new P4Union { I = p4 }, P4Type.Int32);
    }

    public int AddOp4Str(Opcode op, int p1, int p2, int p3, string p4)
    {
        return AddOp4(op, p1, p2, p3, new P4Union { Z = p4 }, P4Type.Static);
    }

    public int AddOpReal(int reg, double value)
    {
        return AddOp4(Opcode.Real, 0, reg, 0, new P4Union { R = value }, P4Type.Real);
    }

    private const int UnresolvedLabel = -1;

    public int MakeLabel()
    {
        if (_nLabel >= _aLabel.Length)
            Array.Resize(ref _aLabel, _aLabel.Length * 2);
        _aLabel[_nLabel] = UnresolvedLabel;
        return ~(_nLabel++);
    }

    public void ResolveLabel(int label)
    {
        int idx = ~label;
        _aLabel[idx] = _v.NOp;
    }

    public void FixupLabels()
    {
        for (int i = 0; i < _v.NOp; i++)
        {
            ref VdbeOp op = ref _v.AOp[i];
            if (!IsJumpOp(op.Opcode)) continue;
            if (op.P2 < 0)
                op.P2 = LabelAddress(op.P2, op.Opcode, i);
            if (op.P3 < 0 && !ComparesWithImmediate(op.Opcode))
                op.P3 = LabelAddress(op.P3, op.Opcode, i);
        }
    }

    private int LabelAddress(int label, Opcode opcode, int address)
    {
        int index = ~label;
        if (index >= _nLabel || _aLabel[index] == UnresolvedLabel)
            throw new SatsaviException($"internal error: {opcode} at {address} jumps to an unresolved label", ResultCode.Internal);
        return _aLabel[index];
    }

    private static bool ComparesWithImmediate(Opcode op)
        => op is Opcode.EqInt or Opcode.NeInt or Opcode.LtInt or Opcode.LeInt or Opcode.GtInt or Opcode.GeInt;

    private static bool IsJumpOp(Opcode op) => op switch
    {
        Opcode.Goto => true,
        Opcode.Gosub => true,
        Opcode.Once => true,
        Opcode.If => true,
        Opcode.IfNot => true,
        Opcode.AggSkipsBareColumns => true,
        Opcode.IfTriggerIgnoredRow => true,
        Opcode.IfNullRow => true,
        Opcode.IfPos => true,
        Opcode.MustBeInt => true,
        Opcode.DecrJumpZero => true,
        Opcode.Rewind => true,
        Opcode.Last => true,
        Opcode.Next => true,
        Opcode.Prev => true,
        Opcode.SorterNext => true,
        Opcode.SorterSort => true,
        Opcode.Eq => true,
        Opcode.Ne => true,
        Opcode.Lt => true,
        Opcode.Le => true,
        Opcode.Gt => true,
        Opcode.Ge => true,
        Opcode.Jump => true,
        Opcode.IsNull => true,
        Opcode.NotNull => true,
        Opcode.Found => true,
        Opcode.NotFound => true,
        Opcode.NotExists => true,
        Opcode.SeekRowid => true,
        Opcode.IdxGE => true,
        Opcode.IdxGT => true,
        Opcode.IdxLE => true,
        Opcode.IdxLT => true,
        Opcode.IndexColumnStringNe => true,
        Opcode.SeekGE => true,
        Opcode.SeekGT => true,
        Opcode.SeekLT => true,
        Opcode.SeekLE => true,
        Opcode.EphHas => true,
        Opcode.RowSetTest => true,
        Opcode.RowidListRead => true,
        Opcode.IntSetTest => true,
        Opcode.IsNullRowidResult => true,
        Opcode.IndexRowidKeyResult => true,
        Opcode.IndexRowidResult => true,
        Opcode.IndexCoveredResult => true,
        Opcode.EphSeekFrom => true,
        Opcode.EphTakeNext => true,
        Opcode.IdxConflict => true,
        Opcode.SorterCheck => true,
        Opcode.SorterCheckColumnProduct => true,
        Opcode.NeNull => true,
        Opcode.EqInt => true,
        Opcode.NeInt => true,
        Opcode.LtInt => true,
        Opcode.LeInt => true,
        Opcode.GtInt => true,
        Opcode.GeInt => true,
        Opcode.GroupAggRewind => true,
        Opcode.GroupAggNext => true,
        Opcode.RowidJoinGroupRewind => true,
        Opcode.RowidJoinGroupNext => true,
        Opcode.RowidRangeResult => true,
        _ => false
    };

    public void ChangeToNoop(int addr)
    {
        if (addr < _v.NOp)
            _v.AOp[addr] = new VdbeOp { Opcode = Opcode.Noop };
    }

    public void JumpHere(int addr)
    {
        if (addr >= 0 && addr < _v.NOp)
            _v.AOp[addr].P2 = _v.NOp;
    }

    public ref VdbeOp GetOp(int addr) => ref _v.AOp[addr];

    public int AllocCursor(int nCursor)
    {
        if (_v.ApCsr.Length < nCursor)
        {
            Array.Resize(ref _v.ApCsr, nCursor + 4);
            for (int i = _v.NCursor; i < _v.ApCsr.Length; i++)
                _v.ApCsr[i] = new VdbeCursor();
        }
        _v.NCursor = Math.Max(_v.NCursor, nCursor);
        return nCursor - 1;
    }

    public void SetNumCols(int n)
    {
        _v.NResColumn = (ushort)n;
        _v.AColName = new Mem[n * 2];
        for (int i = 0; i < _v.AColName.Length; i++)
            _v.AColName[i] = new Mem();
    }

    public void SetColName(int col, int nameType, string name)
    {
        if (_v.AColName == null) return;
        int idx = col + nameType * _v.NResColumn;
        if (idx < _v.AColName.Length)
        {
            ref var m = ref _v.AColName[idx];
            var bytes = System.Text.Encoding.UTF8.GetBytes(name);
            m.SetString(bytes, bytes.Length);
        }
    }

    public void FinalizeProgram()
    {
        FixupLabels();

        if (_v.AOp.Length > _v.NOp + 1)
            Array.Resize(ref _v.AOp, _v.NOp);
        VdbeInvariantValidator.Validate(_v);
        _v.EVdbeState = VdbeState.Ready;
    }

    public string Explain()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < _v.NOp; i++)
        {
            ref VdbeOp op = ref _v.AOp[i];
            sb.AppendLine($"{i,4}: {op.Opcode,-20} p1={op.P1} p2={op.P2} p3={op.P3}");
        }
        return sb.ToString();
    }
}
