using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

public class ColumnInfo
{
    public string Name = "";
    public string? TypeName;
    public int Index;
    public bool NotNull;
    public bool PrimaryKey;
    public string? Collation;
    public Expr? GeneratedExpr;
    public bool IsStored;
    public bool IsGenerated;
    public Expr? DefaultExpr;       
    public string? DefaultValue;
}

public class ForeignKeyInfo
{
    public int LocalColIndex;
    public string ParentTable = "";
    public int ParentColIdx = -1;
    public string? ParentColName;
    public FkAction OnDelete;
    public FkAction OnUpdate;
}

public class TableInfo
{
    public string Name = "";
    public string Schema = "main";
    public List<ColumnInfo> Columns = new();
    public bool IsView;
    public string? ViewSql;
    public int RootPage;
    public List<ForeignKeyInfo> ForeignKeys = new();
    public List<Expr> CheckExprs = new();
    public bool WithoutRowid;
    public bool IsStrict;
    public int PkColumnIndex = -1;
    public bool IsFts5;
    public bool IsRTree;
    public FtsIndex? FtsIndex;
    public RTreeIndex? RTreeIndex;

    public ColumnInfo? FindColumn(string name)
    {
        foreach (var c in Columns)
            if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                return c;
        return null;
    }

    public int ColumnIndex(string name)
    {
        for (int i = 0; i < Columns.Count; i++)
            if (string.Equals(Columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }
}

public class FtsIndex
{
    public List<string> ContentColumns = new();
    public Dictionary<string, SortedSet<long>> Inverted =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<long, string[]> Docs = new();

    public void Index(long rowid, string[] vals)
    {
        Docs[rowid] = vals;
        foreach (var val in vals)
        {
            if (val == null) continue;
            foreach (var token in Tokenize(val))
            {
                if (!Inverted.TryGetValue(token, out var set))
                    Inverted[token] = set = new SortedSet<long>();
                set.Add(rowid);
            }
        }
    }

    public void Remove(long rowid)
    {
        if (!Docs.TryGetValue(rowid, out var vals)) return;
        Docs.Remove(rowid);
        foreach (var val in vals)
        {
            if (val == null) continue;
            foreach (var token in Tokenize(val))
            {
                if (Inverted.TryGetValue(token, out var set))
                    set.Remove(rowid);
            }
        }
    }

    public IEnumerable<long> Match(string query)
    {
        var tokens = Tokenize(query).ToList();
        if (tokens.Count == 0) return Enumerable.Empty<long>();
        IEnumerable<long>? result = null;
        foreach (var token in tokens)
        {
            var hits = Inverted.TryGetValue(token, out var set)
                ? (IEnumerable<long>)set
                : Enumerable.Empty<long>();
            result = result == null ? hits : result.Intersect(hits);
        }
        return result ?? Enumerable.Empty<long>();
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isAlpha = i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_');
            if (isAlpha && start < 0) start = i;
            else if (!isAlpha && start >= 0)
            {
                yield return text[start..i].ToLowerInvariant();
                start = -1;
            }
        }
    }
}

public class RTreeIndex
{
    public string IdColumn = "id";
    public List<string> CoordColumns = new();
    public Dictionary<long, double[]> Entries = new();

    public IEnumerable<long> QueryRange(double[] mins, double[] maxs)
    {
        foreach (var kv in Entries)
        {
            var coords = kv.Value;
            var match = true;
            for (var i = 0; i < CoordColumns.Count && i + 1 < coords.Length * 2; i += 2)
            {
                var entMin = coords[i];
                var entMax = coords[i + 1];
                if (i / 2 < mins.Length && maxs[i / 2] < entMin) { match = false; break; }
                if (i / 2 < maxs.Length && mins[i / 2] > entMax) { match = false; break; }
            }
            if (match) yield return kv.Key;
        }
    }
}

public class IndexEntry
{
    public SatsaviDB.Vdbe.Mem[] Keys;
    public long Rowid;
    public IndexEntry(SatsaviDB.Vdbe.Mem[] keys, long rowid) { Keys = keys; Rowid = rowid; }
}

public class IndexInfo
{
    public string Name = "";
    public string TableName = "";
    public int TableRootPage;
    public bool Unique;
    public List<string> Columns = new();
    public List<int> ColumnIndexes = new();
    public List<bool> Descending = new();
    public List<Expr?> ColumnExprs = new();
    public List<IndexEntry> Entries = new();
    public Expr? WhereExpr;

