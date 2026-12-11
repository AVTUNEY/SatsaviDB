using SatsaviDB.Compiler;
using SatsaviDB.IO;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Infrastructure.Statistics;
using SatsaviDB.Execution;

namespace SatsaviDB;

/// <summary>
/// Represents a connection to a Satsavi database.
/// </summary>
/// <remarks>
/// A connection owns its pager, caches, transaction state, and operation memory
/// budget. Instance members are synchronous and must not be used concurrently;
/// create separate connections for concurrent readers. Dispose the connection to
/// release file handles, locks, cached pages, and pooled resources.
/// </remarks>
public sealed partial class SatsaviConnection : IDisposable
{
    private const int DefaultPageCacheSizePages = 2_000;
    private static readonly StringInterningPool _stringPool = new();
    /// <summary>
    /// Gets or sets the process-wide factory used to resolve custom virtual file
    /// systems by name.
    /// </summary>
    /// <remarks>Set this before opening connections that require the custom VFS.</remarks>
    public static Func<string, IVirtualFileSystem>? VirtualFileSystemFactory { get; set; }

    private bool _open;
    private bool _disposed;
    private Exception? _poisonCause;
    private string? _openedDataSource;
    private int _activeOperation;
    private int _operationLeaseSequence;
    private long _dataChangeVersion;
    private CountingVfsMetrics? _storageIoMetrics;
    private IVirtualFileSystem? _openedVfs;
    private DatabaseEnvironment? _databaseEnvironment;
    private IDisposable? _writerOwnership;
    private TransientWriterLease? _activeTransientWriterLease;
    private int _transientWriterLeases;
    internal bool DeleteFilesOnDispose { get; set; }
    private BTree? _btree;
    private SatsaviTransaction? _currentTransaction;
    private TransactionContext? _transactionContext;
    private string? _cachedSchemaKey;
    private int _cachedSchemaVersion = -1;
    private long _observedWalVersion;
    private ulong _observedWalSequence;
    private uint _observedSchemaCookie;
    private string? _lastExactSelectSql;
    private string? _lastExactSelectNormalizedSql;
    private string? _lastExactSelectCacheKey;
    private Vdbe? _lastExactSelectTemplate;
    private int _lastExactSelectSchemaVersion = -1;
    private int _lastExactSelectStatisticsVersion = -1;
    private bool _lastExactSelectCaseSensitiveLike;
    private string? _lastJsonText;
    private System.Text.Json.JsonDocument? _lastJsonDocument;
    private byte[]? _lastJsonUtf8;
    private int _lastJsonUtf8Length;
    private readonly Dictionary<uint, long> _nextRowidCache = new();
    private readonly QueryPlanCache _queryPlanCache = new(256);
    private int _busyTimeout;
    private int _pageCacheSizePages = DefaultPageCacheSizePages;
    private readonly ExecutionMemoryBudget _executionMemory;
    /// <summary>
    /// Gets the mutable resource limits applied by this connection.
    /// </summary>
    public SatsaviResourceLimits ResourceLimits { get; }
    /// <summary>
    /// Gets temporary memory bytes.
    /// </summary>
    public long TemporaryMemoryBytes => _executionMemory.ConnectionBytes;
    /// <summary>
    /// Gets peak temporary memory bytes.
    /// </summary>
    public long PeakTemporaryMemoryBytes => _executionMemory.ConnectionPeakBytes;
    /// <summary>
    /// Gets current query memory bytes.
    /// </summary>
    public long CurrentQueryMemoryBytes => _executionMemory.QueryBytes;
    /// <summary>
    /// Gets current query peak memory bytes.
    /// </summary>
    public long CurrentQueryPeakMemoryBytes => _executionMemory.QueryPeakBytes;
    /// <summary>
    /// Gets or sets enable query plan cache.
    /// </summary>
    public bool EnableQueryPlanCache { get; set; } = true;
    internal QueryPlanCache QueryPlanCache => _queryPlanCache;
    /// <summary>
    /// Gets or sets the maximum lock wait, in milliseconds. Negative values are
    /// normalized to zero.
    /// </summary>
    public int BusyTimeout
    {
        get => _busyTimeout;
        set
        {
            _busyTimeout = Math.Max(0, value);
            _btree?.Bt?.Pager?.SetBusyTimeout(_busyTimeout);
        }
    }

    /// <summary>
    /// Gets or sets the maximum number of database pages retained by this
    /// connection's page cache. The setting may be applied before or after
    /// <see cref="Open"/>. Lowering it releases eligible cached pages.
    /// </summary>
    public int PageCacheSizePages
    {
        get => _btree?.GetCacheSize() ?? _pageCacheSizePages;
        set
        {
            if (value < 1)
                throw new ArgumentOutOfRangeException(nameof(PageCacheSizePages), value,
                    "Page cache size must be at least one page.");
            _pageCacheSizePages = value;
            _btree?.SetCacheSize(value);
        }
    }

    internal DatabaseSchema Schema { get; } = new();
    private Dictionary<string, SatsaviConnection> _attached = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets last insert rowid.
    /// </summary>
    public long LastInsertRowid { get; internal set; }
    /// <summary>
    /// Gets or sets changes.
    /// </summary>
    public long Changes { get; internal set; }
    /// <summary>
    /// Gets or sets total changes.
    /// </summary>
    public long TotalChanges { get; internal set; }
    /// <summary>
    /// Gets or sets in explicit transaction.
    /// </summary>
    public bool InExplicitTransaction { get; internal set; }
    /// <summary>
    /// Gets or sets deferred fk violations.
    /// </summary>
    public int DeferredFkViolations { get; internal set; }

