namespace SatsaviDB.Compiler;

using SatsaviDB.Infrastructure.Statistics;
using SatsaviDB.Infrastructure.Common;

internal class ColumnInfo
{
    public string Name = "";
    public string? TypeName;
    public int Index;
    public bool NotNull;
    public ConflictClause NotNullConflict;
    public bool PrimaryKey;
    public bool IsRowidAlias;
    public string? Collation;
    public Expr? GeneratedExpr;
    public bool IsStored;
    public bool IsGenerated;
    public Expr? DefaultExpr;
    public string? DefaultValue;
    public bool Autoincrement;
    public Execution.Affinity? ResultAffinity;
}

internal class ForeignKeyInfo
{
    public List<int> ChildColumns = new();
    public List<string> ParentColumns = new();
    public string ParentTable = "";
    public int LocalColIndex => ChildColumns.Count > 0 ? ChildColumns[0] : -1;
    public string? ParentColName => ParentColumns.Count > 0 ? ParentColumns[0] : null;
    public FkAction OnDelete;
    public FkAction OnUpdate;
    public bool Deferrable;
    public bool InitiallyDeferred;
}

internal class TableInfo
{
    public string Name = "";
    public string Schema = "main";
    public List<ColumnInfo> Columns = new();
    public bool IsView;
    public bool IsTransient;
    public string? ViewSql;
    public string? Sql;
    public string? CatalogName;
    public int RootPage;
    public List<ForeignKeyInfo> ForeignKeys = new();
    public List<Expr> CheckExprs = new();
    public List<string?> CheckNames = new();
    public bool WithoutRowid;
    public bool IsStrict;
    public int PkColumnIndex = -1;
    public ConflictClause RowidConflict;
    public List<int> PrimaryKeyColumns = new();
    public RowidAliasRule RowidRule;
    public bool Autoincrement;
    public bool IsFts5;
    public bool IsRTree;
    public bool IsFts5Vocab;
    public string? Fts5VocabSource;
    public FtsIndex? FtsIndex;
    public RTreeIndex? RTreeIndex;
    public string? ContentTable;
    internal bool ContentCacheStale;
    internal TableStatistics? Statistics;

    private Dictionary<string, int>? _colIndexCache;
    private int _colCacheVersion = -1;

    private Dictionary<string, int> GetColumnCache()
    {
        if (_colIndexCache != null && _colCacheVersion == Columns.Count)
            return _colIndexCache;
        var dict = new Dictionary<string, int>(Columns.Count, SqlIdentifier.Comparer);
        for (int i = 0; i < Columns.Count; i++)
            dict.TryAdd(Columns[i].Name, i);
        _colIndexCache = dict;
        _colCacheVersion = Columns.Count;
        return dict;
    }

    public ColumnInfo? FindColumn(string name)
    {
        var idx = ColumnIndex(name);
        return idx >= 0 ? Columns[idx] : null;
    }

    public int ColumnIndex(string name)
    {
        var cache = GetColumnCache();
        return cache.TryGetValue(name, out var i) ? i : -1;
    }

    public void InvalidateColumnCache()
    {
        _colIndexCache = null;
        _colCacheVersion = -1;
    }
}

internal enum RowidAliasRule
{
    LegacyIntegerPrefix,
    IntegerPrimaryKey,
}

internal class RTreeIndex
{
    private const int RandomRowidAttempts = 100;
    private bool _entriesAscend = true;
    private bool _hasRemovedEntries;
    private bool _largestRowidKnown;
    private long _largestRowid;

    public string IdColumn = "id";
    public List<string> CoordColumns = new();
    public string? ContentTable;
    public Dictionary<long, double[]> Entries { get; private set; } = new();
    public int NumDimensions => CoordColumns.Count / 2;

    public void StoreRecord(long rowid, double[] fields)
    {
        if (fields.Length == 0)
            return;
        if (Entries.Count == 0 && _hasRemovedEntries)
            ForgetRemovedEntries();
        if (_entriesAscend && !Entries.ContainsKey(rowid))
            _entriesAscend = !_hasRemovedEntries && (Entries.Count == 0 || rowid > LargestRowid());
        Entries[rowid] = fields.Length > 1 ? fields[1..] : fields;
        if (_largestRowidKnown && rowid > _largestRowid)
            _largestRowid = rowid;
    }

    public void Remove(long rowid)
    {
        if (!Entries.Remove(rowid))
            return;
        _hasRemovedEntries = true;
        if (rowid == _largestRowid)
            _largestRowidKnown = false;
    }

    public IEnumerator<long> EnumerateRowids()
    {
        if (_entriesAscend)
            return Entries.Keys.GetEnumerator();
        var rowids = new long[Entries.Count];
        Entries.Keys.CopyTo(rowids, 0);
        Array.Sort(rowids);
        return ((IEnumerable<long>)rowids).GetEnumerator();
    }

    public bool TryGetUnusedRowid(out long rowid)
    {
        rowid = 1;
        if (Entries.Count == 0)
            return true;
        long largest = LargestRowid();
        if (largest < long.MaxValue)
        {
            rowid = largest + 1;
            return true;
        }

        for (int attempt = 0; attempt < RandomRowidAttempts; attempt++)
        {
            rowid = (Random.Shared.NextInt64() & (long.MaxValue >> 1)) + 1;
            if (!Entries.ContainsKey(rowid))
                return true;
        }

        return false;
    }

    private void ForgetRemovedEntries()
    {
        Entries = new Dictionary<long, double[]>();
        _hasRemovedEntries = false;
        _entriesAscend = true;
        _largestRowidKnown = false;
    }

    private long LargestRowid()
    {
        if (_largestRowidKnown)
            return _largestRowid;
        long largest = long.MinValue;
        foreach (long rowid in Entries.Keys)
            largest = Math.Max(largest, rowid);
        _largestRowid = largest;
        _largestRowidKnown = true;
        return largest;
    }

    public List<long> QueryRange(double[] mins, double[] maxs)
    {
        var result = new List<long>();
        foreach (var kv in Entries)
        {
            var coords = kv.Value;
            var match = true;
            for (var i = 0; i + 1 < coords.Length; i += 2)
            {
                var entMin = coords[i];
                var entMax = coords[i + 1];
                int d = i / 2;
                if (d < maxs.Length && maxs[d] < entMin) { match = false; break; }
                if (d < mins.Length && mins[d] > entMax) { match = false; break; }
            }
            if (match) result.Add(kv.Key);
        }
        return result;
    }

}

internal readonly struct IndexEntry
{
    public readonly SatsaviDB.Execution.Mem[] Keys;
    public readonly long Rowid;
    public IndexEntry(SatsaviDB.Execution.Mem[] keys, long rowid) { Keys = keys; Rowid = rowid; }
}

internal class TriggerInfo
{
    public string Name = "";
    public string Schema = "main";
    public string TableSchema = "main";
    public TriggerTiming Timing;
    public TriggerEvent Event;
    public string Table = "";
    public Expr? When;
    public List<Statement> Body = new();
    public List<string>? UpdateCols;
    public string? Sql;
    public string? CatalogName;
}
