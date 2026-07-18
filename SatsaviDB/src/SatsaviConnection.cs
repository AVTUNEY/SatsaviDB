using SatsaviDB.Compiler;
using SatsaviDB.IO;
using SatsaviDB.Storage;
using SatsaviDB.Utils;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Utils.Memory;
using SatsaviDB.Utils.Statistics;
using SatsaviDB.Vdbe;

namespace SatsaviDB;

public sealed class SatsaviConnection : IDisposable
{
    private const int DefaultPageCacheSizePages = 2_000;
    private static readonly StringInterningPool _stringPool = new();
    public static Func<string, IVirtualFileSystem>? VirtualFileSystemFactory { get; set; }

    private bool _open;
    private bool _disposed;
    private string? _openedDataSource;
    private int _activeOperation;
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
    private Vdbe.Vdbe? _lastExactSelectTemplate;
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
    public SatsaviResourceLimits ResourceLimits { get; }
    public long TemporaryMemoryBytes => _executionMemory.ConnectionBytes;
    public long PeakTemporaryMemoryBytes => _executionMemory.ConnectionPeakBytes;
    public long CurrentQueryMemoryBytes => _executionMemory.QueryBytes;
    public long CurrentQueryPeakMemoryBytes => _executionMemory.QueryPeakBytes;
    public bool EnableQueryPlanCache { get; set; } = true;
    public QueryPlanCache QueryPlanCache => _queryPlanCache;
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

    public DatabaseSchema Schema { get; } = new();
    private Dictionary<string, SatsaviConnection> _attached = new(StringComparer.OrdinalIgnoreCase);

    public long LastInsertRowid { get; internal set; }
    public long Changes { get; internal set; }
    public long TotalChanges { get; internal set; }
    public bool InExplicitTransaction { get; internal set; }
    public int DeferredFkViolations { get; internal set; }

    public bool VdbeTrace { get; internal set; }
    public bool VdbeListing { get; internal set; }
    public bool QueryOnly { get; internal set; }
    public bool ParserTrace { get; internal set; }
    public bool CaseSensitiveLike { get; internal set; }
    public bool RecursiveTriggers { get; internal set; } = true;
    public bool WritableSchema { get; internal set; }
    public bool ReadUncommitted { get; internal set; }
    public bool DeferForeignKeys { get; internal set; }
    public int AutoVacuum { get; internal set; }
    public string LockingMode { get; internal set; } = "normal";
    public string Encoding { get; internal set; } = "UTF-8";
    public int WalAutoCheckpoint { get; internal set; } = 1000;
    public int WalMaxFrames { get; set; } = SatsaviLimits.DefaultWalMaxFrames;
    public bool BackgroundWalCheckpoint { get; set; }
    public Action<SatsaviDiagnosticEvent>? DiagnosticListener { get; set; }
    public int GroupCommitDelayMilliseconds { get; set; } = -1;
    public int GroupCommitMaxBatchSize { get; set; } = 64;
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
    public SatsaviDurabilityMode DurabilityMode
    {
        get => (SatsaviDurabilityMode)Synchronous;
        set => Synchronous = (int)value;
    }
    public bool VerifyIntegrityOnOpen { get; set; }

    public string? LastFtsQuery { get; internal set; }
    public long? LastFtsRowid { get; internal set; }
    internal string? LastFtsMatchTable { get; private set; }
    internal HashSet<long>? LastFtsMatchRows { get; private set; }
    private byte[]? _lastFtsMatchTableUtf8;
    private byte[]? _lastFtsQueryUtf8;

    public SatsaviConnection(string connectionString)
    {
        ConnectionString = connectionString;
        ResourceLimits = new SatsaviResourceLimits(ClearQueryPlanCache);
        _executionMemory = new ExecutionMemoryBudget(ResourceLimits);
    }

    private string ConnectionString { get; set; } = string.Empty;

