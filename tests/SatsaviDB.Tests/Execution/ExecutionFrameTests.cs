using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Execution;
using Xunit;
using VdbeProgram = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Tests;

public sealed class ExecutionFrameTests
{
    [Fact]
    public void FunctionArgumentBuffersAreReusedByArity()
    {
        var frame = new ExecutionFrame(new VdbeProgram());

        Assert.Same(frame.RentFunctionArguments(4), frame.RentFunctionArguments(4));
        Assert.Same(frame.RentFunctionArguments(20), frame.RentFunctionArguments(20));

        frame.ReleaseProgramResources();
        Assert.All(frame.FunctionArgumentsBySize, static buffer => Assert.Null(buffer));
        Assert.Null(frame.OversizedFunctionArguments);
    }

    [Fact]
    public void ResultBufferIsReusedAndGrownByTheFrame()
    {
        var frame = new ExecutionFrame(new VdbeProgram());

        var initial = frame.EnsureResultRow(1);
        Assert.Same(initial, frame.EnsureResultRow(1));

        var grown = frame.EnsureResultRow(initial.Length + 1);
        Assert.NotSame(initial, grown);
        Assert.Same(grown, frame.Program.PResultRow);

        frame.ReleaseProgramResources();
    }

    [Fact]
    public void ResetPreservesCursorPayloadCacheInvalidationState()
    {
        var program = new VdbeProgram
        {
            AMem = new Mem[2],
            EVdbeState = VdbeState.Run,
            Pc = 7,
            Rc = 1,
            NChange = 3,
            ZErrMsg = "error",
        };
        var frame = new ExecutionFrame(program)
        {
            HasRowidPayloadCaches = true,
            OnceFlags = [1],
            Permutation = [0],
            LastCompare = 1,
        };

        frame.ResetProgram();

        Assert.True(frame.HasRowidPayloadCaches);
        Assert.Null(frame.OnceFlags);
        Assert.Null(frame.Permutation);
        Assert.Equal(0, frame.LastCompare);
        Assert.Equal(VdbeState.Init, program.EVdbeState);
        Assert.Equal(0, program.Pc);
        Assert.Equal(0, program.Rc);
        Assert.Equal(0, program.NChange);
        Assert.Null(program.ZErrMsg);
    }

    [Fact]
    public void ReleaseReturnsStatementOwnedScratchAndProgramArrays()
    {
        var program = new VdbeProgram
        {
            AMem = new Mem[2],
            AVar = new Mem[1],
            ApCsr = new VdbeCursor[1],
            PResultRow = MemArrayPool.Rent(1),
            EVdbeState = VdbeState.Run,
        };
        var frame = new ExecutionFrame(program)
        {
            SearchKeyBuffer = MemArrayPool.Rent(3),
            Utf8Cache = new(),
            HasRowidPayloadCaches = true,
        };
        frame.RentFunctionArguments(3);
        frame.RentFunctionArguments(18);

        frame.ReleaseProgramResources();

        Assert.Empty(program.AMem);
        Assert.Empty(program.AVar);
        Assert.Empty(program.ApCsr);
        Assert.Null(program.PResultRow);
        Assert.Equal(VdbeState.Halt, program.EVdbeState);
        Assert.Null(frame.SearchKeyBuffer);
        Assert.NotNull(frame.Utf8Cache);
        Assert.Equal(0, frame.Utf8Cache.GetStats().count);
        Assert.False(frame.HasRowidPayloadCaches);
    }
}
