using System.Runtime.CompilerServices;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal class IndexInfo
{
    public string Name = "";
    public string Schema = "main";
    public string TableName = "";
    public int TableRootPage;
    public int RootPage;
    public bool Unique;
    public ConflictClause Conflict;
    public List<string> Columns = new();
    public List<int> ColumnIndexes = new();
    public List<bool> Descending = new();
    private bool _hasDescendingKey;
    public List<Expr?> ColumnExprs = new();
    public List<string?> KeyCollations = new();
    public List<IndexEntry> Entries = new();
    public Expr? WhereExpr;
    public string? Sql;
    public string? CatalogName;
    public bool IsAutoIndex;
    public bool IsPrimaryKey;
    public IndexStatistics? Statistics;
    internal bool StorageCurrent { get; private set; } = true;
    private Dictionary<ExactIntKey, ExactIntKeyRange>? _exactIntKeyPositions;
    private ExactIntKeyRange[]? _exactIntKeyRangeGrid;
    private long _exactIntKeyGridFirstMin;
    private long _exactIntKeyGridSecondMin;
    private int _exactIntKeyGridFirstCount;
    private int _exactIntKeyGridSecondCount;
    private int _exactIntKeyColumns;
    private int _exactIntKeyEntryCount;
    private bool _suppressExactIntKeyCache;
    private bool _exactIntKeyCacheUnusable;
    private bool _collatedOrder;
    private string?[] _orderCollations = Array.Empty<string?>();

    internal IndexKeyOrder KeyOrder { get; private set; } = IndexKeyOrder.Legacy;

    internal bool UsesCollatedOrder => _collatedOrder;

    internal bool RequiresCollatedOrder
    {
        get
        {
            foreach (string? collation in KeyCollations)
            {
                if (collation != null)
                    return true;
            }
            return false;
        }
    }

    internal bool HasCollatedKeyColumns => _collatedOrder && RequiresCollatedOrder;

    internal string? SourceColumnName(int column)
    {
        var expr = column < ColumnExprs.Count ? ColumnExprs[column] : null;
        if (expr == null)
            return column < Columns.Count ? Columns[column] : null;
        return expr.Kind == ExprKind.Column ? expr.Name : null;
    }

    internal string? KeyCollation(int column)
        => column >= 0 && column < KeyCollations.Count ? KeyCollations[column] : null;

    internal void UseKeyOrder(IndexKeyOrder order)
    {
        KeyOrder = order;
        RefreshOrderCollations();
    }

    internal void ClearColumns()
    {
        Columns.Clear();
        ColumnIndexes.Clear();
        Descending.Clear();
        _hasDescendingKey = false;
        ColumnExprs.Clear();
        KeyCollations.Clear();
        RefreshOrderCollations();
    }

    private void RefreshOrderCollations()
    {
        _collatedOrder = KeyOrder == IndexKeyOrder.Collated;
        _orderCollations = _collatedOrder && RequiresCollatedOrder
            ? KeyCollations.ToArray()
            : Array.Empty<string?>();
        InvalidateExactKeyCache();
    }

    internal string TableKey => DatabaseSchema.QualifiedKey(Schema, TableName);

    internal void AssignName(string schema, string name)
    {
        Schema = DatabaseSchema.IsMainSchema(schema) ? "main" : schema;
        Name = DatabaseSchema.QualifiedKey(Schema, name);
        if (!DatabaseSchema.IsMainSchema(Schema))
            CatalogName = name;
    }

    internal bool TryAddIndexedColumn(TableInfo table, IndexedColumn indexed)
    {
        var expr = indexed.Expr;
        Descending.Add(indexed.Desc);
        _hasDescendingKey |= indexed.Desc;
        if (expr != null && expr.Kind != ExprKind.Column)
        {
            AddExpressionColumn(expr, CanonicalCollation(indexed.Collation ?? expr.Collation));
            return true;
        }

        string name = expr?.Name ?? "";
        int columnIndex = table.ColumnIndex(name);
        if (columnIndex < 0)
        {
            Columns.Add(name);
            ColumnIndexes.Add(-1);
            ColumnExprs.Add(null);
            AddKeyCollation(null);
            return false;
        }

        string? collation = CanonicalCollation(expr?.Collation ?? indexed.Collation ?? table.Columns[columnIndex].Collation);
        string? declared = CanonicalCollation(table.Columns[columnIndex].Collation);
        if (string.Equals(collation, declared, StringComparison.Ordinal) &&
            (collation == null || KeyOrder == IndexKeyOrder.Collated))
        {
            Columns.Add(table.Columns[columnIndex].Name);
            ColumnIndexes.Add(columnIndex);
            ColumnExprs.Add(null);
            AddKeyCollation(collation);
            return true;
        }

        AddExpressionColumn(new Expr
        {
            Kind = ExprKind.Column,
            Name = table.Columns[columnIndex].Name,
            Collation = collation ?? "BINARY",
        }, collation);
        return true;
    }

    internal void ReapplyColumns(TableInfo table)
    {
        var definitions = new List<IndexedColumn>(Columns.Count);
        for (int i = 0; i < Columns.Count; i++)
        {
            var expr = i < ColumnExprs.Count ? ColumnExprs[i] : null;
            definitions.Add(new IndexedColumn
            {
                Expr = expr ?? new Expr { Kind = ExprKind.Column, Name = Columns[i] },
                Collation = KeyCollation(i) ?? (expr == null ? "BINARY" : null),
                Desc = i < Descending.Count && Descending[i],
            });
        }

        ClearColumns();
        foreach (var definition in definitions)
            TryAddIndexedColumn(table, definition);
    }

    internal static string? CanonicalCollation(string? collation)
        => IsBinaryCollation(collation) ? null : collation!.ToUpperInvariant();

    internal static bool IsBinaryCollation(string? collation)
        => collation == null || SqlIdentifier.Equals(collation, "BINARY");

    private void AddExpressionColumn(Expr expr, string? collation)
    {
        Columns.Add("");
        ColumnIndexes.Add(-1);
        ColumnExprs.Add(expr);
        AddKeyCollation(collation);
    }

    private void AddKeyCollation(string? collation)
    {
        KeyCollations.Add(collation);
        RefreshOrderCollations();
    }

    internal void MarkStorageStale()
    {
        StorageCurrent = false;
        Entries.Clear();
        InvalidateExactKeyCache();
    }

    internal void MarkStorageCurrent() => StorageCurrent = true;

    internal bool HasDuplicateKey()
    {
        int keyCount = Columns.Count;
        for (int i = 1; i < Entries.Count; i++)
        {
            var previous = Entries[i - 1].Keys;
            if (!KeyHasNull(previous, keyCount) && CompareKeys(previous, Entries[i].Keys, keyCount) == 0)
                return true;
        }

        return false;
    }

    private static bool KeyHasNull(SatsaviDB.Execution.Mem[] keys, int keyCount)
    {
        for (int i = 0; i < keyCount && i < keys.Length; i++)
        {
            if ((keys[i].Flags & SatsaviDB.Execution.MemFlags.Null) != 0)
                return true;
        }

        return false;
    }

    public int FindFirstGE(SatsaviDB.Execution.Mem[] searchKeys, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, nSearch) < 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public bool TryFindExactIntKeyPosition(SatsaviDB.Execution.Mem[] searchKeys, int keyBase, int nSearch, out int position)
    {
        position = -1;
        if ((uint)(nSearch - 1) > 1u || searchKeys.Length - keyBase < nSearch)
            return false;

        if (!TryCreateExactIntKey(searchKeys, keyBase, nSearch, out var key))
            return false;

        EnsureExactIntKeyPositions(nSearch);
        if (_exactIntKeyPositions != null && _exactIntKeyPositions.TryGetValue(key, out var range))
        {
            position = range.Start;
            return true;
        }

        return false;
    }

    public bool TryFindExactIntKeyPosition(in SatsaviDB.Execution.Mem searchKey, out int position)
    {
        position = -1;
        if ((searchKey.Flags & SatsaviDB.Execution.MemFlags.Int) == 0)
            return false;

        EnsureExactIntKeyPositions(1);
        if (_exactIntKeyPositions != null &&
            _exactIntKeyPositions.TryGetValue(new ExactIntKey(searchKey.I, 0, 1), out var range))
        {
            position = range.Start;
            return true;
        }

        return false;
    }

    public bool TryFindExactIntKeyPosition(long first, long second, int nSearch, out int position)
    {
        position = -1;
        if ((uint)(nSearch - 1) > 1u)
            return false;

        EnsureExactIntKeyPositions(nSearch);
        if (nSearch == 2 && TryFindExactIntKeyRangeFromGrid(first, second, out var rangeFromGrid))
        {
            position = rangeFromGrid.Start;
            return true;
        }

        if (_exactIntKeyPositions != null &&
            _exactIntKeyPositions.TryGetValue(new ExactIntKey(first, nSearch == 2 ? second : 0, nSearch), out var range))
        {
            position = range.Start;
            return true;
        }

        return false;
    }

    public bool TryFindExactIntKeyRange(in SatsaviDB.Execution.Mem searchKey, out int start, out int end)
    {
        start = -1;
        end = -1;
        if ((searchKey.Flags & SatsaviDB.Execution.MemFlags.Int) == 0)
            return false;

        EnsureExactIntKeyPositions(1);
        if (_exactIntKeyPositions != null &&
            _exactIntKeyPositions.TryGetValue(new ExactIntKey(searchKey.I, 0, 1), out var range))
        {
            start = range.Start;
            end = range.End;
            return true;
        }

        return false;
    }

    public bool TryFindExactIntKeyRange(long first, long second, int nSearch, out int start, out int end)
    {
        start = -1;
        end = -1;
        if ((uint)(nSearch - 1) > 1u)
            return false;

        EnsureExactIntKeyPositions(nSearch);
        if (nSearch == 2 && TryFindExactIntKeyRangeFromGrid(first, second, out var rangeFromGrid))
        {
            start = rangeFromGrid.Start;
            end = rangeFromGrid.End;
            return true;
        }

        if (_exactIntKeyPositions != null &&
            _exactIntKeyPositions.TryGetValue(new ExactIntKey(first, nSearch == 2 ? second : 0, nSearch), out var range))
        {
            start = range.Start;
            end = range.End;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryFindExactTwoIntKeyRange(long first, long second, out int start, out int end)
    {
        EnsureExactIntKeyPositions(2);
        if (TryFindExactIntKeyRangeFromGrid(first, second, out var rangeFromGrid))
        {
            start = rangeFromGrid.Start;
            end = rangeFromGrid.End;
            return true;
        }

        if (_exactIntKeyPositions != null &&
            _exactIntKeyPositions.TryGetValue(new ExactIntKey(first, second, 2), out var range))
        {
            start = range.Start;
            end = range.End;
            return true;
        }

        start = -1;
        end = -1;
        return false;
    }

    public void InvalidateExactKeyCache(bool suppressRebuild = false)
    {
        _exactIntKeyPositions = null;
        _exactIntKeyRangeGrid = null;
        _exactIntKeyGridFirstMin = 0;
        _exactIntKeyGridSecondMin = 0;
        _exactIntKeyGridFirstCount = 0;
        _exactIntKeyGridSecondCount = 0;
        _exactIntKeyColumns = 0;
        _exactIntKeyEntryCount = -1;
        _exactIntKeyCacheUnusable = false;
        _suppressExactIntKeyCache = suppressRebuild;
    }

    public void AllowExactKeyCacheRebuild()
    {
        _suppressExactIntKeyCache = false;
    }

    public int FindFirstGE(SatsaviDB.Execution.Mem[] searchKeys, int keyBase, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, keyBase, nSearch) < 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindFirstGE(in SatsaviDB.Execution.Mem searchKey)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareFirstKey(Entries[mid].Keys, in searchKey) < 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindFirstGT(SatsaviDB.Execution.Mem[] searchKeys, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, nSearch) <= 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindFirstGT(SatsaviDB.Execution.Mem[] searchKeys, int keyBase, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, keyBase, nSearch) <= 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindFirstGT(in SatsaviDB.Execution.Mem searchKey)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareFirstKey(Entries[mid].Keys, in searchKey) <= 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindInsertPos(SatsaviDB.Execution.Mem[] keys, long rowid, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        if (hi == 0) return 0;

        var last = Entries[hi - 1];
        int lastCmp = CompareKeys(last.Keys, keys, nSearch);
        if (lastCmp < 0 || (lastCmp == 0 && last.Rowid < rowid))
            return hi;

        var first = Entries[0];
        int firstCmp = CompareKeys(first.Keys, keys, nSearch);
        if (firstCmp > 0 || (firstCmp == 0 && first.Rowid >= rowid))
            return 0;

        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            int cmp = CompareKeys(Entries[mid].Keys, keys, nSearch);
            if (cmp < 0 || (cmp == 0 && Entries[mid].Rowid < rowid))
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindExact(SatsaviDB.Execution.Mem[] keys, long rowid, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            var entry = Entries[mid];
            int cmp = CompareKeys(entry.Keys, keys, nSearch);
            if (cmp == 0)
                cmp = entry.Rowid < rowid ? -1 : (entry.Rowid > rowid ? 1 : 0);

            if (cmp < 0)
                lo = mid + 1;
            else
                hi = mid;
        }

        if (lo < Entries.Count)
        {
            var entry = Entries[lo];
            if (entry.Rowid == rowid && CompareKeys(entry.Keys, keys, nSearch) == 0)
                return lo;
        }

        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CompareKeys(SatsaviDB.Execution.Mem[] a, SatsaviDB.Execution.Mem[] b, int nCols)
    {
        if (nCols == 2 && a.Length >= 2 && b.Length >= 2)
            return CompareTwoKeys(a, b);

        int an = a.Length, bn = b.Length;
        int n = nCols < an ? nCols : an;
        if (bn < n) n = bn;
        for (int i = 0; i < n; i++)
        {
            int cmp = CompareInKeyOrder(in a[i], in b[i], i);
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CompareKeys(SatsaviDB.Execution.Mem[] a, SatsaviDB.Execution.Mem[] b, int bBase, int nCols)
    {
        if (nCols == 2 && a.Length >= 2 && b.Length - bBase >= 2)
            return CompareTwoKeys(a, b, bBase);

        int an = a.Length;
        int availableB = b.Length - bBase;
        int n = nCols < an ? nCols : an;
        if (availableB < n) n = availableB;
        for (int i = 0; i < n; i++)
        {
            int cmp = CompareInKeyOrder(in a[i], in b[bBase + i], i);
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int CompareFirstKey(SatsaviDB.Execution.Mem[] a, in SatsaviDB.Execution.Mem b)
        => a.Length == 0 ? 0 : CompareInKeyOrder(in a[0], in b, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CompareTwoKeys(SatsaviDB.Execution.Mem[] a, SatsaviDB.Execution.Mem[] b)
    {
        int cmp = CompareInKeyOrder(in a[0], in b[0], 0);
        return cmp != 0 ? cmp : CompareInKeyOrder(in a[1], in b[1], 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CompareTwoKeys(SatsaviDB.Execution.Mem[] a, SatsaviDB.Execution.Mem[] b, int bBase)
    {
        int cmp = CompareInKeyOrder(in a[0], in b[bBase], 0);
        return cmp != 0 ? cmp : CompareInKeyOrder(in a[1], in b[bBase + 1], 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int CompareKeyField(in SatsaviDB.Execution.Mem a, in SatsaviDB.Execution.Mem b, int column)
        => _collatedOrder ? CompareCollatedField(in a, in b, column) : CompareMemVal(in a, in b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CompareInKeyOrder(in SatsaviDB.Execution.Mem a, in SatsaviDB.Execution.Mem b, int column)
    {
        int comparison = CompareKeyFieldFast(in a, in b, column);
        return _hasDescendingKey && column < Descending.Count && Descending[column] ? -comparison : comparison;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CompareKeyFieldFast(in SatsaviDB.Execution.Mem a, in SatsaviDB.Execution.Mem b, int column)
    {
        if ((a.Flags | b.Flags) == SatsaviDB.Execution.MemFlags.Int)
            return a.I < b.I ? -1 : (a.I > b.I ? 1 : 0);
        return CompareKeyField(in a, in b, column);
    }

    private int CompareCollatedField(in SatsaviDB.Execution.Mem a, in SatsaviDB.Execution.Mem b, int column)
    {
        var fa = a.Flags;
        var fb = b.Flags;

        bool aNull = (fa & SatsaviDB.Execution.MemFlags.Null) != 0;
        bool bNull = (fb & SatsaviDB.Execution.MemFlags.Null) != 0;
        if (aNull | bNull)
        {
            if (aNull && bNull) return 0;
            return aNull ? -1 : 1;
        }

        const SatsaviDB.Execution.MemFlags numMask =
            SatsaviDB.Execution.MemFlags.Int | SatsaviDB.Execution.MemFlags.Real | SatsaviDB.Execution.MemFlags.IntReal;
        bool aNum = (fa & numMask) != 0;
        bool bNum = (fb & numMask) != 0;
        if (aNum & bNum)
            return SatsaviDB.Execution.VdbeMem.CompareNumbers(in a, in b);
        if (aNum) return -1;
        if (bNum) return 1;

        bool aStr = (fa & SatsaviDB.Execution.MemFlags.Str) != 0;
        bool bStr = (fb & SatsaviDB.Execution.MemFlags.Str) != 0;
        if (aStr & bStr)
        {
            string? collation = (uint)column < (uint)_orderCollations.Length ? _orderCollations[column] : null;
            if (collation == null)
                return CompareText(in a, in b);
            return SatsaviDB.Execution.VdbeMem.CompareText(TextOf(in a), TextOf(in b), collation);
        }
        if (aStr) return -1;
        if (bStr) return 1;

        bool aBlob = (fa & SatsaviDB.Execution.MemFlags.Blob) != 0;
        bool bBlob = (fb & SatsaviDB.Execution.MemFlags.Blob) != 0;
        if (aBlob & bBlob) return CompareBlob(in a, in b);
        return 0;
    }

    private static ReadOnlySpan<byte> TextOf(in SatsaviDB.Execution.Mem value)
        => value.Z == null ? ReadOnlySpan<byte>.Empty : value.Z.AsSpan(0, value.N);

    private void EnsureExactIntKeyPositions(int nSearch)
    {
        if (_suppressExactIntKeyCache)
            return;

        if ((_exactIntKeyPositions != null || _exactIntKeyRangeGrid != null || _exactIntKeyCacheUnusable) &&
            _exactIntKeyColumns == nSearch &&
            _exactIntKeyEntryCount == Entries.Count)
            return;

        _exactIntKeyRangeGrid = null;
        _exactIntKeyGridFirstMin = 0;
        _exactIntKeyGridSecondMin = 0;
        _exactIntKeyGridFirstCount = 0;
        _exactIntKeyGridSecondCount = 0;

        if (nSearch == 2 && TryBuildExactIntKeyRangeGrid())
        {
            _exactIntKeyPositions = null;
            _exactIntKeyColumns = nSearch;
            _exactIntKeyEntryCount = Entries.Count;
            return;
        }

        _exactIntKeyCacheUnusable = false;
        if (HasRealKey(nSearch))
        {
            _exactIntKeyPositions = null;
            _exactIntKeyCacheUnusable = true;
            _exactIntKeyColumns = nSearch;
            _exactIntKeyEntryCount = Entries.Count;
            return;
        }

        var positions = new Dictionary<ExactIntKey, ExactIntKeyRange>(Entries.Count);
        for (int i = 0; i < Entries.Count; i++)
        {
            if (TryCreateExactIntKey(Entries[i].Keys, 0, nSearch, out var key))
            {
                if (positions.TryGetValue(key, out var range))
                    positions[key] = new ExactIntKeyRange(range.Start, i + 1);
                else
                    positions.Add(key, new ExactIntKeyRange(i, i + 1));
            }
        }

        _exactIntKeyPositions = positions;
        _exactIntKeyColumns = nSearch;
        _exactIntKeyEntryCount = Entries.Count;
    }

    private bool HasRealKey(int nSearch)
    {
        const SatsaviDB.Execution.MemFlags realFlags = SatsaviDB.Execution.MemFlags.Real | SatsaviDB.Execution.MemFlags.IntReal;
        for (int i = 0; i < Entries.Count; i++)
        {
            var keys = Entries[i].Keys;
            int count = nSearch < keys.Length ? nSearch : keys.Length;
            for (int k = 0; k < count; k++)
            {
                if ((keys[k].Flags & realFlags) != 0)
                    return true;
            }
        }
        return false;
    }

    private bool TryBuildExactIntKeyRangeGrid()
    {
        if (Entries.Count == 0)
            return false;

        long firstMin = long.MaxValue;
        long firstMax = long.MinValue;
        long secondMin = long.MaxValue;
        long secondMax = long.MinValue;

        for (int i = 0; i < Entries.Count; i++)
        {
            var keys = Entries[i].Keys;
            if (keys.Length < 2 ||
                (keys[0].Flags & SatsaviDB.Execution.MemFlags.Int) == 0 ||
                (keys[1].Flags & SatsaviDB.Execution.MemFlags.Int) == 0)
                return false;

            long first = keys[0].I;
            long second = keys[1].I;
            if (first < firstMin) firstMin = first;
            if (first > firstMax) firstMax = first;
            if (second < secondMin) secondMin = second;
            if (second > secondMax) secondMax = second;
        }

        long firstCount = firstMax - firstMin + 1;
        long secondCount = secondMax - secondMin + 1;
        long cellCount = firstCount * secondCount;
        if (firstCount <= 0 ||
            secondCount <= 0 ||
            firstCount > int.MaxValue ||
            secondCount > int.MaxValue ||
            cellCount <= 0 ||
            cellCount > Math.Max(4096, Entries.Count * 4L))
            return false;

        var grid = new ExactIntKeyRange[(int)cellCount];
        for (int i = 0; i < grid.Length; i++)
            grid[i] = new ExactIntKeyRange(-1, -1);

        for (int i = 0; i < Entries.Count; i++)
        {
            var keys = Entries[i].Keys;
            int slot = checked((int)((keys[0].I - firstMin) * secondCount + (keys[1].I - secondMin)));
            var existing = grid[slot];
            grid[slot] = existing.Start >= 0
                ? new ExactIntKeyRange(existing.Start, i + 1)
                : new ExactIntKeyRange(i, i + 1);
        }

        _exactIntKeyRangeGrid = grid;
        _exactIntKeyGridFirstMin = firstMin;
        _exactIntKeyGridSecondMin = secondMin;
        _exactIntKeyGridFirstCount = (int)firstCount;
        _exactIntKeyGridSecondCount = (int)secondCount;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryFindExactIntKeyRangeFromGrid(long first, long second, out ExactIntKeyRange range)
    {
        range = default;
        var grid = _exactIntKeyRangeGrid;
        if (grid == null)
            return false;

        long firstOffset = first - _exactIntKeyGridFirstMin;
        long secondOffset = second - _exactIntKeyGridSecondMin;
        if ((uint)firstOffset >= (uint)_exactIntKeyGridFirstCount ||
            (uint)secondOffset >= (uint)_exactIntKeyGridSecondCount)
            return false;

        int slot = (int)(firstOffset * _exactIntKeyGridSecondCount + secondOffset);
        if ((uint)slot >= (uint)grid.Length)
            return false;

        range = grid[slot];
        return range.Start >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryCreateExactIntKey(
        SatsaviDB.Execution.Mem[] keys,
        int keyBase,
        int nSearch,
        out ExactIntKey key)
    {
        key = default;
        if ((uint)(nSearch - 1) > 1u || keys.Length - keyBase < nSearch)
            return false;

        ref readonly var first = ref keys[keyBase];
        if ((first.Flags & SatsaviDB.Execution.MemFlags.Int) == 0)
            return false;

        long second = 0;
        if (nSearch == 2)
        {
            ref readonly var secondMem = ref keys[keyBase + 1];
            if ((secondMem.Flags & SatsaviDB.Execution.MemFlags.Int) == 0)
                return false;
            second = secondMem.I;
        }

        key = new ExactIntKey(first.I, second, nSearch);
        return true;
    }

    private readonly struct ExactIntKey : IEquatable<ExactIntKey>
    {
        private readonly long _a;
        private readonly long _b;
        private readonly int _count;

        public ExactIntKey(long a, long b, int count)
        {
            _a = a;
            _b = b;
            _count = count;
        }

        public bool Equals(ExactIntKey other)
            => _a == other._a && _b == other._b && _count == other._count;

        public override bool Equals(object? obj)
            => obj is ExactIntKey other && Equals(other);

        public override int GetHashCode()
        {
            ulong hash = 14695981039346656037UL;
            hash = (hash ^ (ulong)_a) * 1099511628211UL;
            hash = (hash ^ (ulong)_b) * 1099511628211UL;
            hash = (hash ^ (uint)_count) * 1099511628211UL;
            return (int)(hash ^ (hash >> 32));
        }
    }

    private readonly struct ExactIntKeyRange
    {
        public readonly int Start;
        public readonly int End;

        public ExactIntKeyRange(int start, int end)
        {
            Start = start;
            End = end;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareMemVal(in SatsaviDB.Execution.Mem a, in SatsaviDB.Execution.Mem b)
    {
        var fa = a.Flags;
        var fb = b.Flags;

        bool aNull = (fa & SatsaviDB.Execution.MemFlags.Null) != 0;
        bool bNull = (fb & SatsaviDB.Execution.MemFlags.Null) != 0;
        if (aNull | bNull)
        {
            if (aNull && bNull) return 0;
            return aNull ? -1 : 1;
        }

        const SatsaviDB.Execution.MemFlags numMask = SatsaviDB.Execution.MemFlags.Int | SatsaviDB.Execution.MemFlags.Real;
        bool aNum = (fa & numMask) != 0;
        bool bNum = (fb & numMask) != 0;

        if (aNum & bNum)
        {
            if ((fa & SatsaviDB.Execution.MemFlags.Int) != 0 && (fb & SatsaviDB.Execution.MemFlags.Int) != 0)
                return a.I < b.I ? -1 : (a.I > b.I ? 1 : 0);
            return CompareNumeric(in a, in b);
        }
        if (aNum) return -1;
        if (bNum) return 1;

        bool aStr = (fa & SatsaviDB.Execution.MemFlags.Str) != 0;
        bool bStr = (fb & SatsaviDB.Execution.MemFlags.Str) != 0;
        if (aStr & bStr) return CompareText(in a, in b);
        if (aStr) return -1;
        if (bStr) return 1;

        bool aBlob = (fa & SatsaviDB.Execution.MemFlags.Blob) != 0;
        bool bBlob = (fb & SatsaviDB.Execution.MemFlags.Blob) != 0;
        if (aBlob & bBlob) return CompareBlob(in a, in b);
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MemTypeOrder(in SatsaviDB.Execution.Mem m)
    {
        var f = m.Flags;
        if ((f & SatsaviDB.Execution.MemFlags.Null) != 0) return 0;
        if ((f & SatsaviDB.Execution.MemFlags.Int) != 0) return 1;
        if ((f & SatsaviDB.Execution.MemFlags.Real) != 0) return 1;
        if ((f & SatsaviDB.Execution.MemFlags.Str) != 0) return 2;
        if ((f & SatsaviDB.Execution.MemFlags.Blob) != 0) return 3;
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareNumeric(in SatsaviDB.Execution.Mem a, in SatsaviDB.Execution.Mem b)
    {
        double da = (a.Flags & SatsaviDB.Execution.MemFlags.Int) != 0 ? (double)a.I : a.R;
        double db = (b.Flags & SatsaviDB.Execution.MemFlags.Int) != 0 ? (double)b.I : b.R;
        return da.CompareTo(db);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareText(in SatsaviDB.Execution.Mem a, in SatsaviDB.Execution.Mem b)
    {
        int an = a.Z != null ? a.N : 0;
        int bn = b.Z != null ? b.N : 0;
        if (an == 0) return bn == 0 ? 0 : -1;
        if (bn == 0) return 1;
        return a.Z!.AsSpan(0, an).SequenceCompareTo(b.Z!.AsSpan(0, bn));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareBlob(in SatsaviDB.Execution.Mem a, in SatsaviDB.Execution.Mem b)
    {
        int na = a.Z != null ? a.N : 0;
        int nb = b.Z != null ? b.N : 0;
        if (na == 0) return nb == 0 ? 0 : -1;
        if (nb == 0) return 1;
        return a.Z!.AsSpan(0, na).SequenceCompareTo(b.Z!.AsSpan(0, nb));
    }
}

internal sealed class IndexStatistics
{
    public long RowCount;
    public long[] DistinctPrefixCounts = Array.Empty<long>();

    public long AverageRowsPerPrefix(int prefixColumns)
    {
        if (prefixColumns <= 0 || RowCount <= 0)
            return Math.Max(1, RowCount);
        if (DistinctPrefixCounts.Length < prefixColumns)
            return Math.Max(1, RowCount);

        long distinct = DistinctPrefixCounts[prefixColumns - 1];
        if (distinct <= 0)
            return Math.Max(1, RowCount);
        return Math.Max(1, (RowCount + distinct - 1) / distinct);
    }
}
