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
            BTree? sourceBtree = ResolveCursorBtree(op.P4.Z);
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

            if (_v.Db is SatsaviConnection vtOpenConn)
            {
                var tblName = op.P4.Z;
                if (tblName != null)
                {
                    var dotIdx = tblName.IndexOf('.');
                    if (dotIdx > 0)
                    {
                        string schemaPrefix = tblName[..dotIdx];
                        var attachedBtree = vtOpenConn.GetAttachedBtree(schemaPrefix);
                        if (attachedBtree != null)
                        {
                            bool wrFlag2 = op.Opcode == Opcode.OpenWrite;
                            var rc3 = attachedBtree.OpenCursor(out BtCursor? btc2, cur.PgnoRoot, wrFlag2, null,
                                _v.CursorPool);
                            if (rc3 != ResultCode.OK || btc2 == null)
                                throw new SatsaviException(
                                    $"Cannot open B-tree cursor for root page {cur.PgnoRoot}.", rc3);
                            cur.PBtCursor = btc2;
                            break;
                        }
                    }

                    var vtTbl = vtOpenConn.Schema.FindTable(tblName);
                    if (vtTbl?.IsFts5 == true)
                    {
                        cur.FtsTable = vtTbl.FtsIndex;
                        break;
                    }

                    if (vtTbl?.IsRTree == true)
                    {
                        cur.RTreeTable = vtTbl.RTreeIndex;
                        break;
                    }

                    if (vtTbl?.IsFts5Vocab == true)
                    {
                        var srcFts = vtOpenConn.Schema.FindTable(vtTbl.Fts5VocabSource ?? "");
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

            if (_v.Btree != null)
            {
                bool wrFlag = op.Opcode == Opcode.OpenWrite;
                var existing = cur.PBtCursor;
                if (existing != null && existing.PgnoRoot == cur.PgnoRoot
                                     && (((existing.CurFlags & CursorFlags.Write) != 0) == wrFlag)
                                     && existing.EState != CursorState.Fault)
                {
                    _v.Btree.MoveToRootPub(existing);
                }
                else
                {
                    existing?.Close(_v.CursorPool);
                    var rc2 = _v.Btree.OpenCursor(out BtCursor? btc, cur.PgnoRoot, wrFlag, null, _v.CursorPool);
                    if (rc2 != ResultCode.OK || btc == null)
                        throw new SatsaviException(
                            $"Cannot open B-tree cursor for root page {cur.PgnoRoot}.", rc2);
                    cur.PBtCursor = btc;
                }
            }

            break;

        } while (false);
    }

    private BTree? ResolveCursorBtree(string? tableName)
    {
        if (tableName != null && _v.Db is SatsaviConnection connection)
        {
            int dot = tableName.IndexOf('.');
            if (dot > 0)
            {
                BTree? attached = connection.GetAttachedBtree(tableName[..dot]);
                if (attached != null)
                    return attached;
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
                if (idxInfo?.RootPage > 0 && _v.Btree != null)
                {
                    cur.PgnoRoot = (uint)idxInfo.RootPage;
                    cur.IsTable = false;
                    bool writeCursor = _v.Btree.TxnState() ==
                        (int)TransactionStatePublic.Write;
                    cur.UseMaterializedIndex = !writeCursor && idxInfo.StorageCurrent;
                    var keyInfo = PersistentIndexStore.CreateKeyInfo(idxInfo);
                    var existing = cur.PBtCursor;
                    if (existing != null && existing.PgnoRoot == cur.PgnoRoot
                                         && (((existing.CurFlags & CursorFlags.Write) != 0) == writeCursor)
                                         && existing.EState != CursorState.Fault
                                         && ReferenceEquals(existing.PKeyInfo, keyInfo))
                    {
                        _v.Btree.MoveToRootPub(existing);
                    }
                    else
                    {
                        existing?.Close(_v.CursorPool);
                        var openRc = _v.Btree.OpenCursor(
                            out BtCursor? persistentCursor,
                            cur.PgnoRoot,
                            writeCursor,
                            keyInfo,
                            _v.CursorPool);
                        if (openRc != ResultCode.OK || persistentCursor == null)
                        {
                            _v.ZErrMsg = $"cannot open persistent index '{idxInfo.Name}': {openRc}";
                            _v.Rc = (int)openRc;
                            _v.EVdbeState = VdbeState.Halt;
                            return false;
                        }
                        cur.PBtCursor = persistentCursor;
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

    private void ExecuteNewRowid(in VdbeOp op, Mem[] registers)
    {
        var cursor = _v.Cursor(op.P1);
        long rowid = 1;
        if (cursor?.FtsTable != null)
        {
            rowid = cursor.FtsTable.Docs.Count > 0 ? cursor.FtsTable.MaxRowid + 1 : 1;
        }
        else if (cursor?.RTreeTable != null)
        {
            rowid = cursor.RTreeTable.Entries.Count > 0 ? cursor.RTreeTable.MaxRowid + 1 : 1;
        }
        else if (cursor?.PBtCursor != null)
        {
            var connection = _v.Db as SatsaviConnection;
            if (connection != null &&
                connection.TryTakeCachedNextRowid(cursor.PgnoRoot, out var cachedRowid))
            {
                rowid = cachedRowid;
            }
            else
            {
                var rc = cursor.PBtCursor.Last(out int result);
                if (rc == ResultCode.OK && result == 0 && !cursor.PBtCursor.Eof())
                    rowid = cursor.PBtCursor.IntegerKey() + 1;
                connection?.NoteInsertedRowid(cursor.PgnoRoot, rowid);
            }
        }
        else if (cursor != null)
        {
            rowid = ++cursor.SeqCount;
        }

        registers[op.P2].SetInt64(rowid);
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