    private string ParseDataSource()
    {
        var cs = ConnectionString.Trim();
        if (cs.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase))
            cs = cs["Data Source=".Length..].Trim();
        if (cs.StartsWith("DataSource=", StringComparison.OrdinalIgnoreCase))
            cs = cs["DataSource=".Length..].Trim();
        if (cs.Length >= 2 && cs[0] == '"' && cs[^1] == '"')
            cs = cs[1..^1];
        return string.IsNullOrWhiteSpace(cs) ? "database.satsavi" : cs;
    }

    public bool IsOpen => _open && !_disposed;
    internal BTree? Btree => _btree;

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

    public void Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_open) return;

        string dataSource = ParseDataSource();
        _openedDataSource = dataSource;

        if (dataSource == ":memory:")
        {
            var memoryVfs = VirtualFileSystemFactory?.Invoke(":memory:") ?? MemoryVfs.Instance;
            _openedVfs = memoryVfs;
            VfsRegistry.Register(memoryVfs, makeDefault: true);
            var memRc = BTree.Open(
                memoryVfs, ":memory:", this,
                out _btree,
                flags: BTreeConstants.Memory,
                vfsFlags: (int)(OpenFlags.Memory | OpenFlags.ReadWrite | OpenFlags.Create));
            if (memRc != ResultCode.OK)
                throw new SatsaviException("Cannot create in-memory database.", memRc);
        }
        else
        {
            var configuredVfs = VirtualFileSystemFactory?.Invoke(dataSource);
            IVirtualFileSystem fileVfs;
            if (configuredVfs == null)
            {
                _storageIoMetrics = new CountingVfsMetrics();
                fileVfs = new CountingVfs(new DefaultVfs(), _storageIoMetrics);
            }
            else
            {
                fileVfs = configuredVfs;
            }
            VfsRegistry.Register(fileVfs, makeDefault: true);
            _openedVfs = fileVfs;
            var rc = BTree.Open(
                fileVfs, dataSource, this,
                out _btree,
                flags: 0,
                vfsFlags: (int)(OpenFlags.ReadWrite | OpenFlags.Create));
            if (rc != ResultCode.OK)
                throw new SatsaviException($"Cannot open database '{dataSource}'.", rc);
        }

        _btree?.SetCacheSize(_pageCacheSizePages);
        _open = true;
        if (dataSource != ":memory:")
        {
            _databaseEnvironment = DatabaseEnvironment.Acquire(dataSource);
            _btree?.ConfigureWalGroupCommit(CommitWalGroup);
        }
        _btree?.Bt?.Pager?.SetBusyTimeout(_busyTimeout);
        var headerRc = _btree?.Bt?.Pager?.SharedLock() ?? ResultCode.OK;
        if (headerRc != ResultCode.OK)
        {
            Close();
            throw new SatsaviException(
                $"Cannot validate database '{dataSource}': {headerRc}.", headerRc);
        }
        int openedPageCount = 0;
        _btree?.Bt?.Pager?.PageCount(out openedPageCount);
        if (openedPageCount == 0 && _btree != null)
        {
            var initializeRc = _btree.BeginTrans(1, out _);
            if (initializeRc == ResultCode.OK)
                initializeRc = _btree.Commit();
            if (initializeRc != ResultCode.OK)
            {
                Close();
                throw new SatsaviException($"Cannot initialize database '{dataSource}'.", initializeRc);
            }
        }
        if (_btree?.ReadSchemaCookie(out _observedSchemaCookie) != ResultCode.OK)
            _observedSchemaCookie = 0;
        LoadSchema();
        LoadPersistedStatistics();
        if (VerifyIntegrityOnOpen &&
            !string.Equals(ExecuteScalar("PRAGMA integrity_check")?.ToString(), "ok",
                StringComparison.OrdinalIgnoreCase))
        {
            Close();
            throw new SatsaviException("Database integrity check failed while opening.", ResultCode.Corrupt);
        }
    }

    private void Close()
    {
        if (!_open) return;
        InvalidateFtsCaches();
        _currentTransaction?.Rollback();
        _writerOwnership?.Dispose();
        _writerOwnership = null;
        _btree?.Close();
        _btree = null;
        _openedVfs = null;
        _open = false;
        _databaseEnvironment?.Release();
        _databaseEnvironment = null;
    }

    internal void SimulateCrashCloseForTests()
    {
        if (!_open) return;
        InvalidateFtsCaches();
        _databaseEnvironment?.SimulateCrashClose();
        _writerOwnership?.Dispose();
        _writerOwnership = null;
        // Disposing the attachment restores the connection-local BtShared.
        // Crash-close it as well so no live handle masks journal recovery.
        _btree?.SimulateCrashCloseForTests();
        _btree = null;
        _currentTransaction = null;
        InExplicitTransaction = false;
        _open = false;
        _databaseEnvironment?.Release();
        _databaseEnvironment = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _lastJsonDocument?.Dispose();
        _lastJsonDocument = null;
        _lastJsonText = null;
        if (_lastJsonUtf8 != null)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(_lastJsonUtf8);
            _lastJsonUtf8 = null;
            _lastJsonUtf8Length = 0;
        }
        Close();
        _queryPlanCache.Dispose();
        _disposed = true;
        if (DeleteFilesOnDispose && _openedDataSource is { } path && path != ":memory:")
        {
            foreach (var suffix in new[] { "", "-journal", "-wal", ".lock", ".lock.writer", ".lock.pending", ".writer-owner" })
            {
                try { File.Delete(path + suffix); }
                catch { }
            }
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.Delete(directory);
            }
            catch { }
        }
    }

    private void LoadSchema()
    {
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

        try
        {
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
                    if (!TryParseSimpleCreateTable(sql, name, (int)rootPage, out ti))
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
        catch (SatsaviException)
        {
            throw;
        }
        catch (Exception)
        {
            // New empty databases can fail the initial satsavi_master scan before the
            // catalog table exists. Explicit malformed catalog rows throw
            // SatsaviException above and still fail closed.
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
        catch (SatsaviException)
        {
            throw;
        }
        catch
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
        catch { return null; }
    }

    private static bool TryParseSimpleCreateTable(
        string sql,
        string fallbackName,
        int rootPage,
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

        var parsed = new TableInfo
        {
            Name = tableName.IsEmpty ? fallbackName : tableName.ToString(),
            Schema = "main",
            RootPage = rootPage,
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
                Name = columnName.ToString(),
                TypeName = typeName.ToString(),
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

    public SatsaviCommand CreateCommand()
    {
        EnsureOpen();
        var cmd = SatsaviCommandPool.Rent();
        cmd.Connection = this;
        return cmd;
    }

    public SatsaviCommand CreateCommand(string sql)
    {
        EnsureOpen();
        var cmd = SatsaviCommandPool.Rent();
        cmd.CommandText = sql;
        cmd.Connection = this;
        return cmd;
    }

    public SatsaviTransaction BeginTransaction(
        TransactionIsolationLevel level = TransactionIsolationLevel.Deferred)
    {
        EnsureOpen();
        if (InExplicitTransaction || _currentTransaction?.IsActive == true)
            throw new InvalidOperationException("A transaction is already active.");

        BeginTransactionDirect(level);
        _currentTransaction = new SatsaviTransaction(this, level);
        return _currentTransaction;
    }

    internal void ClearTransaction() => _currentTransaction = null;

    internal void OnExplicitTransactionStarted(
        TransactionIsolationLevel level = TransactionIsolationLevel.Deferred)
    {
        _transactionContext = new TransactionContext(
            level, _btree?.WalSnapshotVersion ?? 0);
        InExplicitTransaction = true;
    }

    internal void OnExplicitTransactionEnded()
    {
        InExplicitTransaction = false;
        _transactionContext = null;
        _currentTransaction?.CompleteExternally();
        _currentTransaction = null;
    }

    internal void BeginTransactionDirect(TransactionIsolationLevel level)
    {
        EnsureOpen();
        if (InExplicitTransaction || _currentTransaction?.IsActive == true)
            throw new InvalidOperationException("A transaction is already active.");

        int wrflag = level switch
        {
            TransactionIsolationLevel.Immediate => 1,
            TransactionIsolationLevel.Exclusive => 2,
            _ => 0,
        };

        if (wrflag != 0)
            RetainWriterGate();

        var rc = _btree?.BeginTrans(wrflag, out _ ) ?? ResultCode.OK;
        if (rc != ResultCode.OK)
            throw new SatsaviException($"Cannot begin transaction: {rc}.", rc);

        OnExplicitTransactionStarted(level);
    }

    internal void CommitTransactionDirect()
    {
        EnsureOpen();
        if (!InExplicitTransaction && _currentTransaction?.IsActive != true)
            throw new InvalidOperationException("No transaction is active.");

        try
        {
            _transactionContext?.BeginCommit();
            if (DeferredFkViolations > 0)
            {
                DeferredFkViolations = 0;
                _btree?.Rollback(0, 0);
                RollbackIndexChanges();
                _transactionContext?.MarkFailed();
                throw new SatsaviException("FOREIGN KEY constraint failed", (int)ResultCode.Constraint, ExtendedResultCode.ConstraintForeignKey);
            }

            var rc = _btree?.Commit() ?? ResultCode.OK;
            if (rc == ResultCode.OK)
            {
                AutoCheckpointWalIfNeeded();
                DeferredFkViolations = 0;
                _transactionContext?.ClearIndexUndo();
                _transactionContext?.MarkCommitted();
                return;
            }

            DeferredFkViolations = 0;
            _btree?.Rollback(0, 0);
            RollbackIndexChanges();
            _transactionContext?.MarkFailed();
            throw new SatsaviException($"Cannot commit transaction: {rc}.", rc);
        }
        finally
        {
            OnExplicitTransactionEnded();
            ReleaseWriterOwnership();
        }
    }

    internal void RollbackTransactionDirect()
    {
        EnsureOpen();
        if (!InExplicitTransaction && _currentTransaction?.IsActive != true)
            throw new InvalidOperationException("No transaction is active.");

        try
        {
            _transactionContext?.BeginRollback();
            DeferredFkViolations = 0;
            _btree?.Rollback(0, 0);
            RollbackIndexChanges();
            _transactionContext?.MarkRolledBack();
        }
        finally
        {
            OnExplicitTransactionEnded();
            ReleaseWriterOwnership();
        }
    }

    internal void RecordIndexInsert(IndexInfo index, IndexEntry entry)
    {
        _transactionContext?.RecordInsert(index, entry);
    }

    internal void RecordIndexDelete(IndexInfo index, IndexEntry entry)
    {
        _transactionContext?.RecordDelete(index, entry);
    }

    private void RollbackIndexChanges()
    {
        _transactionContext?.RollbackIndexChanges();
    }

    public SatsaviStatement Prepare(string sql)
    {
        EnsureOpen();
        ResourceLimits.Validate();
        if (sql == null)
            throw new ArgumentNullException(nameof(sql));
        if (sql.Length > ResourceLimits.MaxSqlLength)
            throw new SatsaviException(
                $"SQL text exceeds the maximum length of {ResourceLimits.MaxSqlLength} characters.",
                ResultCode.TooBig);

        if (EnableQueryPlanCache && Schema.TriggerNewRow == null && Schema.TriggerOldRow == null && !IsMutationSql(sql))
        {
            string normalized;
            string cacheKey;
            List<object?>? extractedLiterals;
            int explicitCount;
            bool exactSelectCacheable = IsSelectLikeSql(sql);
            if (exactSelectCacheable && TryGetLastExactSelectCacheKey(sql, out normalized, out var cachedExactKey))
            {
                extractedLiterals = null;
                explicitCount = 0;
                cacheKey = BuildPlanCacheKey(normalized);
                if (!string.Equals(cacheKey, cachedExactKey, StringComparison.Ordinal))
                    ClearLastExactSelectCache();
            }
            else if (!Schema.HasTriggers && CanExtractInsertLiterals(sql))
            {
                normalized = SqlNormalizer.NormalizeWithParams(
                    sql, out extractedLiterals, out explicitCount);
                cacheKey = BuildPlanCacheKey(normalized);
            }
            else
            {
                normalized = SqlNormalizer.Normalize(sql);
                extractedLiterals = null;
                explicitCount = 0;
                cacheKey = BuildPlanCacheKey(normalized);
            }

            SatsaviStatement? stmt = null;
            if (exactSelectCacheable &&
                extractedLiterals == null &&
                TryGetLastExactSelectTemplate(sql, out var lastExactTemplate))
            {
                if (_queryPlanCache.TryRecordHit(cacheKey))
                {
                    stmt = RentCachedStatement(lastExactTemplate!.CloneTemplate());
                }
                else
                {
                    ClearLastExactSelectCache();
                }
            }

            if (stmt == null && _queryPlanCache.TryGetPlan(cacheKey, out var cachedVdbe))
            {
                if (exactSelectCacheable && extractedLiterals == null)
                    StoreLastExactSelectCacheEntry(sql, normalized, cacheKey, cachedVdbe!);
                stmt = RentCachedStatement(cachedVdbe!);
            }
            else if (stmt == null)
            {
                Statement ast;
                try
                {
                    var parser = new Parser(normalized, _stringPool, ResourceLimits);
                    ast = parser.ParseOne();
                }
                catch (SatsaviParseException ex)
                {
                    throw new SatsaviException($"Parse error: {ex.Message}", ex.ResultCode);
                }

                ast.OriginalSql = sql;
                stmt = SqlStatementCompiler.Compile(ast, Schema, _stringPool, CaseSensitiveLike);
                stmt.Vdbe.ZSql   = normalized;
                stmt.Vdbe.Btree  = _btree;
                stmt.Vdbe.Db     = this;
                _queryPlanCache.CachePlan(cacheKey, stmt.Vdbe);
                if (exactSelectCacheable && extractedLiterals == null)
                    StoreLastExactSelectCacheEntry(sql, normalized, cacheKey, stmt.Vdbe);
            }

            if (extractedLiterals != null)
            {
                for (int i = 0; i < extractedLiterals.Count; i++)
                    stmt.BindLiteralValue(explicitCount + i + 1, extractedLiterals[i]);
            }

            return stmt;
        }

        Statement ast2;
        try
        {
            var parser = new Parser(sql, _stringPool, ResourceLimits);
            ast2 = parser.ParseOne();
        }
        catch (SatsaviParseException ex)
        {
            throw new SatsaviException($"Parse error: {ex.Message}", ex.ResultCode);
        }

        ast2.OriginalSql = sql;
        var stmt2 = SqlStatementCompiler.Compile(ast2, Schema, _stringPool, CaseSensitiveLike);
        stmt2.Vdbe.ZSql  = sql;
        stmt2.Vdbe.Btree = _btree;
        stmt2.Vdbe.Db    = this;
        return stmt2;
    }

    internal void ClearQueryPlanCache()
    {
        _queryPlanCache.Clear();
        ClearLastExactSelectCache();
    }

    internal void ObserveOwnSchemaCookie()
    {
        if (_btree?.ReadSchemaCookie(out uint schemaCookie) == ResultCode.OK)
            _observedSchemaCookie = schemaCookie;
    }

    internal ResultCode RefreshReadSnapshot(out bool schemaChanged)
    {
        schemaChanged = false;
        if (_btree == null) return ResultCode.OK;
        // BEGIN establishes the transaction snapshot. Statements executed
        // inside that transaction must keep using it rather than advancing to
        // the latest published WAL head between statements.
        if (InExplicitTransaction)
            return ResultCode.OK;

        var rc = _btree.AcquireStatementSnapshot();
        if (rc != ResultCode.OK) return rc;
        var version = _btree.WalSnapshotVersion;
        var sequence = _btree.WalSnapshotSequence;
        bool changed = version != _observedWalVersion ||
            sequence != _observedWalSequence;
        _observedWalVersion = version;
        _observedWalSequence = sequence;
        if (changed)
        {
            QueryResultCache.Invalidate();
            rc = _btree.ReadSchemaCookie(out uint schemaCookie);
            if (rc != ResultCode.OK) return rc;
            schemaChanged = schemaCookie != _observedSchemaCookie;
            if (schemaChanged)
            {
                _observedSchemaCookie = schemaCookie;
                Schema.ResetMainSchema();
                ClearQueryPlanCache();
                LoadSchema();
                LoadPersistedStatistics();
            }
            else
            {
                RebaseLogicalStorageState();
            }
        }
        return ResultCode.OK;
    }

    internal void AutoCheckpointWalIfNeeded()
    {
        if (_btree == null || WalAutoCheckpoint <= 0 ||
            _btree.WalFrameCount < WalAutoCheckpoint)
            return;

        if (BackgroundWalCheckpoint && _databaseEnvironment != null)
        {
            _databaseEnvironment.ScheduleBackgroundCheckpoint(_busyTimeout);
            return;
        }

        // Checkpoint failure must not turn an already durable commit into an error.
        // Busy is expected while another connection owns a read snapshot.
        _btree.Checkpoint(0, out _, out _);
    }

    internal void EnterOperation()
    {
        if (Interlocked.CompareExchange(ref _activeOperation, 1, 0) != 0)
            throw new InvalidOperationException(
                "Concurrent operations on one SatsaviConnection are not supported. Use a separate connection per concurrent operation.");
        try
        {
            ResourceLimits.Validate();
            _executionMemory.BeginQuery();
        }
        catch
        {
            Volatile.Write(ref _activeOperation, 0);
            throw;
        }
    }

    internal void ExitOperation()
    {
        _executionMemory.EndQuery();
        Volatile.Write(ref _activeOperation, 0);
    }
    internal ExecutionMemoryBudget ExecutionMemory => _executionMemory;
    internal bool OwnsWriterRole => _writerOwnership != null || Volatile.Read(ref _transientWriterLeases) > 0;
    internal long StorageCacheClearCount => _btree?.CacheClearCount ?? 0;
    internal void YieldWriterOwnership()
    {
        if (InExplicitTransaction)
            return;
        ReleaseWriterOwnership();
    }

    internal IDisposable EnterWriterGate(
        bool retainForConnection = false,
        bool attachSharedStorage = true)
    {
        if (_openedDataSource is not { } path || path == ":memory:")
            return NoopDisposable.Instance;
        if (_writerOwnership != null)
            return !InExplicitTransaction && !retainForConnection
                ? new ReleaseWriterOnDispose(this)
                : NoopDisposable.Instance;
        var lease = AcquireWriterGate(path);
        bool attachedSharedStorage = false;
        try
        {
            bool requiresLogicalRebase = true;
            if (attachSharedStorage && _openedVfs != null && _btree != null &&
                _databaseEnvironment is { } environment)
            {
                requiresLogicalRebase = environment.Attach(_btree);
                attachedSharedStorage = true;
            }
            ReloadStorageForWriter(path,
                refreshStorage: !attachedSharedStorage,
                rebaseLogicalState: requiresLogicalRebase);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
        if (InExplicitTransaction || retainForConnection)
        {
            _writerOwnership = lease;
            return NoopDisposable.Instance;
        }
        var transient = new TransientWriterLease(this, lease);
        _activeTransientWriterLease = transient;
        return transient;
    }

    private void RetainWriterGate()
    {
        if (_writerOwnership != null || _openedDataSource is not { } path || path == ":memory:")
            return;
        var lease = AcquireWriterGate(path);
        try
        {
            bool attachedSharedStorage = false;
            bool requiresLogicalRebase = true;
            if (_openedVfs != null && _btree != null &&
                _databaseEnvironment is { } environment)
            {
                requiresLogicalRebase = environment.Attach(_btree);
                attachedSharedStorage = true;
            }
            ReloadStorageForWriter(path,
                refreshStorage: !attachedSharedStorage,
                rebaseLogicalState: requiresLogicalRebase);
            _writerOwnership = lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private void ReloadStorageForWriter(
        string path,
        bool refreshStorage = true,
        bool rebaseLogicalState = true)
    {
        if (_openedVfs == null || _btree == null)
            throw new SatsaviException("database storage is not open", ResultCode.Misuse);

        // The physical writer BTree may be the process-shared owner rather than
        // this connection's read BTree, so apply the connection-local policy on
        // every attachment.
        _btree.SetSynchronous(_synchronous);

        // The shared writer lease guarantees that the published WAL head cannot
        // advance while this connection rebases. Refresh the WAL index and drop
        // cached page images; BTree will reload page 1 and NPage lazily from the
        // new snapshot. File handles and pager configuration remain intact.
        if (refreshStorage)
        {
            _btree.PrepareWriterBegin(cacheSafe: false);
            var rc = _btree.RefreshReadSnapshot(forceCacheReload: true);
            if (rc != ResultCode.OK)
                throw new SatsaviException($"Cannot refresh database '{path}' for writing.", rc);
        }
        _observedWalVersion = _btree.WalSnapshotVersion;
        _observedWalSequence = _btree.WalSnapshotSequence;
        if (!rebaseLogicalState)
            return;
        RebaseLogicalStorageState();
    }

    private void RebaseLogicalStorageState()
    {
        _nextRowidCache.Clear();
        InvalidateFtsCaches();
        foreach (var index in Schema.AllIndexes().ToArray())
        {
            if (index.RootPage > 0)
            {
                // The persistent B-tree is authoritative. Rebuild the managed
                // mirror only when a statement actually opens this index.
                index.MarkStorageStale();
            }
            else if (CanRebuildSimpleIndex(index))
                RebuildSimpleIndexEntries(index);
        }
    }

    internal void EnsurePersistentIndexCurrent(IndexInfo index)
    {
        if (index.RootPage <= 0 || index.StorageCurrent)
            return;
        var loadRc = PersistentIndexStore.Load(_btree!, index);
        if (loadRc != ResultCode.OK)
            throw new SatsaviException(
                $"Cannot materialize persistent index '{index.Name}'.", loadRc);
    }

    internal void RefreshIndexStatistics()
    {
        foreach (var index in Schema.AllIndexes())
            EnsurePersistentIndexCurrent(index);
        Schema.RefreshStatistics();
    }

    internal void PersistStatistics()
    {
        var records = new List<(string Key, long Rows, string Distinct)>();
        foreach (var table in Schema.Tables)
        {
            if (table.Statistics == null ||
                string.Equals(table.Name, SchemaTableNames.Master,
                    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(table.Name, SchemaTableNames.StatTable1,
                    StringComparison.OrdinalIgnoreCase))
                continue;
            records.Add(("table:" + table.Name, table.Statistics.RowCount, string.Empty));
        }
        foreach (var index in Schema.AllIndexes())
        {
            if (index.Statistics == null)
                continue;
            records.Add((
                "index:" + index.Name,
                index.Statistics.RowCount,
                string.Join(',', index.Statistics.DistinctPrefixCounts)));
        }

        ExecuteStatisticsNonQuery(
            $"CREATE TABLE IF NOT EXISTS {SchemaTableNames.StatTable1}(" +
            "id INTEGER PRIMARY KEY, stat_key TEXT, row_count INTEGER, distinct_counts TEXT)");
        ExecuteStatisticsNonQuery($"DELETE FROM {SchemaTableNames.StatTable1}");

        using var insert = CreateCommand();
        insert.BypassOperationLease = true;
        insert.CommandText =
            $"INSERT INTO {SchemaTableNames.StatTable1} VALUES (?1, ?2, ?3, ?4)";
        insert.Prepare();
        var id = insert.Parameters.AddWithValue("?1", 0L);
        var key = insert.Parameters.AddWithValue("?2", string.Empty);
        var rowCount = insert.Parameters.AddWithValue("?3", 0L);
        var distinct = insert.Parameters.AddWithValue("?4", string.Empty);

        for (int i = 0; i < records.Count; i++)
        {
            var record = records[i];
            id.SetInt64(i + 1);
            key.SetText(record.Key);
            rowCount.SetInt64(record.Rows);
            distinct.SetText(record.Distinct);
            insert.ExecuteNonQuery();
        }

        LoadPersistedStatistics();
    }

    private void ExecuteStatisticsNonQuery(string sql)
    {
        using var command = new SatsaviCommand
        {
            Connection = this,
            CommandText = sql,
            BypassOperationLease = true,
        };
        command.ExecuteNonQuery();
    }

    private void LoadPersistedStatistics()
    {
        if (Schema.FindTable(SchemaTableNames.StatTable1) == null)
            return;

        bool loaded = false;
        using var command = CreateCommand();
        command.BypassOperationLease = true;
        command.CommandText =
            $"SELECT stat_key, row_count, distinct_counts FROM {SchemaTableNames.StatTable1}";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string statKey = reader.GetString(0) ?? string.Empty;
            long rows = reader.GetInt64(1);
            string distinctText = reader.IsDBNull(2)
                ? string.Empty
                : reader.GetString(2) ?? string.Empty;
            if (statKey.StartsWith("table:", StringComparison.Ordinal))
            {
                var table = Schema.FindTable(statKey[6..]);
                if (table == null)
                    continue;
                table.Statistics = new TableStatistics(table.Name) { RowCount = rows };
                loaded = true;
            }
            else if (statKey.StartsWith("index:", StringComparison.Ordinal))
            {
                var index = Schema.FindIndex(statKey[6..]);
                if (index == null)
                    continue;
                long[] distinctCounts = distinctText.Length == 0
                    ? Array.Empty<long>()
                    : distinctText.Split(',')
                        .Select(static value => long.Parse(
                            value, System.Globalization.CultureInfo.InvariantCulture))
                        .ToArray();
                index.Statistics = new IndexStatistics
                {
                    RowCount = rows,
                    DistinctPrefixCounts = distinctCounts,
                };
                loaded = true;
            }
        }

        if (loaded)
            Schema.MarkStatisticsLoaded();
    }

    internal void ReloadIndexesAfterStorageRollback()
    {
        if (_btree == null) return;
        foreach (var index in Schema.AllIndexes().ToArray())
        {
            index.Entries.Clear();
            index.InvalidateExactKeyCache();
            if (index.RootPage > 0)
            {
                index.MarkStorageStale();
            }
            else if (CanRebuildSimpleIndex(index))
            {
                RebuildSimpleIndexEntries(index);
            }
        }
    }

    private IDisposable AcquireWriterGate(string path)
    {
        var environment = _databaseEnvironment ??
            throw new SatsaviException("database environment is not open", ResultCode.Misuse);
        long writerTicket = -1;
        long waitStarted = _busyTimeout > 0
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0;
        try
        {
            try
            {
                writerTicket = environment.AcquireWriterTurn(_busyTimeout);
            }
            catch (SatsaviException ex) when (ex.SatsaviErrorCode == (int)ResultCode.Busy)
            {
                _btree?.Bt?.Pager?.RecordExternalLockContention(
                    ElapsedMilliseconds(waitStarted));
                throw;
            }
            while (true)
            {
                try
                {
                    environment.AcquireCrossProcessWriter();
                    try
                    {
                        ApplyWalBackpressure(waitStarted);
                        var result = new WalWriterLease(
                            environment, writerTicket);
                        writerTicket = -1;
                        return result;
                    }
                    catch
                    {
                        environment.ReleaseCrossProcessWriter();
                        throw;
                    }
                }
                catch (SatsaviException ex) when (ex.SatsaviErrorCode == (int)ResultCode.Busy &&
                    waitStarted != 0 && ElapsedMilliseconds(waitStarted) < _busyTimeout)
                {
                    int remaining = _busyTimeout - (int)ElapsedMilliseconds(waitStarted);
                    Thread.Sleep(Math.Min(5, Math.Max(1, remaining)));
                }
                catch (SatsaviException ex) when (ex.SatsaviErrorCode == (int)ResultCode.Busy)
                {
                    _btree?.Bt?.Pager?.RecordExternalLockContention(
                        ElapsedMilliseconds(waitStarted));
                    throw new SatsaviException(
                        "another process owns this database's writer role",
                        ResultCode.Busy);
                }
            }
        }
        finally
        {
            if (writerTicket >= 0)
                environment.ReleaseWriterTurn(writerTicket);
        }
    }

    private void ApplyWalBackpressure(long writerWaitStarted)
    {
        int hardLimit = WalMaxFrames;
        if (hardLimit <= 0 || _btree == null || _btree.WalFrameCount < hardLimit)
            return;

        var started = System.Diagnostics.Stopwatch.StartNew();
        ReportDiagnostic(SatsaviDiagnosticKind.WalBackpressureStarted,
            $"WAL reached the hard limit of {hardLimit} frames.");
        while (_btree.WalFrameCount >= hardLimit)
        {
            var rc = _btree.CheckpointWithOwnedWriter(
                (int)SatsaviCheckpointMode.Truncate, out _, out _);
            if (rc == ResultCode.OK && _btree.WalFrameCount < hardLimit)
            {
                _databaseEnvironment?.RecordWalBackpressure(
                    started.ElapsedMilliseconds, timedOut: false);
                ReportDiagnostic(SatsaviDiagnosticKind.WalBackpressureReleased,
                    "WAL backpressure checkpoint completed.");
                return;
            }

            long totalWait = ElapsedMilliseconds(writerWaitStarted) +
                started.ElapsedMilliseconds;
            if (_busyTimeout <= 0 || totalWait >= _busyTimeout)
            {
                _databaseEnvironment?.RecordWalBackpressure(
                    started.ElapsedMilliseconds, timedOut: true);
                ReportDiagnostic(SatsaviDiagnosticKind.WalBackpressureTimeout,
                    "WAL hard limit remains blocked by an active snapshot.");
                throw new SatsaviException(
                    "WAL hard limit reached while checkpoint is blocked by an active reader",
                    ResultCode.Busy);
            }
            Thread.Sleep(Math.Min(5, Math.Max(1,
                _busyTimeout - (int)totalWait)));
        }
    }

    private static long ElapsedMilliseconds(long startedTimestamp)
        => startedTimestamp == 0
            ? 0
            : (long)System.Diagnostics.Stopwatch
                .GetElapsedTime(startedTimestamp).TotalMilliseconds;

    private void ReleaseWriterOwnership()
    {
        _writerOwnership?.Dispose();
        _writerOwnership = null;
    }

    private ResultCode CommitWalGroup(Wal wal, IO.SyncFlags flags)
    {
        var environment = _databaseEnvironment;
        if (environment == null) return ResultCode.Misuse;
        // Group coordination is process-local. When another process has a
        // live WAL snapshot, retain the cross-process writer lease through
        // durability and publish this commit directly. This prevents foreign
        // writers from starving a process-local batch leader.
        if (wal.HasLiveForeignProcess)
        {
            var result = wal.SynchronizeAndPromoteOwn(flags);
            environment.RecordDirectWalCommit();
            return result;
        }

        uint requiredFrame = wal.StagedCommitFrame;
        ReleaseWriterForGroupCommit();
        var state = (Environment: environment, Wal: wal, Flags: flags,
            RequiredFrame: requiredFrame);
        bool adaptiveCollection = GroupCommitDelayMilliseconds < 0;
        int collectionDelay = adaptiveCollection
            ? 0
            : Math.Clamp(GroupCommitDelayMilliseconds, 0, 100);
        int adaptiveDelayMicroseconds = adaptiveCollection
            ? environment.RecommendedGroupCommitDelayMicroseconds
            : 0;
        var rc = environment.CoordinateGroupCommit(state,
            // Once a commit has entered the shared staged batch, returning
            // Busy while the leader queues behind the other batch members is
            // not safe: those writers extend the same staged WAL range. The
            // fair writer queue guarantees progress, so close the batch only
            // after the leader reaches its turn. Cross-process writers never
            // use this batching path.
            static item => item.Environment.FreezeWriters(Timeout.Infinite),
            static item => item.Wal.SynchronizeAndPromoteLatest(
                item.Flags, item.RequiredFrame),
            collectionWindowMilliseconds: collectionDelay,
            maxBatchSize: Math.Clamp(GroupCommitMaxBatchSize, 1, 4096),
            adaptiveCollectionWindowMicroseconds: adaptiveDelayMicroseconds);
        if (rc != ResultCode.OK)
            return rc;

        rc = wal.ObservePromotedBatch(requiredFrame, out bool includesLaterFrames);
        if (rc == ResultCode.OK && includesLaterFrames)
            _btree?.RequireSnapshotCacheRefresh();
        return rc;
    }

    private void ReleaseWriterForGroupCommit()
    {
        var transient = Interlocked.Exchange(ref _activeTransientWriterLease, null);
        transient?.Dispose();
        ReleaseWriterOwnership();
    }

    private void TransientWriterDisposed(TransientWriterLease lease)
        => Interlocked.CompareExchange(ref _activeTransientWriterLease, null, lease);

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class WalWriterLease(DatabaseEnvironment environment,
        long writerTicket) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                environment.ReleaseCrossProcessWriter();
            }
            finally
            {
                environment.ReleaseWriterTurn(writerTicket);
            }
        }
    }


    private sealed class ReleaseWriterOnDispose(SatsaviConnection connection) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                connection.ReleaseWriterOwnership();
        }
    }

    private sealed class TransientWriterLease : IDisposable
    {
        private readonly SatsaviConnection _connection;
        private IDisposable? _lease;

        public TransientWriterLease(SatsaviConnection connection, IDisposable lease)
        {
            _connection = connection;
            _lease = lease;
            Interlocked.Increment(ref connection._transientWriterLeases);
        }

        public void Dispose()
        {
            var lease = Interlocked.Exchange(ref _lease, null);
            if (lease == null) return;
            try { lease.Dispose(); }
            finally
            {
                Interlocked.Decrement(ref _connection._transientWriterLeases);
                _connection.TransientWriterDisposed(this);
            }
        }
    }

    private SatsaviStatement RentCachedStatement(Vdbe.Vdbe cachedVdbe)
    {
        cachedVdbe.Btree     = _btree;
        cachedVdbe.Db        = this;
        cachedVdbe.Pc        = 0;
        cachedVdbe.Rc        = 0;
        cachedVdbe.NChange   = 0;
        cachedVdbe.EVdbeState = VdbeState.Init;
        cachedVdbe.ZErrMsg   = null;
        return StatementPool.Rent(cachedVdbe);
    }

    private string GetSchemaKey()
    {
        if (_cachedSchemaKey != null && _cachedSchemaVersion == Schema.SchemaVersion)
            return _cachedSchemaKey;
        var names = new List<string>();
        foreach (var t in Schema.Tables)
            names.Add(t.Name);
        if (names.Count == 0) { _cachedSchemaKey = string.Empty; _cachedSchemaVersion = Schema.SchemaVersion; return string.Empty; }
        names.Sort(StringComparer.Ordinal);
        _cachedSchemaKey = string.Join(",", names);
        _cachedSchemaVersion = Schema.SchemaVersion;
        return _cachedSchemaKey;
    }

    internal void InvalidateSchemaKey() => _cachedSchemaKey = null;

    private string BuildPlanCacheKey(string normalizedSql)
    {
        string schemaKey = GetSchemaKey();
        return $"{schemaKey}:stats={Schema.StatisticsVersion}:like={(CaseSensitiveLike ? 1 : 0)}:{normalizedSql}";
    }

    private bool TryGetLastExactSelectCacheKey(string sql, out string normalizedSql, out string cacheKey)
    {
        if (_lastExactSelectSql != null &&
            string.Equals(_lastExactSelectSql, sql, StringComparison.Ordinal) &&
            _lastExactSelectSchemaVersion == Schema.SchemaVersion &&
            _lastExactSelectStatisticsVersion == Schema.StatisticsVersion &&
            _lastExactSelectCaseSensitiveLike == CaseSensitiveLike &&
            _lastExactSelectNormalizedSql != null &&
            _lastExactSelectCacheKey != null)
        {
            normalizedSql = _lastExactSelectNormalizedSql;
            cacheKey = _lastExactSelectCacheKey;
            return true;
        }

        normalizedSql = string.Empty;
        cacheKey = string.Empty;
        return false;
    }

    private bool TryGetLastExactSelectTemplate(string sql, out Vdbe.Vdbe? template)
    {
        template = null;
        if (TryGetLastExactSelectCacheKey(sql, out _, out _) &&
            _lastExactSelectTemplate != null)
        {
            template = _lastExactSelectTemplate;
            return true;
        }

        return false;
    }

    private void StoreLastExactSelectCacheEntry(
        string sql,
        string normalizedSql,
        string cacheKey,
        Vdbe.Vdbe templateSource)
    {
        _lastExactSelectSql = sql;
        _lastExactSelectNormalizedSql = normalizedSql;
        _lastExactSelectCacheKey = cacheKey;
        _lastExactSelectTemplate = templateSource.CloneTemplate();
        _lastExactSelectSchemaVersion = Schema.SchemaVersion;
        _lastExactSelectStatisticsVersion = Schema.StatisticsVersion;
        _lastExactSelectCaseSensitiveLike = CaseSensitiveLike;
    }

    private void ClearLastExactSelectCache()
    {
        _lastExactSelectSql = null;
        _lastExactSelectNormalizedSql = null;
        _lastExactSelectCacheKey = null;
        _lastExactSelectTemplate = null;
        _lastExactSelectSchemaVersion = -1;
        _lastExactSelectStatisticsVersion = -1;
        _lastExactSelectCaseSensitiveLike = false;
    }

    private static bool IsMutationSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return false;
        var trimmed = sql.AsSpan().TrimStart();
        return trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("REPLACE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSelectLikeSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return false;
        var trimmed = sql.AsSpan().TrimStart();
        return trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("WITH", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanExtractInsertLiterals(string sql)
    {
        var tok = new Tokenizer(sql);
        var first = tok.Next();
        if (first.Type is not (TokenType.Insert or TokenType.Replace))
            return false;

        while (true)
        {
            var t = tok.Next();
            if (t.Type is TokenType.Eof or TokenType.Semi)
                return true;
            if (t.Type is TokenType.Select or TokenType.With)
                return false;
            if (string.Equals(t.Value, "RAISE", StringComparison.OrdinalIgnoreCase))
                return false;
        }
    }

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

    internal SatsaviStatement GetOrPrepareSubquery(string sql)
    {
        EnsureOpen();

        Statement ast;
        try
        {
            var parser = new Parser(sql, _stringPool, ResourceLimits);
            ast = parser.ParseOne();
        }
        catch (SatsaviParseException ex)
        {
            throw new SatsaviException($"Parse error: {ex.Message}", ex.ResultCode);
        }

        ast.OriginalSql = sql;
        var stmt = SqlStatementCompiler.Compile(ast, Schema, _stringPool, CaseSensitiveLike);
        stmt.Vdbe.ZSql = sql;
        stmt.Vdbe.Btree = _btree;
        stmt.Vdbe.Db = this;

        return stmt;
    }

    public int ExecuteNonQuery(string sql)
    {
        using var cmd = CreateCommand(sql);
        return cmd.ExecuteNonQuery();
    }

    public object? ExecuteScalar(string sql)
    {
        using var cmd = CreateCommand(sql);
        return cmd.ExecuteScalar();
    }

    public List<Dictionary<string, object?>> ExecuteQuery(string sql)
    {
        using var cmd = CreateCommand(sql);
        using var rdr = cmd.ExecuteReader();
        var results = new List<Dictionary<string, object?>>();
        foreach (var row in rdr.Rows())
            results.Add(row);
        return results;
    }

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
        EnterOperation();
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
            ExitOperation();
            DeleteRestoreArtifacts(staged);
        }
    }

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

    public SatsaviCheckpointResult Checkpoint(
        SatsaviCheckpointMode mode = SatsaviCheckpointMode.Passive,
        IProgress<SatsaviCheckpointProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        EnsureOpen();
        EnterOperation();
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
            ReportDiagnostic(busy
                    ? SatsaviDiagnosticKind.CheckpointBusy
                    : SatsaviDiagnosticKind.CheckpointCompleted,
                busy ? $"{mode} checkpoint is blocked."
                    : $"{mode} checkpoint completed.");
            if (rc != ResultCode.OK && rc != ResultCode.Busy)
                throw new SatsaviException($"{mode} checkpoint failed", rc);
            return new SatsaviCheckpointResult(
                busy, logFrames, checkpointedPages, mode);
        }
        finally
        {
            ExitOperation();
        }
    }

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

    private void ReportDiagnostic(SatsaviDiagnosticKind kind, string message)
    {
        var listener = DiagnosticListener;
        if (listener == null) return;
        try
        {
            var operational = _btree?.Bt?.Pager?.OperationalMetrics() ?? default;
            listener(new SatsaviDiagnosticEvent(kind, DateTimeOffset.UtcNow,
                message, operational.WalFrames, operational.WalBytes));
        }
        catch
        {
            // Observability hooks must never alter database behavior.
        }
    }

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
            catch { }
        }
    }

    private void EnsureOpen()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_open)
            throw new InvalidOperationException("Connection is not open.");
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
