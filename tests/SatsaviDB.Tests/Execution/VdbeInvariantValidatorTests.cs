using SatsaviDB;
using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class VdbeInvariantValidatorTests
{
    [Fact]
    public void Validate_RejectsInvalidJumpTarget()
    {
        var vdbe = NewProgram(nMem: 0, nCursor: 0,
            new VdbeOp { Opcode = Opcode.Goto, P2 = 2 });

        var ex = Assert.Throws<SatsaviException>(() => VdbeInvariantValidator.Validate(vdbe));
        Assert.Contains("invalid jump target", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RejectsInvalidRegisterReference()
    {
        var vdbe = NewProgram(nMem: 1, nCursor: 0,
            new VdbeOp { Opcode = Opcode.Integer, P1 = 7, P2 = 2 });

        var ex = Assert.Throws<SatsaviException>(() => VdbeInvariantValidator.Validate(vdbe));
        Assert.Contains("invalid register", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RejectsInvalidCursorReference()
    {
        var vdbe = NewProgram(nMem: 1, nCursor: 1,
            new VdbeOp { Opcode = Opcode.Rowid, P1 = 1, P2 = 1 });

        var ex = Assert.Throws<SatsaviException>(() => VdbeInvariantValidator.Validate(vdbe));
        Assert.Contains("invalid cursor", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RejectsUnsupportedOpcode()
    {
        var vdbe = NewProgram(nMem: 0, nCursor: 0,
            new VdbeOp { Opcode = Opcode.FtsInsert });

        var ex = Assert.Throws<SatsaviException>(() => VdbeInvariantValidator.Validate(vdbe));
        Assert.Contains("unsupported opcode", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RejectsOuterJoinOpcodeWithoutAHandler()
    {
        var vdbe = NewProgram(nMem: 0, nCursor: 0,
            new VdbeOp { Opcode = Opcode.GetUnmatchedOuterRow });

        var ex = Assert.Throws<SatsaviException>(() => VdbeInvariantValidator.Validate(vdbe));
        Assert.Contains("unsupported opcode", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_ValidatesNestedSubProgram()
    {
        var sub = new SubProgram
        {
            AOp = new[] { new VdbeOp { Opcode = Opcode.Halt } },
            NOp = 1,
            NMem = 0,
            NCsr = 0,
        };
        var vdbe = NewProgram(nMem: 0, nCursor: 0,
            new VdbeOp
            {
                Opcode = Opcode.Program,
                P4Type = P4Type.SubProgram,
                P4 = new P4Union { PProgram = sub },
            });

        VdbeInvariantValidator.Validate(vdbe);
    }

    [Fact]
    public void Validate_RejectsRecursiveSubProgram()
    {
        var sub = new SubProgram { NMem = 0, NCsr = 0 };
        sub.AOp = new[]
        {
            new VdbeOp
            {
                Opcode = Opcode.Program,
                P4Type = P4Type.SubProgram,
                P4 = new P4Union { PProgram = sub },
            }
        };
        sub.NOp = 1;

        var vdbe = NewProgram(nMem: 0, nCursor: 0,
            new VdbeOp
            {
                Opcode = Opcode.Program,
                P4Type = P4Type.SubProgram,
                P4 = new P4Union { PProgram = sub },
            });

        var ex = Assert.Throws<SatsaviException>(() => VdbeInvariantValidator.Validate(vdbe));
        Assert.Contains("recursive subprogram", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static global::SatsaviDB.Execution.Vdbe NewProgram(int nMem, int nCursor, params VdbeOp[] ops)
    {
        return new global::SatsaviDB.Execution.Vdbe
        {
            AOp = ops,
            NOp = ops.Length,
            NMem = nMem,
            NCursor = nCursor,
            AMem = new Mem[Math.Max(nMem + 1, 1)],
            ApCsr = new VdbeCursor[Math.Max(nCursor, 0)],
        };
    }
}
