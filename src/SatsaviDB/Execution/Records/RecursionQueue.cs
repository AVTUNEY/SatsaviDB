namespace SatsaviDB.Execution;

internal sealed class RecursionQueue
{
    private readonly int[] _descending;
    private readonly string?[]? _collations;
    private readonly PriorityQueue<int, (Mem[] Key, int Position)> _waiting;

    internal RecursionQueue(int[] descending, string?[]? collations)
    {
        _descending = descending;
        _collations = collations;
        _waiting = new PriorityQueue<int, (Mem[] Key, int Position)>(
            Comparer<(Mem[] Key, int Position)>.Create(Compare));
    }

    internal int KeyCount => _descending.Length;

    internal int SeenRowCount { get; private set; }

    internal void Add(Mem[] key)
    {
        _waiting.Enqueue(SeenRowCount, (key, SeenRowCount));
        SeenRowCount++;
    }

    internal bool TryTake(out int position) => _waiting.TryDequeue(out position, out _);

    private int Compare((Mem[] Key, int Position) left, (Mem[] Key, int Position) right)
    {
        for (int i = 0; i < _descending.Length; i++)
        {
            int order = VdbeMem.Compare(in left.Key[i], in right.Key[i], _collations?[i]);
            if (order != 0)
                return _descending[i] != 0 ? -order : order;
        }

        return left.Position.CompareTo(right.Position);
    }
}
