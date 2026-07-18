namespace SatsaviDB.Execution;

internal sealed class PresortedInputDetector
{
    private long? _lastRowid = null;
    private bool _isSequential = true;
    private int _sampleCount = 0;
    private const int SAMPLE_SIZE = 10;

    public bool IsPresorted => _isSequential && _sampleCount >= SAMPLE_SIZE;

    public void RecordRowid(long currentRowid)
    {
        if (!_isSequential) return;

        if (_lastRowid.HasValue)
        {
            if (currentRowid <= _lastRowid.Value)
            {
                _isSequential = false;
                return;
            }
        }

        _lastRowid = currentRowid;
        _sampleCount++;
    }

    public void Reset()
    {
        _lastRowid = null;
        _isSequential = true;
        _sampleCount = 0;
    }
}

internal sealed class CursorOrderingInfo
{
    public int CursorId { get; set; }

    public string TableName { get; set; } = "";

    public string OrderByColumns { get; set; } = "";

    public bool IsOrderedByRowid { get; set; }

    public PresortedInputDetector Detector { get; } = new();
}
