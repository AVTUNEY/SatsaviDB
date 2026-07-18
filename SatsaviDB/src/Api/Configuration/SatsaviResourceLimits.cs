namespace SatsaviDB;

/// <summary>
/// Resource ceilings applied by a connection. A memory value of zero means
/// unlimited. SQL ceilings must be positive and may be lowered for untrusted
/// workloads and boundary testing.
/// </summary>
public sealed class SatsaviResourceLimits
{
    private readonly Action? _sqlLimitsChanged;
    private long _queryMemoryLimitBytes;
    private long _connectionMemoryLimitBytes;
    private int _maxSqlLength = SatsaviLimits.MaxSqlLength;
    private int _maxColumn = SatsaviLimits.MaxColumn;
    private int _maxExprDepth = SatsaviLimits.MaxExprDepth;
    private int _maxParserDepth = SatsaviLimits.MaxParserDepth;
    private int _maxCompoundSelect = SatsaviLimits.MaxCompoundSelect;
    private int _maxFunctionArg = SatsaviLimits.MaxFunctionArg;
    private int _maxAttached = SatsaviLimits.MaxAttached;
    private int _maxVariableNumber = SatsaviLimits.MaxVariableNumber;
    public SatsaviResourceLimits()
    {
    }

    internal SatsaviResourceLimits(Action sqlLimitsChanged)
    {
        _sqlLimitsChanged = sqlLimitsChanged;
    }

    public long QueryMemoryLimitBytes
    {
        get => _queryMemoryLimitBytes;
        set => SetMemoryLimit(ref _queryMemoryLimitBytes, value, nameof(QueryMemoryLimitBytes));
    }

    public long ConnectionMemoryLimitBytes
    {
        get => _connectionMemoryLimitBytes;
        set => SetMemoryLimit(ref _connectionMemoryLimitBytes, value, nameof(ConnectionMemoryLimitBytes));
    }

    public int MaxSqlLength { get => _maxSqlLength; set => SetPositive(ref _maxSqlLength, value, nameof(MaxSqlLength)); }
    public int MaxColumn { get => _maxColumn; set => SetPositive(ref _maxColumn, value, nameof(MaxColumn)); }
    public int MaxExprDepth { get => _maxExprDepth; set => SetPositive(ref _maxExprDepth, value, nameof(MaxExprDepth)); }
    public int MaxParserDepth { get => _maxParserDepth; set => SetPositive(ref _maxParserDepth, value, nameof(MaxParserDepth)); }
    public int MaxCompoundSelect { get => _maxCompoundSelect; set => SetPositive(ref _maxCompoundSelect, value, nameof(MaxCompoundSelect)); }
    public int MaxFunctionArg { get => _maxFunctionArg; set => SetPositive(ref _maxFunctionArg, value, nameof(MaxFunctionArg)); }
    public int MaxAttached { get => _maxAttached; set => SetPositive(ref _maxAttached, value, nameof(MaxAttached)); }
    public int MaxVariableNumber { get => _maxVariableNumber; set => SetPositive(ref _maxVariableNumber, value, nameof(MaxVariableNumber)); }

    internal void Validate()
    {
        Positive(MaxSqlLength, nameof(MaxSqlLength));
        Positive(MaxColumn, nameof(MaxColumn));
        Positive(MaxExprDepth, nameof(MaxExprDepth));
        Positive(MaxParserDepth, nameof(MaxParserDepth));
        Positive(MaxCompoundSelect, nameof(MaxCompoundSelect));
        Positive(MaxFunctionArg, nameof(MaxFunctionArg));
        Positive(MaxAttached, nameof(MaxAttached));
        Positive(MaxVariableNumber, nameof(MaxVariableNumber));
    }

    private void SetMemoryLimit(ref long field, long value, string name)
    {
        if (value < 0)
            throw new ArgumentOutOfRangeException(name, value, "Memory limits cannot be negative.");
        if (field == value)
            return;
        field = value;
    }

    private void SetPositive(ref int field, int value, string name)
    {
        if (value < 1)
            throw new ArgumentOutOfRangeException(name, value, "SQL limits must be positive.");
        if (field == value)
            return;
        field = value;
        _sqlLimitsChanged?.Invoke();
    }

    private static void Positive(int value, string name)
    {
        if (value < 1)
            throw new ArgumentOutOfRangeException(name, value, "SQL limits must be positive.");
    }
}