    /// <summary>
    /// Gets or sets vdbe trace.
    /// </summary>
    public bool VdbeTrace { get; internal set; }
    /// <summary>
    /// Gets or sets vdbe listing.
    /// </summary>
    public bool VdbeListing { get; internal set; }
    /// <summary>
    /// Gets or sets query only.
    /// </summary>
    public bool QueryOnly { get; internal set; }
    /// <summary>
    /// Gets or sets parser trace.
    /// </summary>
    public bool ParserTrace { get; internal set; }
    /// <summary>
    /// Gets or sets case sensitive like.
    /// </summary>
    public bool CaseSensitiveLike { get; internal set; }
    /// <summary>
    /// Gets or sets recursive triggers.
    /// </summary>
    public bool RecursiveTriggers { get; internal set; } = true;
    /// <summary>
    /// Gets or sets writable schema.
    /// </summary>
    public bool WritableSchema { get; internal set; }
    /// <summary>
    /// Gets or sets read uncommitted.
    /// </summary>
    public bool ReadUncommitted { get; internal set; }
    /// <summary>
    /// Gets or sets defer foreign keys.
    /// </summary>
    public bool DeferForeignKeys { get; internal set; }
    /// <summary>
    /// Gets or sets auto vacuum.
    /// </summary>
    public int AutoVacuum { get; internal set; }
    /// <summary>
    /// Gets or sets locking mode.
    /// </summary>
    public string LockingMode { get; internal set; } = "normal";
    /// <summary>
    /// Gets or sets encoding.
    /// </summary>
    public string Encoding { get; internal set; } = "UTF-8";
    /// <summary>
    /// Gets or sets wal auto checkpoint.
    /// </summary>
    public int WalAutoCheckpoint { get; internal set; } = 1000;
    /// <summary>
    /// Gets or sets wal max frames.
    /// </summary>
    public int WalMaxFrames { get; set; } = SatsaviLimits.DefaultWalMaxFrames;
    /// <summary>
    /// Gets or sets background wal checkpoint.
    /// </summary>
    /// <remarks>Changes affect subsequent automatic checkpoint decisions.</remarks>
    public bool BackgroundWalCheckpoint { get; set; }
    /// <summary>
    /// Gets or sets diagnostic listener.
    /// </summary>
    /// <remarks>
    /// The listener runs synchronously on the operation thread. Listener
    /// exceptions are isolated and never change database behavior.
    /// </remarks>
    public Action<SatsaviDiagnosticEvent>? DiagnosticListener { get; set; }
    /// <summary>
    /// Gets or sets group commit delay milliseconds.
    /// </summary>
    public int GroupCommitDelayMilliseconds { get; set; } = -1;
    /// <summary>
    /// Gets or sets group commit max batch size.
    /// </summary>
    public int GroupCommitMaxBatchSize { get; set; } = 64;
    /// <summary>
    /// Gets synchronous.
    /// </summary>
    public int Synchronous
    {
        get => _synchronous;
        internal set
        {
            _synchronous = Math.Clamp(value, 0, 3);
            _btree?.SetSynchronous(_synchronous);
        }
    }
    private int _synchronous = 2;
    /// <summary>
    /// FULL is the production default. In WAL mode NORMAL publishes commits
    /// without an fsync per transaction, improving latency while allowing the
    /// newest commits to be lost after an operating-system or power failure.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The assigned value is not a supported durability mode.</exception>
    public SatsaviDurabilityMode DurabilityMode
    {
        get => (SatsaviDurabilityMode)Synchronous;
        set
        {
            if ((uint)value > (uint)SatsaviDurabilityMode.Extra)
                throw new ArgumentOutOfRangeException(
                    nameof(value), value, "Unsupported durability mode.");
            Synchronous = (int)value;
        }
    }
    /// <summary>
    /// Gets or sets verify integrity on open.
    /// </summary>
    public bool VerifyIntegrityOnOpen { get; set; }

    /// <summary>
    /// Gets or sets last fts query.
    /// </summary>
    public string? LastFtsQuery { get; internal set; }
    /// <summary>
    /// Gets or sets last fts rowid.
    /// </summary>
    public long? LastFtsRowid { get; internal set; }
    internal string? LastFtsMatchTable { get; private set; }
    internal HashSet<long>? LastFtsMatchRows { get; private set; }
    private byte[]? _lastFtsMatchTableUtf8;
    private byte[]? _lastFtsQueryUtf8;

    internal void RefreshTableStatistics()
    {
        if (_btree == null) return;

        foreach (var table in Schema.Tables)
        {
            if (table.RootPage <= 0 || table.IsView || table.IsFts5 || table.IsRTree ||
                table.IsFts5Vocab ||
                string.Equals(table.Name, SchemaTableNames.Master,
                    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(table.Name, SchemaTableNames.StatTable1,
                    StringComparison.OrdinalIgnoreCase))
                continue;

            var openRc = _btree.OpenCursor(
                out var cur, (uint)table.RootPage, wrFlag: false, keyInfo: null);
            if (openRc != ResultCode.OK || cur == null)
                throw new SatsaviException(
                    $"Cannot analyze table '{table.Name}'.", openRc);

            long rowCount = 0;
            try
            {
                var rc = cur.First(out int empty);
                if (rc != ResultCode.OK)
                    throw new SatsaviException(
                        $"Cannot position table '{table.Name}' for ANALYZE.", rc);
                while (empty == 0 && !cur.Eof())
                {
                    rowCount++;
                    rc = cur.Next(0);
                    if (rc != ResultCode.OK)
                        throw new SatsaviException(
                            $"Cannot scan table '{table.Name}' for ANALYZE.", rc);
                }
            }
            finally
            {
                cur.Close();
            }

            var statistics = new TableStatistics(table.Name)
            {
                RowCount = rowCount
            };
            table.Statistics = statistics;
            GlobalConfig.Instance.Statistics.RecordTableStatistics(statistics);
        }
    }

    private void LoadSchema()
    {
        var schemaStrings = new SchemaStringCache();
        Schema.AddTable(new TableInfo
        {
            Name = "satsavi_master",
            Schema = "main",
            RootPage = 1,
            Columns =
            {
                new ColumnInfo { Name = "type",     TypeName = "TEXT",    Index = 0 },
                new ColumnInfo { Name = "name",     TypeName = "TEXT",    Index = 1 },
                new ColumnInfo { Name = "tbl_name", TypeName = "TEXT",    Index = 2 },
                new ColumnInfo { Name = "rootpage", TypeName = "INTEGER", Index = 3 },
                new ColumnInfo { Name = "sql",      TypeName = "TEXT",    Index = 4 },
            },
        });

        var indexRows = new List<(string Name, string Sql, int RootPage)>();
            using var cmd = new SatsaviCommand { Connection = this, BypassOperationLease = true };
            cmd.CommandText = "SELECT type, name, tbl_name, rootpage, sql FROM satsavi_master";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string? type = reader.IsDBNull(0) ? null : reader.GetString(0);
                string? name = reader.IsDBNull(1) ? null : reader.GetString(1);
                long rootPage = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);
                string? sql = reader.IsDBNull(4) ? null : reader.GetString(4);

                if (sql == null || name == null) continue;
                if (string.Equals(type, "table", StringComparison.OrdinalIgnoreCase))
                {
                    if (rootPage <= 0 || rootPage > int.MaxValue)
                        throw new SatsaviException($"Malformed schema row for table '{name}': invalid root page {rootPage}.", ResultCode.Corrupt);

                    if (Schema.FindTable(name) != null)
                        throw new SatsaviException($"Malformed schema: duplicate table '{name}'.", ResultCode.Corrupt);

                    TableInfo? ti;
                    if (!TryParseSimpleCreateTable(
                            sql, name, (int)rootPage, ref schemaStrings, out ti))
                        ti = ParseCreateTable(sql, name, (int)rootPage);
                    if (ti == null)
                        throw new SatsaviException($"Malformed schema row for table '{name}'.", ResultCode.Corrupt);
                    Schema.AddTable(ti);
                }
                else if (string.Equals(type, "index", StringComparison.OrdinalIgnoreCase))
                {
                    if (rootPage < 0 || rootPage > int.MaxValue)
                        throw new SatsaviException($"Malformed schema row for index '{name}': invalid root page {rootPage}.", ResultCode.Corrupt);
                    indexRows.Add((name, sql, (int)rootPage));
                }
            }

