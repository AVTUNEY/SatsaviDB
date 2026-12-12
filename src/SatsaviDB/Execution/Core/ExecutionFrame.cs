using SatsaviDB.Functions;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed class ExecutionFrame
{
    internal ExecutionFrame(Vdbe program) => Program = program;

    internal Vdbe Program { get; private set; }
    internal readonly SatsaviContext FunctionContext = new();
    internal readonly Mem[]?[] FunctionArgumentsBySize = new Mem[]?[16];
    internal Dictionary<int, Mem[]>? OversizedFunctionArguments;
    internal readonly Dictionary<int, HashJoinTable> HashTables = new();
    internal readonly Dictionary<string, Mem?> ScalarSubqueryCache = new();
    internal readonly Dictionary<string, SatsaviStatement> PreparedStatements = new();
    internal readonly Dictionary<string, TriggerCommandSet> TriggerCommands = new();
    internal Utf8ConversionCache? Utf8Cache;
    internal Mem[]? SearchKeyBuffer;
    internal byte[]? OnceFlags;
    internal int[]? Permutation;
    internal int LastCompare;
    internal bool HasRowidPayloadCaches;

    internal Mem[] Registers => Program.AMem;
    internal VdbeCursor[] Cursors => Program.ApCsr;
    internal Mem[] ResultRow => Program.PResultRow!;

    internal Mem[] RentFunctionArguments(int count)
    {
        if ((uint)count < (uint)FunctionArgumentsBySize.Length)
            return FunctionArgumentsBySize[count] ??= MemArrayPool.Rent(count);

        OversizedFunctionArguments ??= new Dictionary<int, Mem[]>();
        if (!OversizedFunctionArguments.TryGetValue(count, out var buffer))
            OversizedFunctionArguments[count] = buffer = MemArrayPool.Rent(count);
        return buffer;
    }

    internal Mem[] EnsureResultRow(int count)
    {
        if (Program.PResultRow == null || Program.PResultRow.Length < count)
        {
            if (Program.PResultRow != null)
                MemArrayPool.Return(Program.PResultRow);
            Program.PResultRow = MemArrayPool.Rent(count);
        }
        return Program.PResultRow;
    }

    internal void Rebind(Vdbe program)
    {
        ReleaseScratchBuffers();
        Program = program;
        ResetScalarState();
    }

    internal void BeginExecution()
    {
        ScalarSubqueryCache.Clear();
        OnceFlags = null;
        LastCompare = 0;
        Permutation = null;
    }

    internal void ResetProgram()
    {
        var program = Program;
        program.Pc = 0;
        program.Rc = 0;
        program.NChange = 0;
        program.EVdbeState = VdbeState.Init;
        program.ZErrMsg = null;

        for (int i = 0; i < program.ApCsr.Length; i++)
        {
            var cursor = program.ApCsr[i];
            if (program.HasEphemeralCursors)
                cursor?.ReleaseEphemeralRows();
            if (program.HasSorterCursors)
                cursor?.PSorter?.Reset();
        }

        for (int i = 0; i < program.AMem.Length; i++)
            program.AMem[i].ReleaseTransientCollections();

        BeginExecution();
    }

    internal void ReleaseProgramResources()
    {
        var program = Program;
        for (int i = 0; i < program.AMem.Length; i++)
        {
            program.AMem[i].Release();
            program.AMem[i].ReleaseTransientCollections();
        }
        for (int i = 0; i < program.AVar.Length; i++)
        {
            program.AVar[i].Release();
            program.AVar[i].ReleaseTransientCollections();
        }
        for (int i = 0; i < program.ApCsr.Length; i++)
            program.ApCsr[i]?.ResetTransientState(program.CursorPool);

        if (program.PResultRow != null)
        {
            MemArrayPool.Return(program.PResultRow);
            program.PResultRow = null;
        }

        ReleaseScratchBuffers();
        // Plan-cache clones return to a template-specific object pool. Keeping their
        // fixed-size buffers attached avoids three synchronized pool round trips on
        // every short command while preserving exclusive ownership of the arrays.
        if (program.OwnerObjectPool == null)
        {
            program.ReturnRegistersToPool();
            program.ReturnCursorArrayToPool();
        }
        program.EVdbeState = VdbeState.Halt;
        program.ReturnObjectToPool();
        ResetScalarState();
    }

    private void ReleaseScratchBuffers()
    {
        for (int i = 0; i < FunctionArgumentsBySize.Length; i++)
        {
            var buffer = FunctionArgumentsBySize[i];
            if (buffer == null) continue;
            Array.Clear(buffer);
            MemArrayPool.Return(buffer, clearBuffer: false);
            FunctionArgumentsBySize[i] = null;
        }

        if (OversizedFunctionArguments != null)
        {
            foreach (var buffer in OversizedFunctionArguments.Values)
            {
                Array.Clear(buffer);
                MemArrayPool.Return(buffer, clearBuffer: false);
            }
            OversizedFunctionArguments.Clear();
            OversizedFunctionArguments = null;
        }

        if (SearchKeyBuffer != null)
        {
            Array.Clear(SearchKeyBuffer);
            MemArrayPool.Return(SearchKeyBuffer, clearBuffer: false);
            SearchKeyBuffer = null;
        }

        Utf8Cache?.Clear();
    }

    private void ResetScalarState()
    {
        FunctionContext.Reset(Array.Empty<Mem>(), 0, 0);
        OnceFlags = null;
        Permutation = null;
        LastCompare = 0;
        HasRowidPayloadCaches = false;
    }
}

internal sealed class TriggerCommandSet : IDisposable
{
    internal required string TableName { get; init; }
    internal string ProgramKey { get; init; } = string.Empty;
    internal SatsaviCommand? WhenCommand { get; init; }
    internal SatsaviCommand? BodyCommand { get; init; }
    internal bool ReadsRowValues { get; init; }

    public void Dispose()
    {
        WhenCommand?.Dispose();
        BodyCommand?.Dispose();
    }
}
