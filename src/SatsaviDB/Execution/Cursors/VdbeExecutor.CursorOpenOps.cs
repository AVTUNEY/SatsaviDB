using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private void ExecuteBtreeCursorOpen(in VdbeOp op)
    {
        do
        {
            int csr = op.P1;
            EnsureCursor(csr);
            var cur = _v.ApCsr[csr];
            uint rootPage = (uint)op.P2;
            bool isTable = op.P4Type != P4Type.KeyInfo;
            BTree? sourceBtree = ResolveCursorBtree(op.P4.Z, op.Opcode == Opcode.OpenWrite);
            long contentVersion = sourceBtree?.Bt?.Pager?.ContentVersion ?? -1;
            bool preserveReadCaches = op.Opcode == Opcode.OpenRead &&
                                      contentVersion >= 0 &&
                                      cur.PgnoRoot == rootPage &&
                                      cur.IsTable == isTable &&
                                      ReferenceEquals(cur.ReadCacheBtree, sourceBtree) &&
                                      cur.ReadCacheDataVersion == contentVersion;
            cur.ECurType = CursorType.BTree;
            cur.PgnoRoot = rootPage;
            cur.NullRow = true;
            InvalidateCursorRowCache(cur);
            cur.ReleaseEphemeralRows();
            cur.ReleaseSorter();
            cur.FtsScanEnum?.Dispose();
            cur.RTreeScanEnum?.Dispose();
            cur.FtsTable = null;
            cur.FtsScanEnum = null;
            cur.FtsMatchRows = null;
            cur.Fts5VocabRows = null;
            cur.RTreeTable = null;
            cur.RTreeScanEnum = null;
            cur.RTreeMatchRowids?.Clear();
            if (!preserveReadCaches)
            {
                if (cur.RowidExistsCacheValues != null)
                    Array.Clear(cur.RowidExistsCacheValues);
                if (cur.RowidPayloadCacheKeys != null)
                    Array.Clear(cur.RowidPayloadCacheKeys);
                if (cur.RowidPayloadCacheRows != null)
                    Array.Clear(cur.RowidPayloadCacheRows);
                if (cur.RowidPayloadCacheHeaders != null)
                    Array.Clear(cur.RowidPayloadCacheHeaders);
                cur.ClearRowidColumnCache();
                cur.SmallRowidSetValid = false;
                cur.SmallRowidSetLength = 0;
                cur.SmallRowidSetDense = false;
            }
            cur.ReadCacheDataVersion = contentVersion;
            cur.ReadCacheBtree = sourceBtree;
            cur.IsTable = isTable;

            if (ReferenceEquals(sourceBtree, _v.Btree) && _v.Db is SatsaviConnection vtOpenConn)
            {
                var tblName = op.P4.Z;
                if (tblName != null)
                {
                    var vtTbl = vtOpenConn.Schema.FindTable(tblName);
                    if (vtTbl?.IsFts5 == true)
                    {
                        vtOpenConn.EnsureVirtualTableCurrent(vtTbl);
                        cur.FtsTable = vtTbl.FtsIndex;
                        break;
                    }

                    if (vtTbl?.IsRTree == true)
                    {
                        vtOpenConn.EnsureVirtualTableCurrent(vtTbl);
                        cur.RTreeTable = vtTbl.RTreeIndex;
                        break;
                    }

                    if (vtTbl?.IsFts5Vocab == true)
                    {
                        var srcFts = vtOpenConn.FindFtsTable(vtTbl.Fts5VocabSource ?? "");
                        if (srcFts?.FtsIndex != null)
                        {
                            cur.Fts5VocabRows = srcFts.FtsIndex.GetSortedVocab();
                        }
                        else
                        {
                            cur.Fts5VocabRows = new();
                        }

                        cur.Fts5VocabIdx = 0;
                        break;
                    }

                    if (cur.PgnoRoot == 0 && vtTbl != null && vtTbl.RootPage > 0)
                        cur.PgnoRoot = (uint)vtTbl.RootPage;
                }
            }

            if (cur.PgnoRoot == 0 && op.P4.Z != null && !ReferenceEquals(sourceBtree, _v.Btree) &&
                _v.Db is SatsaviConnection attachedConnection &&
                attachedConnection.Schema.FindTableByKey(op.P4.Z) is { RootPage: > 0 } attachedTable)
                cur.PgnoRoot = (uint)attachedTable.RootPage;

            if (sourceBtree != null)
            {
                var rc2 = OpenOrRewindBtreeCursor(cur, sourceBtree, op.Opcode == Opcode.OpenWrite, null);
                if (rc2 != ResultCode.OK)
                    throw new SatsaviException(
                        $"Cannot open B-tree cursor for root page {cur.PgnoRoot}.", rc2);
            }

            break;

        } while (false);
    }

    private ResultCode OpenOrRewindBtreeCursor(VdbeCursor cur, BTree btree, bool write, KeyInfo? keyInfo)
    {
        long contentVersion = btree.Bt?.Pager?.ContentVersion ?? -1;
        BtCursor? existing = cur.PBtCursor;
        if (existing != null &&
            contentVersion >= 0 &&
            cur.BtCursorContentVersion == contentVersion &&
            ReferenceEquals(existing.Pbtree, btree) &&
            existing.PgnoRoot == cur.PgnoRoot &&
            ((existing.CurFlags & CursorFlags.Write) != 0) == write &&
            existing.EState != CursorState.Fault &&
            ReferenceEquals(existing.PKeyInfo, keyInfo))
        {
            btree.MoveToRootPub(existing);
            return ResultCode.OK;
        }

        cur.CloseBtreeCursor(_v.CursorPool);
        cur.BtCursorContentVersion = -1;
        ResultCode rc = btree.OpenCursor(out BtCursor? opened, cur.PgnoRoot, write, keyInfo, _v.CursorPool);
        if (rc != ResultCode.OK || opened == null)
            return rc == ResultCode.OK ? ResultCode.Error : rc;
        cur.PBtCursor = opened;
        cur.BtCursorContentVersion = contentVersion;
        return ResultCode.OK;
    }

    private BTree? ResolveSchemaBtree(SatsaviConnection connection, string schemaName, bool write)
    {
        if (DatabaseSchemaIsMain(schemaName))
            return _v.Btree;
        AttachedDatabase database = connection.FindAttachedDatabase(schemaName) ??
            throw new SatsaviException($"unknown database {schemaName}", ResultCode.Error);
        var rc = connection.JoinAttachedTransaction(database, write);
        if (rc != ResultCode.OK)
            throw new SatsaviException(rc == ResultCode.Schema
                ? "database schema has changed"
                : $"cannot begin transaction on database {database.Name}: {rc}", rc);
        return database.Btree;
    }

    private static bool DatabaseSchemaIsMain(string? schemaName)
        => SatsaviDB.Compiler.DatabaseSchema.IsMainSchema(schemaName);

    private BTree? ResolveCursorBtree(string? tableName, bool write)
    {
        if (tableName != null && _v.Db is SatsaviConnection { HasAttachedDatabases: true } connection)
        {
            int dot = tableName.IndexOf('.');
            if (dot > 0 && connection.FindAttachedDatabase(tableName[..dot]) is { } database)
            {
                var rc = connection.JoinAttachedTransaction(database, write);
                if (rc != ResultCode.OK)
                    throw new SatsaviException(rc == ResultCode.Schema
                        ? "database schema has changed"
                        : $"cannot begin transaction on database {database.Name}: {rc}", rc);
                return database.Btree;
            }
        }
        return _v.Btree;
    }

    private void ExecuteEphemeralCursorOpen(in VdbeOp op)
    {
        do
        {
            int csr = op.P1;
            EnsureCursor(csr);
            var cur = _v.ApCsr[csr];
            cur.CloseBtreeCursor(_v.CursorPool);
            cur.ReleaseSorter();
            cur.ReleaseEphemeralRows();
            cur.ECurType = CursorType.BTree;
            cur.IsEphemeral = true;
            cur.NullRow = true;
            cur.EphRows = EphemeralRowListPool.Rent();
            cur.CompoundRows = op.P4Type == P4Type.IntArray ? new CollatedCompoundRows(op.P4.Ai!) : null;
            cur.AttachEphemeralMemoryBudget(ExecutionMemory);
            cur.EphReadIdx = -1;
            cur.ARow = null;
            cur.CacheStatus = uint.MaxValue;
            break;

        } while (false);
    }

    private bool ExecuteIndexCursorOpen(in VdbeOp op)
    {
        do
        {
            int csr = op.P1;
            EnsureCursor(csr);
            var cur = _v.ApCsr[csr];
            cur.ECurType = CursorType.BTree;
            cur.NullRow = true;
            InvalidateCursorRowCache(cur);
            if (_v.Db is global::SatsaviDB.SatsaviConnection sconn2)
            {
                var idxInfo = sconn2.Schema.FindIndex(op.P4.Z ?? "");
                cur.IndexData = idxInfo;
                BTree? indexBtree = idxInfo == null ? null : ResolveSchemaBtree(sconn2, idxInfo.Schema, write: false);
                if (idxInfo?.RootPage > 0 && indexBtree != null)
                {
                    cur.PgnoRoot = (uint)idxInfo.RootPage;
                    cur.IsTable = false;
                    bool writeCursor = indexBtree.TxnState() ==
                        (int)TransactionStatePublic.Write;
                    cur.UseMaterializedIndex = !writeCursor && idxInfo.StorageCurrent;
                    var keyInfo = PersistentIndexStore.CreateKeyInfo(idxInfo);
                    var openRc = OpenOrRewindBtreeCursor(cur, indexBtree, writeCursor, keyInfo);
                    if (openRc != ResultCode.OK)
                    {
                        _v.ZErrMsg = $"cannot open persistent index '{idxInfo.Name}': {openRc}";
                        _v.Rc = (int)openRc;
                        _v.EVdbeState = VdbeState.Halt;
                        return false;
                    }
                }
            }

            cur.IndexReadIdx = 0;
            cur.IndexReadEnd = -1;
            break;

        } while (false);
        return true;
    }

    private void ExecuteCursorClose(in VdbeOp op)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (cur != null)
            {
                cur.ResetTransientState(_v.CursorPool);
            }

            break;

        } while (false);
    }

    private void ExecuteSequence(in VdbeOp op, Mem[] registers)
    {
        var cursor = _v.Cursor(op.P1);
        if (cursor != null)
            registers[op.P2].SetInt64(cursor.SeqCount++);
    }

    private bool ExecuteNewRowid(in VdbeOp op, Mem[] registers)
    {
        var cursor = _v.Cursor(op.P1);
        long rowid = 1;
        if (cursor?.FtsTable != null)
        {
            rowid = cursor.FtsTable.Docs.Count > 0 ? cursor.FtsTable.MaxRowid + 1 : 1;
        }
        else if (cursor?.RTreeTable != null)
        {
            if (!cursor.RTreeTable.TryGetUnusedRowid(out rowid))
                return FailNewRowidDatabaseFull();
        }
        else if (cursor?.PBtCursor != null)
        {
            var connection = ReferenceEquals(cursor.PBtCursor.Pbtree, _v.Btree) ? _v.Db as SatsaviConnection : null;
            if (connection != null &&
                connection.TryGetCachedNextRowid(cursor.PgnoRoot, out var cachedRowid) &&
                cachedRowid != long.MinValue)
            {
                rowid = cachedRowid;
            }
            else
            {
                connection?.InvalidateRowidCache(cursor.PgnoRoot);
                var rc = cursor.PBtCursor.Last(out int result);
                bool hasRows = rc == ResultCode.OK && result == 0 && !cursor.PBtCursor.Eof();
                if (hasRows && cursor.PBtCursor.IntegerKey() == long.MaxValue)
                {
                    if (!TryChooseUnusedRowid(cursor.PBtCursor, out rowid))
                        return FailNewRowidDatabaseFull();
                }
                else
                {
                    if (hasRows)
                        rowid = cursor.PBtCursor.IntegerKey() + 1;
                }
            }

            cursor.AllocatedRowid = rowid;
            cursor.HasAllocatedRowid = true;
        }
        else if (cursor != null)
        {
            rowid = ++cursor.SeqCount;
        }

        registers[op.P2].SetInt64(rowid);
        return true;
    }

    private bool FailNewRowidDatabaseFull()
    {
        _v.Rc = (int)ResultCode.Full;
        _v.ZErrMsg = "database or disk is full";
        _v.EVdbeState = VdbeState.Halt;
        return false;
    }

    private static bool TryChooseUnusedRowid(BtCursor cursor, out long rowid)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            rowid = (Random.Shared.NextInt64() & (long.MaxValue >> 1)) + 1;
            if (cursor.TableMoveto(rowid, 0, out int result) != ResultCode.OK)
                break;
            if (result != 0)
                return true;
        }

        rowid = 0;
        return false;
    }

    private void ExecuteOpenDuplicate(in VdbeOp op)
    {
        EnsureCursor(op.P1);
        var source = _v.Cursor(op.P2);
        if (source == null)
            return;

        var destination = _v.ApCsr[op.P1];
        destination.ShareEphemeralRowsFrom(source);
        destination.ECurType = source.ECurType;
        destination.PBtCursor = source.PBtCursor;
        destination.IsEphemeral = source.IsEphemeral;
        destination.NullRow = source.NullRow;
        destination.IsTable = source.IsTable;
        destination.PgnoRoot = source.PgnoRoot;
        destination.NField = source.NField;
        destination.IndexData = source.IndexData;
    }

    private void ExecuteOpenPseudo(in VdbeOp op)
    {
        EnsureCursor(op.P1);
        var cursor = _v.ApCsr[op.P1];
        cursor.ECurType = CursorType.Pseudo;
        cursor.PseudoReg = op.P2;
        cursor.NField = (short)op.P3;
        cursor.NullRow = true;
        cursor.IsTable = true;
    }

    private void ExecuteReopenIndex(in VdbeOp op)
    {
        EnsureCursor(op.P1);
        var cursor = _v.ApCsr[op.P1];
        if (cursor.IndexData != null || cursor.PBtCursor != null)
            return;
        if (_v.Db is not SatsaviConnection connection)
            return;

        var index = connection.Schema.FindIndex(op.P4.Z ?? "");
        if (index == null)
            return;

        cursor.IndexData = index;
        cursor.IndexReadIdx = 0;
        cursor.NullRow = true;
        cursor.IsTable = false;
    }
}