            for (int i = 0; i < indexRows.Count; i++)
            {
                var idx = ParseCreateIndex(indexRows[i].Sql, indexRows[i].Name, indexRows[i].RootPage);
                if (idx == null)
                    throw new SatsaviException($"Malformed schema row for index '{indexRows[i].Name}'.", ResultCode.Corrupt);
                if (Schema.FindIndex(idx.Name) != null)
                    throw new SatsaviException($"Malformed schema: duplicate index '{idx.Name}'.", ResultCode.Corrupt);
                Schema.AddIndex(idx);
                if (idx.RootPage > 0)
                {
                    // Persistent indexes are opened through native B-tree
                    // cursors. Do not duplicate every entry during database
                    // open; diagnostics and ANALYZE materialize on demand.
                    idx.MarkStorageStale();
                }
                else if (CanRebuildSimpleIndex(idx))
                {
                    RebuildSimpleIndexEntries(idx);
                }
                else
                {
                    // Legacy rootpage=0 expression/partial indexes were never
                    // persisted and remain unavailable after reopen.
                    Schema.DropIndex(idx.Name);
                }
            }
    }

    private IndexInfo? ParseCreateIndex(string sql, string name, int rootPage)
    {
        try
        {
            var stmt = new Parser(sql, _stringPool, ResourceLimits).ParseOne();
            if (stmt is not CreateIndexStmt ci) return null;

            var table = Schema.FindTable(ci.Table, ci.Schema ?? "main");
            if (table == null)
                throw new SatsaviException($"Malformed schema row for index '{name}': table '{ci.Table}' does not exist.", ResultCode.Corrupt);

            var idx = new IndexInfo
            {
                Name = ci.Index.Length > 0 ? ci.Index : name,
                TableName = ci.Table,
                TableRootPage = table.RootPage,
                RootPage = rootPage,
                Unique = ci.Unique,
                WhereExpr = ci.Where,
            };

            for (int i = 0; i < ci.Columns.Count; i++)
            {
                var indexedColumn = ci.Columns[i];
                bool isExpr = indexedColumn.Expr != null && indexedColumn.Expr.Kind != ExprKind.Column;
                string colName = isExpr ? "" : (indexedColumn.Expr?.Name ?? "");
                idx.Columns.Add(colName);
                int colIdx = isExpr ? -1 : table.ColumnIndex(colName);
                idx.ColumnIndexes.Add(colIdx < 0 ? 0 : colIdx);
                idx.Descending.Add(indexedColumn.Desc);
                idx.ColumnExprs.Add(isExpr ? indexedColumn.Expr : null);
            }

            return idx;
        }
        catch (Exception exception) when (exception is SatsaviParseException or
            ArgumentException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    private void RebuildSimpleIndexEntries(IndexInfo idx)
    {
        var entries = BuildSimpleIndexEntries(idx);
        if (entries == null)
            return;

        idx.Entries.Clear();
        idx.Entries.AddRange(entries);
        idx.InvalidateExactKeyCache();
    }

    internal void AppendIndexIntegrityErrors(System.Text.StringBuilder sb)
    {
        foreach (var idx in Schema.AllIndexes())
        {
            EnsurePersistentIndexCurrent(idx);
            if (!CanRebuildSimpleIndex(idx))
                continue;

            if (!ValidateSimpleIndexEntries(idx, out int expectedCount, out bool missingEntry))
            {
                AppendIntegrityError(sb, $"Index \"{idx.Name}\" references missing table \"{idx.TableName}\"");
                continue;
            }

            if (idx.Entries.Count != expectedCount)
            {
                AppendIntegrityError(sb, $"Index \"{idx.Name}\" entry count mismatch: expected {expectedCount}, found {idx.Entries.Count}");
                continue;
            }

            if (missingEntry)
                AppendIntegrityError(sb, $"Index \"{idx.Name}\" contains an entry mismatch");
        }
    }

    private bool ValidateSimpleIndexEntries(
        IndexInfo idx,
        out int expectedCount,
        out bool missingEntry)
    {
        expectedCount = 0;
        missingEntry = false;
        var table = Schema.FindTable(idx.TableName);
        if (table == null || idx.Columns.Count == 0)
            return false;

        var sql = new System.Text.StringBuilder();
        sql.Append("SELECT rowid");
        for (int i = 0; i < idx.Columns.Count; i++)
            sql.Append(", ").Append(QuoteIdentifier(idx.Columns[i]));
        sql.Append(" FROM ").Append(QuoteIdentifier(idx.TableName));

        var keys = new Mem[idx.Columns.Count];
        try
        {
            using var cmd = new SatsaviCommand
            {
                Connection = this,
                CommandText = sql.ToString(),
                BypassOperationLease = true
            };
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long rowid = reader.GetInt64(0);
                for (int i = 0; i < keys.Length; i++)
                {
                    keys[i].Release();
                    keys[i] = ReadMem(reader, i + 1);
                }

                expectedCount++;
                if (idx.FindExact(keys, rowid, keys.Length) < 0)
                    missingEntry = true;
            }
            return true;
        }
        finally
        {
            for (int i = 0; i < keys.Length; i++)
                keys[i].Release();
        }
    }

    internal void AppendBTreeIntegrityErrors(System.Text.StringBuilder sb)
    {
        if (_btree == null)
            return;

        var roots = new List<uint> { 1 };
        foreach (var table in Schema.AllTables())
        {
            if (table.RootPage <= 0 || table.IsView || table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
                continue;

            var root = (uint)table.RootPage;
            if (!roots.Contains(root))
                roots.Add(root);
        }
        foreach (var index in Schema.AllIndexes())
        {
            if (index.RootPage <= 0) continue;
            var root = (uint)index.RootPage;
            if (!roots.Contains(root)) roots.Add(root);
        }

        var rc = _btree.IntegrityCheck(roots.ToArray(), maxErr: 100, out var nErr, out var msg);
        if (rc != ResultCode.OK)
        {
            AppendIntegrityError(sb, $"B-tree integrity check failed: {rc}");
            return;
        }

        if (nErr > 0 && !string.IsNullOrEmpty(msg))
            AppendIntegrityError(sb, msg);
    }

    private List<IndexEntry>? BuildSimpleIndexEntries(IndexInfo idx)
    {
        var table = Schema.FindTable(idx.TableName);
        if (table == null || idx.Columns.Count == 0)
            return null;

        var sql = new System.Text.StringBuilder();
        sql.Append("SELECT rowid");
        for (int i = 0; i < idx.Columns.Count; i++)
            sql.Append(", ").Append(QuoteIdentifier(idx.Columns[i]));
        sql.Append(" FROM ").Append(QuoteIdentifier(idx.TableName));

        var entries = new List<IndexEntry>();
        using var cmd = new SatsaviCommand
        {
            Connection = this,
            CommandText = sql.ToString(),
            BypassOperationLease = true
        };
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            long rowid = reader.GetInt64(0);
            var keys = new Mem[idx.Columns.Count];
            for (int i = 0; i < keys.Length; i++)
                keys[i] = ReadMem(reader, i + 1);

            int pos = FindInsertPos(entries, keys, rowid, keys.Length);
            var entry = new IndexEntry(keys, rowid);
            if (pos == entries.Count)
                entries.Add(entry);
            else
                entries.Insert(pos, entry);
        }

        return entries;
    }

    private static void AppendIntegrityError(System.Text.StringBuilder sb, string message)
    {
        if (sb.Length > 0) sb.Append('\n');
        sb.Append(message);
    }

    private static int FindInsertPos(List<IndexEntry> entries, Mem[] keys, long rowid, int nSearch)
    {
        int lo = 0;
        int hi = entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            var entry = entries[mid];
            int cmp = IndexInfo.CompareKeys(entry.Keys, keys, nSearch);
            if (cmp < 0 || (cmp == 0 && entry.Rowid < rowid))
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    private static bool CanRebuildSimpleIndex(IndexInfo idx)
    {
        if (idx.WhereExpr != null || idx.Columns.Count == 0)
            return false;

        for (int i = 0; i < idx.ColumnExprs.Count; i++)
            if (idx.ColumnExprs[i] != null)
                return false;

        return true;
    }

    private static Mem ReadMem(SatsaviDataReader reader, int ordinal)
    {
        var mem = new Mem();
        switch (reader.GetColumnType(ordinal))
        {
            case ColumnType.Null:
                mem.SetNull();
                break;
            case ColumnType.Integer:
                mem.SetInt64(reader.GetInt64(ordinal));
                break;
            case ColumnType.Float:
                mem.SetDouble(reader.GetDouble(ordinal));
                break;
            case ColumnType.Text:
                var text = reader.GetString(ordinal) ?? "";
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                mem.SetString(bytes, bytes.Length);
                break;
            case ColumnType.Blob:
                var blob = reader.GetBlob(ordinal) ?? Array.Empty<byte>();
                mem.SetBlob(blob.ToArray(), blob.Length);
                break;
            default:
                mem.SetNull();
                break;
        }
        return mem;
    }

    private static string QuoteIdentifier(string name)
        => "\"" + name.Replace("\"", "\"\"") + "\"";

    private TableInfo? ParseCreateTable(string sql, string name, int rootPage)
    {
        try
        {
            var stmt = new Parser(sql, _stringPool, ResourceLimits).ParseOne();
            if (stmt is not CreateTableStmt ct) return null;

            var ti = new TableInfo
            {
                Name = ct.Table.Length > 0 ? ct.Table : name,
                Schema = ct.Schema ?? "main",
                RootPage = rootPage,
                IsView = ct.IsView,
                ViewSql = ct.IsView && ct.AsSelect != null
                    ? StatementSerializer.SelectToSql(ct.AsSelect)
                    : null,
                WithoutRowid = ct.WithoutRowId,
                IsStrict = ct.Strict,
            };
            for (int i = 0; i < ct.Columns.Count; i++)
            {
                var col = ct.Columns[i];
                ti.Columns.Add(new ColumnInfo
                {
                    Name = col.Name,
                    TypeName = col.TypeName ?? "TEXT",
                    Index = i,
                    NotNull = col.NotNull,
                    PrimaryKey = col.PrimaryKey,
                    Collation = col.Collation,
                    GeneratedExpr = col.GeneratedExpr,
                    IsStored = col.IsStored,
                    IsGenerated = col.IsGenerated,
                    DefaultExpr = col.DefaultExpr,
                });
                if (col.PrimaryKey && ti.PkColumnIndex < 0)
                    ti.PkColumnIndex = i;
                if (col.CheckExpr != null)
                    ti.CheckExprs.Add(col.CheckExpr);
                if (col.FkTable != null)
                {
                    ti.ForeignKeys.Add(new ForeignKeyInfo
                    {
                        LocalColIndex = i,
                        ParentTable = col.FkTable,
                        ParentColName = col.FkColumn,
                        OnDelete = col.FkOnDelete,
                        OnUpdate = col.FkOnUpdate,
                        Deferrable = col.FkDeferrable,
                        InitiallyDeferred = col.FkInitiallyDeferred,
                    });
                }
            }

            foreach (var constraint in ct.Constraints)
            {
                if (constraint.Type == TableConstraint.Kind.PrimaryKey &&
                    ti.PkColumnIndex < 0 && constraint.Columns.Count > 0)
                {
                    ti.PkColumnIndex = ti.ColumnIndex(constraint.Columns[0]);
                }
                else if (constraint.Type == TableConstraint.Kind.Check &&
                    constraint.CheckExpr != null)
                {
                    ti.CheckExprs.Add(constraint.CheckExpr);
                }
                else if (constraint.Type == TableConstraint.Kind.ForeignKey &&
                    constraint.FkTable != null)
                {
                    for (int i = 0; i < constraint.Columns.Count; i++)
                    {
                        ti.ForeignKeys.Add(new ForeignKeyInfo
                        {
                            LocalColIndex = ti.ColumnIndex(constraint.Columns[i]),
                            ParentTable = constraint.FkTable,
                            ParentColName = constraint.FkColumns != null &&
                                i < constraint.FkColumns.Count
                                    ? constraint.FkColumns[i]
                                    : null,
                            OnDelete = constraint.FkOnDelete,
                            OnUpdate = constraint.FkOnUpdate,
                            Deferrable = constraint.FkDeferrable,
                            InitiallyDeferred = constraint.FkInitiallyDeferred,
                        });
                    }
                }
            }
            return ti;
        }
        catch (Exception exception) when (exception is SatsaviParseException or
            ArgumentException or InvalidOperationException or OverflowException)
        {
            return null;
        }
    }

    private static bool TryParseSimpleCreateTable(
        string sql,
        string fallbackName,
        int rootPage,
        ref SchemaStringCache schemaStrings,
        out TableInfo? table)
    {
        table = null;
        ReadOnlySpan<char> text = sql.AsSpan().Trim();
        const string Prefix = "CREATE TABLE ";
        if (!text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        text = text[Prefix.Length..].TrimStart();
        int open = text.IndexOf('(');
        if (open <= 0)
            return false;
        ReadOnlySpan<char> tableName = text[..open].Trim();
        if (!IsSimpleIdentifier(tableName))
            return false;

        int close = text.LastIndexOf(')');
        if (close <= open || !text[(close + 1)..].Trim().IsEmpty)
            return false;
        ReadOnlySpan<char> columns = text[(open + 1)..close];
        if (columns.IndexOf('(') >= 0 || columns.IndexOf(')') >= 0 ||
            columns.IndexOf('"') >= 0 || columns.IndexOf('\'') >= 0 ||
            columns.IndexOf('`') >= 0 || columns.IndexOf('[') >= 0 ||
            columns.IndexOf(']') >= 0)
            return false;

        int columnCount = 1;
        for (int i = 0; i < columns.Length; i++)
            if (columns[i] == ',') columnCount++;

        var parsed = new TableInfo
        {
            Name = tableName.Equals(fallbackName, StringComparison.Ordinal)
                ? fallbackName
                : tableName.ToString(),
            Schema = "main",
            RootPage = rootPage,
            Columns = new List<ColumnInfo>(columnCount),
        };

        int columnIndex = 0;
        while (!columns.IsEmpty)
        {
            int comma = columns.IndexOf(',');
            ReadOnlySpan<char> definition = (comma >= 0 ? columns[..comma] : columns).Trim();
            columns = comma >= 0 ? columns[(comma + 1)..] : default;
            if (definition.IsEmpty ||
                !TryReadSimpleToken(ref definition, out var columnName) ||
                !TryReadSimpleToken(ref definition, out var typeName) ||
                !IsSimpleIdentifier(columnName) ||
                !IsSimpleIdentifier(typeName) ||
                !TryParseSimpleColumnTail(
                    definition,
                    out bool notNull,
                    out bool primaryKey))
            {
                return false;
            }

            var column = new ColumnInfo
            {
                Name = schemaStrings.GetOrAdd(columnName),
                TypeName = schemaStrings.GetOrAdd(typeName),
                Index = columnIndex++,
                NotNull = notNull,
                PrimaryKey = primaryKey,
            };
            parsed.Columns.Add(column);
            if (primaryKey && parsed.PkColumnIndex < 0)
                parsed.PkColumnIndex = column.Index;
        }

        if (parsed.Columns.Count == 0)
            return false;
        table = parsed;
        return true;
    }

    /// <summary>
    /// Shares the small set of column names and type names that commonly repeat
    /// while one schema is loaded. The cache is deliberately local to an open so
    /// arbitrary user identifiers are not retained process-wide.
    /// </summary>
    private struct SchemaStringCache
    {
        private string? _first;
        private string? _second;
        private string? _third;
        private string? _fourth;
        private int _count;

        public string GetOrAdd(ReadOnlySpan<char> value)
        {
            for (int i = 0; i < _count; i++)
            {
                string existing = i switch
                {
                    0 => _first!,
                    1 => _second!,
                    2 => _third!,
                    _ => _fourth!,
                };
                if (value.Equals(existing, StringComparison.Ordinal))
                    return existing;
            }

            string created = value.ToString();
            switch (_count)
            {
                case 0: _first = created; break;
                case 1: _second = created; break;
                case 2: _third = created; break;
                case 3: _fourth = created; break;
                default: return created;
            }
            _count++;
            return created;
        }
    }

    private static bool TryReadSimpleToken(
        ref ReadOnlySpan<char> input,
        out ReadOnlySpan<char> token)
    {
        input = input.TrimStart();
        int end = 0;
        while (end < input.Length && !char.IsWhiteSpace(input[end]))
            end++;
        token = input[..end];
        input = input[end..];
        return !token.IsEmpty;
    }

    private static bool IsSimpleIdentifier(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty || !(char.IsLetter(value[0]) || value[0] == '_'))
            return false;
        for (int i = 1; i < value.Length; i++)
            if (!(char.IsLetterOrDigit(value[i]) || value[i] is '_' or '$'))
                return false;
        return true;
    }

    private static bool TryParseSimpleColumnTail(
        ReadOnlySpan<char> tail,
        out bool notNull,
        out bool primaryKey)
    {
        notNull = false;
        primaryKey = false;
        tail = tail.Trim();
        while (!tail.IsEmpty)
        {
            if (tail.StartsWith("PRIMARY KEY", StringComparison.OrdinalIgnoreCase))
            {
                primaryKey = true;
                tail = tail["PRIMARY KEY".Length..].TrimStart();
            }
            else if (tail.StartsWith("NOT NULL", StringComparison.OrdinalIgnoreCase))
            {
                notNull = true;
                tail = tail["NOT NULL".Length..].TrimStart();
            }
            else if (tail.StartsWith("UNIQUE", StringComparison.OrdinalIgnoreCase))
                tail = tail["UNIQUE".Length..].TrimStart();
            else
                return false;
        }
        return true;
    }

    internal bool TryGetCachedFtsMatch(string tableName, string query, out HashSet<long>? matches)
    {
        if (string.Equals(LastFtsMatchTable, tableName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(LastFtsQuery, query, StringComparison.Ordinal))
        {
            matches = LastFtsMatchRows;
            return matches != null;
        }

        matches = null;
        return false;
    }

    internal bool TryGetCachedFtsMatch(
        ReadOnlySpan<byte> tableName, ReadOnlySpan<byte> query, out HashSet<long>? matches)
    {
        if (_lastFtsMatchTableUtf8 != null && _lastFtsQueryUtf8 != null &&
            tableName.SequenceEqual(_lastFtsMatchTableUtf8) &&
            query.SequenceEqual(_lastFtsQueryUtf8))
        {
            matches = LastFtsMatchRows;
            return matches != null;
        }

        matches = null;
        return false;
    }

    internal bool TryGetCachedFtsMatch(
        string tableName, ReadOnlySpan<byte> query, out HashSet<long>? matches)
    {
        if (string.Equals(LastFtsMatchTable, tableName, StringComparison.OrdinalIgnoreCase) &&
            _lastFtsQueryUtf8 != null &&
            query.SequenceEqual(_lastFtsQueryUtf8))
        {
            matches = LastFtsMatchRows;
            return matches != null;
        }

        matches = null;
        return false;
    }

    internal void CacheFtsMatch(string tableName, string query, HashSet<long> matches)
    {
        LastFtsMatchTable = tableName;
        LastFtsQuery = query;
        LastFtsMatchRows = matches;
        _lastFtsMatchTableUtf8 = System.Text.Encoding.UTF8.GetBytes(tableName);
        _lastFtsQueryUtf8 = System.Text.Encoding.UTF8.GetBytes(query);
    }

    internal void InvalidateFtsCaches()
    {
        LastFtsQuery = null;
        LastFtsRowid = null;
        LastFtsMatchTable = null;
        LastFtsMatchRows = null;
        _lastFtsMatchTableUtf8 = null;
        _lastFtsQueryUtf8 = null;
    }

    internal bool TryGetCachedJsonDocument(
        string text, out System.Text.Json.JsonDocument? document)
    {
        if (_lastJsonDocument != null &&
            string.Equals(_lastJsonText, text, StringComparison.Ordinal))
        {
            document = _lastJsonDocument;
            return true;
        }

        _lastJsonDocument?.Dispose();
        _lastJsonDocument = null;
        _lastJsonText = null;
        _lastJsonUtf8Length = 0;
        try
        {
            document = System.Text.Json.JsonDocument.Parse(text);
            _lastJsonText = text;
            _lastJsonDocument = document;
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            document = null;
            return false;
        }
    }

    internal bool TryGetCachedJsonDocument(
        ReadOnlySpan<byte> utf8, out System.Text.Json.JsonDocument? document)
    {
        if (_lastJsonDocument != null &&
            _lastJsonUtf8 != null &&
            _lastJsonUtf8Length == utf8.Length &&
            utf8.SequenceEqual(_lastJsonUtf8.AsSpan(0, _lastJsonUtf8Length)))
        {
            document = _lastJsonDocument;
            return true;
        }

        _lastJsonDocument?.Dispose();
        _lastJsonDocument = null;
        _lastJsonText = null;
        if (_lastJsonUtf8 == null || _lastJsonUtf8.Length < utf8.Length)
        {
            if (_lastJsonUtf8 != null)
                System.Buffers.ArrayPool<byte>.Shared.Return(_lastJsonUtf8);
            _lastJsonUtf8 = System.Buffers.ArrayPool<byte>.Shared.Rent(
                Math.Max(utf8.Length, 64));
        }
        utf8.CopyTo(_lastJsonUtf8);
        _lastJsonUtf8Length = utf8.Length;

        try
        {
            document = System.Text.Json.JsonDocument.Parse(
                _lastJsonUtf8.AsMemory(0, _lastJsonUtf8Length));
            _lastJsonDocument = document;
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            document = null;
            return false;
        }
    }

    internal int EnterOperation()
    {
        int lease = NextOperationLease();
        if (Interlocked.CompareExchange(ref _activeOperation, lease, 0) != 0)
            throw new InvalidOperationException(
                "Concurrent operations on one SatsaviConnection are not supported. Use a separate connection per concurrent operation.");
        try
        {
            _executionMemory.BeginQuery();
        }
        catch
        {
            Interlocked.CompareExchange(ref _activeOperation, 0, lease);
            throw;
        }
        return lease;
    }

    internal void ExitOperation(int lease)
    {
        if (lease == 0 || Volatile.Read(ref _activeOperation) != lease)
            return;
        _executionMemory.EndQuery();
        Interlocked.CompareExchange(ref _activeOperation, 0, lease);
    }

    private int NextOperationLease()
    {
        int lease;
        do
        {
            lease = Interlocked.Increment(ref _operationLeaseSequence);
        } while (lease == 0);
        return lease;
    }

    internal ExecutionMemoryBudget ExecutionMemory => _executionMemory;
    internal long DataChangeVersion => _dataChangeVersion;
    internal void NoteDataChange() => _dataChangeVersion++;
    internal long StorageCacheClearCount => _btree?.CacheClearCount ?? 0;
    internal bool TryTakeCachedNextRowid(uint rootPage, out long rowid)
    {
        if (_nextRowidCache.TryGetValue(rootPage, out rowid))
        {
            _nextRowidCache[rootPage] = rowid + 1;
            return true;
        }

        rowid = 0;
        return false;
    }

    internal void NoteInsertedRowid(uint rootPage, long rowid)
    {
        if (!_nextRowidCache.TryGetValue(rootPage, out var next) || rowid >= next)
            _nextRowidCache[rootPage] = rowid + 1;
    }

    internal void InvalidateRowidCache(uint rootPage)
    {
        _nextRowidCache.Remove(rootPage);
    }

    /// <summary>
    /// Executes the non query operation.
    /// </summary>
    public int ExecuteNonQuery(string sql)
    {
        using var cmd = CreateCommand(sql);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Executes the scalar operation.
    /// </summary>
    public object? ExecuteScalar(string sql)
    {
        using var cmd = CreateCommand(sql);
        return cmd.ExecuteScalar();
    }

    /// <summary>
    /// Executes the query operation.
    /// </summary>
    public List<Dictionary<string, object?>> ExecuteQuery(string sql)
    {
        using var cmd = CreateCommand(sql);
        using var rdr = cmd.ExecuteReader();
        var results = new List<Dictionary<string, object?>>();
        foreach (var row in rdr.Rows())
            results.Add(row);
        return results;
    }

    /// <summary>
    /// Performs the backup database operation.
    /// </summary>
    /// <remarks>
    /// The copy is staged and atomically replaces an existing backup file only
    /// after successful completion. Cancellation is cooperative and never
    /// publishes the staging file.
    /// </remarks>
    public void BackupDatabase(
        string destinationPath,
        IProgress<SatsaviBackupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (InExplicitTransaction)
            throw new InvalidOperationException("Cannot back up while this connection has an active transaction.");
        YieldWriterOwnership();

        string fullPath = Path.GetFullPath(destinationPath);
        string directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        string staged = Path.Combine(directory,
            $".{Path.GetFileName(fullPath)}.backup-{Guid.NewGuid():N}.tmp");
        int lease = EnterOperation();
        try
        {
            var rc = _btree?.BackupTo(staged, progress, cancellationToken) ?? ResultCode.Misuse;
            if (rc != ResultCode.OK)
                throw new SatsaviException($"Cannot back up database to '{fullPath}'.", rc);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staged, fullPath, overwrite: true);
        }
        finally
        {
            ExitOperation(lease);
            DeleteRestoreArtifacts(staged);
        }
    }

    /// <summary>
    /// Gets storage metrics.
    /// </summary>
    public SatsaviStorageMetrics GetStorageMetrics()
    {
        EnsureOpen();
        // Refresh this connection's stable pager so WAL counters describe the
        // currently published head rather than its last statement snapshot.
        _btree?.RefreshReadSnapshot();
        var pager = _btree?.Bt?.Pager;
        var storage = pager?.OperationalMetrics() ?? default;
        var io = _storageIoMetrics?.Snapshot() ?? default;
        var environment = _databaseEnvironment?.Metrics() ?? default;
        return new SatsaviStorageMetrics(
            storage.WalFrames, storage.WalBytes,
            storage.CheckpointAttempts, storage.CheckpointCompletions,
            storage.CheckpointBusy, storage.Recoveries,
            storage.LockContentions, storage.LockWaitMilliseconds,
            io.ReadCalls, io.WriteCalls, io.SyncCalls,
            io.BytesRead, io.BytesWritten)
        {
            WalBytesAppended = storage.WalBytesAppended,
            ActiveConnections = environment.ActiveConnections,
            WaitingWriters = environment.WaitingWriters,
            PeakWaitingWriters = environment.PeakWaitingWriters,
            WriterAdmissions = environment.WriterAdmissions,
            WriterQueueWaitMilliseconds = environment.WriterQueueWaitMilliseconds,
            WriterQueueWaitMicroseconds = environment.WriterQueueWaitMicroseconds,
            BackgroundCheckpointRequests = environment.BackgroundCheckpointRequests,
            BackgroundCheckpointRuns = environment.BackgroundCheckpointRuns,
            BackgroundCheckpointCompletions = environment.BackgroundCheckpointCompletions,
            BackgroundCheckpointBusy = environment.BackgroundCheckpointBusy,
            BackgroundCheckpointFailures = environment.BackgroundCheckpointFailures,
            GroupCommitSubmissions = environment.GroupCommitSubmissions,
            GroupCommitBatches = environment.GroupCommitBatches,
            GroupCommitDirectCommits = environment.GroupCommitDirectCommits,
            GroupCommitMaxBatchSize = environment.GroupCommitMaxBatchSize,
            GroupCommitBarrierMilliseconds = environment.GroupCommitBarrierMilliseconds,
            GroupCommitCollectionWaitMilliseconds = environment.GroupCommitCollectionWaitMilliseconds,
            FullSyncCalls = io.FullSyncCalls,
            WalFrameWriteMicroseconds = storage.WalFrameWriteMicroseconds,
            WalSyncMicroseconds = storage.WalSyncMicroseconds,
            WalStageMicroseconds = storage.WalStageMicroseconds,
            WalPublishMicroseconds = storage.WalPublishMicroseconds,
            SnapshotRefreshMicroseconds = storage.SnapshotRefreshMicroseconds,
            WalLockHoldMicroseconds = storage.WalLockHoldMicroseconds,
            CacheHits = storage.CacheHits,
            CacheMisses = storage.CacheMisses,
            CacheEvictions = storage.CacheEvictions,
            DirtyPages = storage.DirtyPages,
            CachedPages = storage.CachedPages,
            BTreeSplits = Interlocked.Read(ref _btree!.Bt!.SplitCount),
            CheckpointPages = storage.CheckpointPages,
            WalBackpressureEvents = environment.WalBackpressureEvents,
            WalBackpressureWaitMilliseconds = environment.WalBackpressureWaitMilliseconds,
            WalBackpressureTimeouts = environment.WalBackpressureTimeouts,
        };
    }

    /// <summary>
    /// Performs the checkpoint operation.
    /// </summary>
    /// <remarks>
    /// Cancellation is observed before and after the synchronous storage
    /// checkpoint; it does not interrupt a checkpoint already inside the VFS.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not supported.</exception>
    public SatsaviCheckpointResult Checkpoint(
        SatsaviCheckpointMode mode = SatsaviCheckpointMode.Passive,
        IProgress<SatsaviCheckpointProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        if ((uint)mode > (uint)SatsaviCheckpointMode.Truncate)
            throw new ArgumentOutOfRangeException(
                nameof(mode), mode, "Unsupported checkpoint mode.");
        int lease = EnterOperation();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            int initialFrames = _btree?.WalFrameCount ?? 0;
            progress?.Report(new SatsaviCheckpointProgress(
                mode, initialFrames, 0, Completed: false));
            ReportDiagnostic(SatsaviDiagnosticKind.CheckpointStarted,
                $"{mode} checkpoint started.");
            int logFrames = 0;
            int checkpointedPages = 0;
            var rc = _btree is null
                ? ResultCode.OK
                : _btree.Checkpoint((int)mode, out logFrames,
                    out checkpointedPages);
            cancellationToken.ThrowIfCancellationRequested();
            bool busy = rc == ResultCode.Busy;
            progress?.Report(new SatsaviCheckpointProgress(
                mode, logFrames, checkpointedPages, Completed: !busy));
            if (rc == ResultCode.OK || busy)
            {
                ReportDiagnostic(busy
                        ? SatsaviDiagnosticKind.CheckpointBusy
                        : SatsaviDiagnosticKind.CheckpointCompleted,
                    busy ? $"{mode} checkpoint is blocked."
                        : $"{mode} checkpoint completed.");
            }
            else
            {
                ReportDiagnostic(SatsaviDiagnosticKind.OperationFailed,
                    $"{mode} checkpoint failed: {rc}.", rc,
                    operation: "checkpoint");
                throw CreateStorageException($"{mode} checkpoint failed", rc,
                    "checkpoint");
            }
            return new SatsaviCheckpointResult(
                busy, logFrames, checkpointedPages, mode);
        }
        finally
        {
            ExitOperation(lease);
        }
    }

    /// <summary>
    /// Gets health snapshot.
    /// </summary>
    public SatsaviDatabaseHealth GetHealthSnapshot()
    {
        var metrics = GetStorageMetrics();
        bool hardLimitReached = WalMaxFrames > 0 &&
            metrics.WalFrames >= WalMaxFrames;
        bool healthy = !hardLimitReached &&
            metrics.BackgroundCheckpointFailures == 0;
        string status = hardLimitReached
            ? "wal-backpressure"
            : metrics.BackgroundCheckpointFailures > 0
                ? "checkpoint-failures"
                : metrics.CheckpointBusy > 0 && metrics.WalFrames >= WalAutoCheckpoint
                    ? "checkpoint-delayed"
                    : "ok";
        return new SatsaviDatabaseHealth(
            healthy, status, metrics.WalFrames, metrics.WalBytes,
            WalAutoCheckpoint, WalMaxFrames, metrics.WaitingWriters,
            metrics.CheckpointBusy, metrics.Recoveries,
            metrics.FullSyncCalls,
            Synchronous switch
            {
                <= 0 => "OFF",
                1 => "NORMAL",
                2 => "FULL",
                _ => "EXTRA",
            });
    }

    private void ReportDiagnostic(SatsaviDiagnosticKind kind, string message,
        ResultCode? errorCode = null, int extendedErrorCode = 0,
        string? operation = null)
    {
        var listener = DiagnosticListener;
        if (listener == null) return;
        try
        {
            var operational = _btree?.Bt?.Pager?.OperationalMetrics() ?? default;
            listener(new SatsaviDiagnosticEvent(kind, DateTimeOffset.UtcNow,
                message, operational.WalFrames, operational.WalBytes)
            {
                ErrorCode = errorCode,
                ExtendedErrorCode = extendedErrorCode,
                Operation = operation,
                DatabasePath = _openedDataSource,
            });
        }
        catch
        {
            // Observability hooks must never alter database behavior.
        }
    }

    /// <summary>
    /// Performs the restore database operation.
    /// </summary>
    /// <remarks>
    /// Restore publishes only a validated staging copy and never overwrites an
    /// existing destination. Cancellation removes unpublished staging files.
    /// </remarks>
    public static void RestoreDatabase(
        string backupPath,
        string destinationPath,
        IProgress<SatsaviBackupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        string source = Path.GetFullPath(backupPath);
        string destination = Path.GetFullPath(destinationPath);
        if (!File.Exists(source))
            throw new FileNotFoundException("Backup database was not found.", source);
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Backup and destination paths must be different.", nameof(destinationPath));
        if (File.Exists(destination))
            throw new IOException("Restore destination already exists. Restore into a new path and switch databases explicitly.");

        string? directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrEmpty(directory))
            throw new ArgumentException("Restore destination must have a parent directory.", nameof(destinationPath));
        Directory.CreateDirectory(directory);

        string staged = Path.Combine(directory,
            $".{Path.GetFileName(destination)}.restore-{Guid.NewGuid():N}.tmp");
        try
        {
            CopyFileWithProgress(source, staged, progress, cancellationToken);
            using (var durable = new FileStream(staged, FileMode.Open, FileAccess.ReadWrite,
                       FileShare.Read, 4096, FileOptions.WriteThrough))
                durable.Flush(flushToDisk: true);

            ValidateRestoreHeader(staged);

            using (var validation = new SatsaviConnection(staged) { VerifyIntegrityOnOpen = true })
                validation.Open();

            File.Move(staged, destination);
        }
        catch
        {
            DeleteRestoreArtifacts(staged);
            throw;
        }
        finally
        {
            DeleteRestoreArtifacts(staged);
        }
    }

    private static void CopyFileWithProgress(
        string source,
        string destination,
        IProgress<SatsaviBackupProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.SequentialScan);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            128 * 1024, FileOptions.WriteThrough);
        long total = input.Length;
        long copied = 0;
        progress?.Report(new SatsaviBackupProgress(0, total));
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = input.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                output.Write(buffer, 0, read);
                copied += read;
                progress?.Report(new SatsaviBackupProgress(copied, total));
            }
            output.Flush(flushToDisk: true);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ValidateRestoreHeader(string path)
    {
        Span<byte> header = stackalloc byte[Storage.DbHeader.HeaderSize];
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Read(header) != header.Length ||
            !header[..Storage.DbHeader.MagicString.Length].SequenceEqual(
                System.Text.Encoding.ASCII.GetBytes(Storage.DbHeader.MagicString)))
            throw new SatsaviException("Backup is not a valid SatsaviDB database.", ResultCode.NotADb);
    }

    private static void DeleteRestoreArtifacts(string path)
    {
        foreach (var candidate in new[]
        {
            path, path + "-journal", path + "-wal", path + ".lock",
            path + ".lock.writer", path + ".lock.pending", path + ".writer-owner"
        })
        {
            try { if (File.Exists(candidate)) File.Delete(candidate); }
            catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception)) { }
        }
    }

    private void EnsureOpen()
    {
        SatsaviApiGuard.ThrowIfDisposed(_disposed, this);
        SatsaviApiGuard.ThrowIfConnectionClosed(_open);
        if (_poisonCause != null)
            throw new SatsaviException(
                "The connection is unusable after an ambiguous storage failure. Dispose it and open a new connection.",
                (int)ResultCode.Abort, ExtendedResultCode.AbortRollback,
                _poisonCause, "connection-state", _openedDataSource,
                _openedVfs?.GetLastError() ?? 0);
    }

    internal void PerformVacuum()
    {
        if (_btree == null) return;
        var pager = _btree.Bt?.Pager;
        if (pager == null || pager.IsMemdb) return;
        pager.CommitPhaseOne(null, false);
        pager.CommitPhaseTwo();
    }

    internal void AttachDatabase(string filename, string schemaName)
    {
        if (_attached.ContainsKey(schemaName))
            throw new InvalidOperationException($"Schema '{schemaName}' is already attached.");
        if (_attached.Count >= ResourceLimits.MaxAttached)
            throw new SatsaviException(
                $"Cannot attach more than {ResourceLimits.MaxAttached} databases.", ResultCode.TooBig);

        var attached = new SatsaviConnection(
            string.IsNullOrEmpty(filename) || filename == ":memory:"
                ? ""
                : $"Data Source={filename}");
        attached.Open();
        _attached[schemaName] = attached;

        foreach (var tbl in attached.Schema.AllTables())
            Schema.AddTableWithSchema(tbl, schemaName);
    }

    internal BTree? GetAttachedBtree(string schemaName)
        => _attached.TryGetValue(schemaName, out var conn) ? conn._btree : null;

    internal void DetachDatabase(string schemaName)
    {
        if (!_attached.TryGetValue(schemaName, out var attached))
            throw new InvalidOperationException($"No attached database with schema name '{schemaName}'.");
        Schema.RemoveSchemaPrefix(schemaName);
        _attached.Remove(schemaName);
        attached.Dispose();
    }
}
