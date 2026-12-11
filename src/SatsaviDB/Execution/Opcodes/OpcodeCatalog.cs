namespace SatsaviDB.Execution;

internal enum OpcodeFamily : byte
{
    ControlFlow,
    Register,
    Comparison,
    Cursor,
    RowAndIndex,
    TransactionAndSchema,
    SetAndProgram,
    AggregateAndFunction,
    Extension,
    Analytical,
}

[Flags]
internal enum OpcodeTraits : byte
{
    None = 0,
    DeclaresCursor = 1,
    Unsupported = 2,
}

internal readonly record struct OpcodeMetadata(
    Opcode Opcode,
    string Name,
    OpcodeFamily Family,
    OpcodeTraits Traits)
{
    internal bool DeclaresCursor => (Traits & OpcodeTraits.DeclaresCursor) != 0;
    internal bool Supported => (Traits & OpcodeTraits.Unsupported) == 0;
}

/// <summary>
/// Single source of runtime metadata for every VDBE opcode. Dispatch stays in
/// the executor switch; validation and diagnostics consume this catalog.
/// </summary>
internal static class OpcodeCatalog
{
    private static readonly OpcodeMetadata?[] s_byValue = Build();

    internal static IReadOnlyList<OpcodeMetadata> All { get; } =
        s_byValue.Where(static item => item.HasValue)
            .Select(static item => item!.Value)
            .ToArray();

    internal static bool TryGet(Opcode opcode, out OpcodeMetadata metadata)
    {
        int value = (int)opcode;
        if ((uint)value < (uint)s_byValue.Length && s_byValue[value] is { } found)
        {
            metadata = found;
            return true;
        }
        metadata = default;
        return false;
    }

    internal static OpcodeMetadata Get(Opcode opcode)
        => TryGet(opcode, out var metadata)
            ? metadata
            : throw new ArgumentOutOfRangeException(nameof(opcode), opcode,
                "Unknown VDBE opcode value.");

    private static OpcodeMetadata?[] Build()
    {
        var opcodes = Enum.GetValues<Opcode>().Distinct().ToArray();
        int maxValue = opcodes.Max(static opcode => (int)opcode);
        var result = new OpcodeMetadata?[maxValue + 1];
        foreach (var opcode in opcodes)
        {
            int value = (int)opcode;
            result[value] = new OpcodeMetadata(
                opcode,
                Enum.GetName(opcode) ?? $"Opcode{value}",
                Classify(value),
                Traits(opcode));
        }
        return result;
    }

    private static OpcodeFamily Classify(int value) => value switch
    {
        < 20 => OpcodeFamily.ControlFlow,
        < 70 => OpcodeFamily.Register,
        < 90 => OpcodeFamily.Comparison,
        < 120 => OpcodeFamily.Cursor,
        < 170 => OpcodeFamily.RowAndIndex,
        < 200 => OpcodeFamily.TransactionAndSchema,
        < 230 => OpcodeFamily.SetAndProgram,
        < 280 => OpcodeFamily.AggregateAndFunction,
        < 340 => OpcodeFamily.Extension,
        _ => OpcodeFamily.Analytical,
    };

    private static OpcodeTraits Traits(Opcode opcode)
    {
        OpcodeTraits traits = OpcodeTraits.None;
        if (opcode is Opcode.OpenRead or Opcode.OpenWrite or Opcode.OpenDup or
            Opcode.OpenAutoindex or Opcode.OpenEphemeral or Opcode.OpenPseudo or
            Opcode.ReopenIdx or Opcode.SorterOpen or Opcode.OpenIndex)
            traits |= OpcodeTraits.DeclaresCursor;

        if (opcode is Opcode.FkCheck2 or Opcode.FtsInsert or Opcode.FtsDelete or
            Opcode.RTreeInsert or Opcode.RTreeDelete or Opcode.RTreeScan or
            Opcode.GetUnmatchedOuterRow)
            traits |= OpcodeTraits.Unsupported;
        return traits;
    }
}