    public int FindFirstGE(SatsaviDB.Vdbe.Mem[] searchKeys)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, searchKeys.Length) < 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindFirstGT(SatsaviDB.Vdbe.Mem[] searchKeys)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, searchKeys.Length) <= 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindInsertPos(SatsaviDB.Vdbe.Mem[] keys, long rowid)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            int cmp = CompareKeys(Entries[mid].Keys, keys, keys.Length);
            if (cmp < 0 || (cmp == 0 && Entries[mid].Rowid < rowid))
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public static int CompareKeys(SatsaviDB.Vdbe.Mem[] a, SatsaviDB.Vdbe.Mem[] b, int nCols)
    {
        int n = Math.Min(nCols, Math.Min(a.Length, b.Length));
        for (int i = 0; i < n; i++)
        {
            int cmp = CompareMemVal(a[i], b[i]);
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    public static int CompareMemVal(SatsaviDB.Vdbe.Mem a, SatsaviDB.Vdbe.Mem b)
    {
        int ta = MemTypeOrder(a), tb = MemTypeOrder(b);
        if (ta != tb) return ta.CompareTo(tb);
        return ta switch
        {
            0 => 0,
            1 => CompareNumeric(a, b),
            2 => CompareText(a, b),
            3 => CompareBlob(a, b),
            _ => 0,
        };
    }

    private static int MemTypeOrder(SatsaviDB.Vdbe.Mem m)
    {
        var f = m.Flags;
        if ((f & SatsaviDB.Vdbe.MemFlags.Null) != 0) return 0;
        if ((f & SatsaviDB.Vdbe.MemFlags.Int) != 0) return 1;
        if ((f & SatsaviDB.Vdbe.MemFlags.Real) != 0) return 1;
        if ((f & SatsaviDB.Vdbe.MemFlags.Str) != 0) return 2;
        if ((f & SatsaviDB.Vdbe.MemFlags.Blob) != 0) return 3;
        return 0;
    }

    private static int CompareNumeric(SatsaviDB.Vdbe.Mem a, SatsaviDB.Vdbe.Mem b)
    {
        double da = (a.Flags & SatsaviDB.Vdbe.MemFlags.Int) != 0 ? (double)a.I : a.R;
        double db = (b.Flags & SatsaviDB.Vdbe.MemFlags.Int) != 0 ? (double)b.I : b.R;
        return da.CompareTo(db);
    }

    private static int CompareText(SatsaviDB.Vdbe.Mem a, SatsaviDB.Vdbe.Mem b)
    {
        string sa = a.Z != null ? System.Text.Encoding.UTF8.GetString(a.Z, 0, a.N) : "";
        string sb = b.Z != null ? System.Text.Encoding.UTF8.GetString(b.Z, 0, b.N) : "";
        return string.Compare(sa, sb, StringComparison.Ordinal);
    }

    private static int CompareBlob(SatsaviDB.Vdbe.Mem a, SatsaviDB.Vdbe.Mem b)
    {
        int na = a.Z != null ? a.N : 0;
        int nb = b.Z != null ? b.N : 0;
        int n = Math.Min(na, nb);
        for (int i = 0; i < n; i++)
        {
            int c = a.Z![i].CompareTo(b.Z![i]);
            if (c != 0) return c;
        }
        return na.CompareTo(nb);
    }
}

public class DatabaseSchema
{
    private readonly Dictionary<string, TableInfo> _tables =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IndexInfo> _indexes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TriggerInfo> _triggers =
        new(StringComparer.OrdinalIgnoreCase);

    public SatsaviDB.Vdbe.Mem[]? TriggerNewRow { get; set; }
    public SatsaviDB.Vdbe.Mem[]? TriggerOldRow { get; set; }
    public TableInfo? TriggerTableInfo { get; set; }

    public TableInfo? FindTable(string name, string schema = "main")
    {
        if (_tables.TryGetValue(name, out var t)) return t;
        if (!string.Equals(schema, "main", StringComparison.OrdinalIgnoreCase))
            if (_tables.TryGetValue($"{schema}.{name}", out var t2)) return t2;
        return null;
    }

    public void AddTable(TableInfo t) => _tables[t.Name] = t;

    public void RemoveTable(string name, string schema = "main")
        => _tables.Remove(name);

    public IEnumerable<TableInfo> Tables => _tables.Values;
    public IEnumerable<TableInfo> AllTables() => _tables.Values;

    public void AddTableWithSchema(TableInfo t, string schemaName)
    {
        t.Schema = schemaName;
        _tables[$"{schemaName}.{t.Name}"] = t;
    }

    public void RemoveSchemaPrefix(string schemaName)
    {
        string prefix = schemaName + ".";
        var keys = new List<string>();
        foreach (var k in _tables.Keys)
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) keys.Add(k);
        foreach (var k in keys) _tables.Remove(k);
    }

    public void AddIndex(IndexInfo idx) => _indexes[idx.Name] = idx;

    public IndexInfo? FindIndex(string name)
        => _indexes.TryGetValue(name, out var idx) ? idx : null;

    public void DropIndex(string name) => _indexes.Remove(name);

    public IEnumerable<IndexInfo> IndexesForTable(string tableName)
    {
        foreach (var idx in _indexes.Values)
            if (string.Equals(idx.TableName, tableName, StringComparison.OrdinalIgnoreCase))
                yield return idx;
    }

    public void AddTrigger(TriggerInfo trig) => _triggers[trig.Name] = trig;

    public bool TriggerExists(string name, string schema = "main")
        => _triggers.ContainsKey(name);

    public void DropTrigger(string name, string schema = "main")
        => _triggers.Remove(name);

    public IEnumerable<TriggerInfo> TriggersForTable(string table, TriggerEvent evt, TriggerTiming timing,
        IEnumerable<string>? updatedCols = null)
    {
        var updatedColSet = updatedCols != null
            ? new System.Collections.Generic.HashSet<string>(updatedCols, StringComparer.OrdinalIgnoreCase)
            : null;
        foreach (var tr in _triggers.Values)
        {
            if (!string.Equals(tr.Table, table, StringComparison.OrdinalIgnoreCase)) continue;
            if (tr.Event != evt || tr.Timing != timing) continue;
            if (evt == TriggerEvent.Update && tr.UpdateCols != null && tr.UpdateCols.Count > 0
                && updatedColSet != null
                && !tr.UpdateCols.Any(c => updatedColSet.Contains(c)))
                continue;
            yield return tr;
        }
    }
}

public class TriggerInfo
{
    public string Name = "";
    public string Schema = "main";
    public TriggerTiming Timing;
    public TriggerEvent Event;
    public string Table = "";
    public Expr? When;
    public List<Statement> Body = new();
    public List<string>? UpdateCols;
}
