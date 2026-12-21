using System.Buffers;
using SatsaviDB.Compiler;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool ExecuteInsert(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            if (_v.Db is SatsaviConnection qoConn && qoConn.QueryOnly)
                throw new InvalidOperationException("attempt to write a readonly database");
            var cur = _v.Cursor(op.P1);
            if (cur == null) break;

            long rowid = op.Opcode == Opcode.InsertInt
                ? (long)op.P3
                : aMem[op.P3].I;
            ref var recMem = ref aMem[op.P2];
            byte[]? recDataBuf = recMem.Z;
            int recDataLen = recMem.N;
            if (recDataBuf == null)
            {
                NoteRowInserted(in op, rowid);
                break;
            }

            if (cur.FtsTable != null)
            {
                var vals = DecodeRecordStrings(recDataBuf.AsSpan(0, recDataLen));
                if (vals.Length > 0 && vals[0] is { } command)
                    return AcceptsFtsCommand(command);
                if (!WriteVirtualTableContent(cur.FtsTable.ContentTable, rowid, recDataBuf, recDataLen))
                    return false;
                cur.FtsTable.Index(rowid, vals, recDataBuf.AsSpan(0, recDataLen).ToArray());
                if (_v.Db is SatsaviConnection connFts)
                    connFts.InvalidateFtsCaches();
                NoteRowInserted(in op, rowid);

                break;
            }

            if (cur.RTreeTable != null)
            {
                if (!WriteVirtualTableContent(cur.RTreeTable.ContentTable, rowid, recDataBuf, recDataLen))
                    return false;
                cur.RTreeTable.StoreRecord(rowid, DecodeRecordDoubles(recDataBuf.AsSpan(0, recDataLen)));
                NoteRowInserted(in op, rowid);

                break;
            }

            if (cur.IsEphemeral && cur.EphRows != null)
            {
                byte[] recDataEph = ArrayPool<byte>.Shared.Rent(recDataLen);
                recDataBuf.AsSpan(0, recDataLen).CopyTo(recDataEph);
                if (cur.EphRows is EphemeralRowList ephRows)
                    ephRows.AddPooled(recDataEph);
                else
                    cur.EphRows.Add(recDataEph);
                EphemeralRowFingerprintListPool.Return(
                    cur.EphRowFingerprints as EphemeralRowFingerprintList);
                cur.EphRowFingerprints = null;
                EphemeralSetPool.Return(cur.EphValueSet as EphemeralStringSet);
                cur.EphValueSet = null;
                EphemeralRowFingerprintSetPool.Return(cur.EphFingerprintSet as EphemeralRowFingerprintSet);
                cur.EphFingerprintSet = null;
                break;
            }

            if (cur.PBtCursor != null)
            {
                var payload = new BtreePayload
                {
                    NKey = rowid,
                    PData = recDataBuf,
                    NData = recDataLen,
                };
                int insertFlags = 0;
                bool replacesCurrentRow = false;
                if ((op.P5 & VdbeOpFlags.InsertUseCurrentPosition) != 0 &&
                    cur.PBtCursor.EState == CursorState.Valid &&
                    cur.PBtCursor.IntegerKey() == rowid)
                {
                    insertFlags = (int)BtreeInsertFlags.UseCurrentPosition;
                    replacesCurrentRow = true;
                }
                var irc = cur.PBtCursor.Insert(payload, insertFlags, 0);
                if (irc != ResultCode.OK)
                {
                    _v.Rc = (int)irc;
                    _v.ZErrMsg = $"Insert failed: {irc}";
                    return false;
                }

                if (replacesCurrentRow)
                {
                    InvalidateRowidPayloadCache(cur.PgnoRoot, rowid);
                }
                else
                {
                    if (_v.Db is SatsaviConnection rowidConn && ReferenceEquals(cur.PBtCursor?.Pbtree, _v.Btree))
                    {
                        if (cur.HasAllocatedRowid && cur.AllocatedRowid == rowid)
                            rowidConn.NoteInsertedRowid(cur.PgnoRoot, rowid);
                        else
                            rowidConn.InvalidateRowidCache(cur.PgnoRoot);
                    }
                    ClearRowidExistsCaches(cur.PgnoRoot);
                }

                cur.HasAllocatedRowid = false;
            }

            InvalidateCursorRowCache(cur);
            _v.CacheCtr++;
            NoteRowInserted(in op, rowid);

            break;

        } while (false);
        return true;
    }

    private bool AcceptsFtsCommand(string command)
    {
        if (command.ToLowerInvariant() is "optimize" or "rebuild" or "integrity-check" or "merge")
            return true;
        _v.Rc = (int)ResultCode.Error;
        _v.ZErrMsg = "SQL logic error";
        return false;
    }

    private long _lastInsertRowidBeforeRow;
    private bool _insertedRowSetLastRowid;

    private void NoteRowInserted(in VdbeOp op, long rowid)
    {
        if (op.P1 == 0 && _v.CountedRowChanges == RowChangeCounting.Inserts)
            _v.NChange++;
        _insertedRowSetLastRowid = false;
        if ((op.P5 & VdbeOpFlags.InsertSetsLastRowid) != 0 && _v.Db is SatsaviConnection connection)
        {
            _lastInsertRowidBeforeRow = connection.LastInsertRowid;
            _insertedRowSetLastRowid = true;
            connection.LastInsertRowid = rowid;
        }
    }

    private void NoteRowDeleted(in VdbeOp op)
    {
        if (op.P1 == 0 && _v.CountedRowChanges == RowChangeCounting.Deletes)
            _v.NChange++;
    }

    private bool ExecuteDelete(in VdbeOp op)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (cur?.FtsTable != null)
            {
                if (!WriteVirtualTableContent(cur.FtsTable.ContentTable, cur.FtsCurrentRowid, null, 0))
                    return false;
                cur.FtsTable.Remove(cur.FtsCurrentRowid);
                if (_v.Db is SatsaviConnection connFtsDel)
                    connFtsDel.InvalidateFtsCaches();
                NoteRowDeleted(in op);

                break;
            }

            if (cur?.RTreeTable != null)
            {
                if (!WriteVirtualTableContent(cur.RTreeTable.ContentTable, cur.RTreeCurrentRowid, null, 0))
                    return false;
                cur.RTreeTable.Remove(cur.RTreeCurrentRowid);
                NoteRowDeleted(in op);

                break;
            }

            if (cur?.PBtCursor != null)
            {
                var drc = cur.PBtCursor.Delete(op.P2);
                if (drc == ResultCode.OK)
                {
                    if (_v.Db is SatsaviConnection rowidConn)
                        rowidConn.InvalidateRowidCache(cur.PgnoRoot);
                    ClearRowidExistsCaches(cur.PgnoRoot);
                    NoteRowDeleted(in op);
                }
                else
                {
                    _v.Rc = (int)drc;
                    _v.ZErrMsg = $"Delete failed: {drc}";
                    return false;
                }

                InvalidateCursorRowCache(cur);
                _v.CacheCtr++;
            }
            else
            {
                NoteRowDeleted(in op);
            }

            break;

        } while (false);
        return true;
    }

    private bool ExecuteIndexInsert(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (cur?.IndexData == null) break;
            int nCols = op.P3;
            long rowid = IntVal(aMem[op.P2 + nCols]);
            if (UsesNativePersistentIndex(cur))
            {
                var nativeKeys = aMem.AsSpan(op.P2, nCols);
                bool anyNull = false;
                for (int i = 0; i < nativeKeys.Length; i++)
                {
                    if ((nativeKeys[i].Flags & MemFlags.Null) == 0) continue;
                    anyNull = true;
                    break;
                }
                if (cur.IndexData.Unique && !anyNull)
                {
                    var conflictRc = PersistentIndexStore.HasPrefixConflict(
                        cur.PBtCursor!, cur.IndexData, nativeKeys, rowid,
                        out bool conflict);
                    if (conflictRc != ResultCode.OK)
                    {
                        _v.ZErrMsg = $"persistent index conflict probe failed: {conflictRc}";
                        _v.Rc = (int)conflictRc;
                        _v.EVdbeState = VdbeState.Halt;
                        return false;
                    }
                    if (conflict)
                        throw UniqueConstraintFailure(cur.IndexData);
                }
                var nativeInsertRc = PersistentIndexStore.Upsert(
                    cur.PBtCursor!, nativeKeys, rowid);
                if (nativeInsertRc != ResultCode.OK)
                {
                    _v.ZErrMsg = $"persistent index insert failed: {nativeInsertRc}";
                    _v.Rc = (int)nativeInsertRc;
                    _v.EVdbeState = VdbeState.Halt;
                    return false;
                }
                cur.IndexData.MarkStorageStale();
                break;
            }
            var keys = new global::SatsaviDB.Execution.Mem[nCols];
            for (int i = 0; i < nCols; i++)
                keys[i] = Mem.CloneMem(aMem[op.P2 + i]);

            if (cur.IndexData.Unique && nCols > 0)
            {
                bool anyNull = false;
                for (int i = 0; i < nCols; i++)
                    if ((keys[i].Flags & MemFlags.Null) != 0)
                    {
                        anyNull = true;
                        break;
                    }

                if (!anyNull)
                {
                    int chkPos = cur.IndexData.FindFirstGE(keys, nCols);
                    if (chkPos < cur.IndexData.Entries.Count)
                    {
                        var existing = cur.IndexData.Entries[chkPos];
                        if (cur.IndexData.CompareKeys(existing.Keys, keys, nCols) == 0
                            && existing.Rowid != rowid)
                            throw UniqueConstraintFailure(cur.IndexData);
                    }
                }
            }

            int pos = cur.IndexData.FindInsertPos(keys, rowid, nCols);
            if (cur.PBtCursor != null)
            {
                var persistRc = PersistentIndexStore.Upsert(cur.PBtCursor, keys, rowid);
                if (persistRc != ResultCode.OK)
                {
                    _v.ZErrMsg = $"persistent index insert failed: {persistRc}";
                    _v.Rc = (int)persistRc;
                    _v.EVdbeState = VdbeState.Halt;
                    return false;
                }
            }
            var entry = new IndexEntry(keys, rowid);
            if (pos == cur.IndexData.Entries.Count)
                cur.IndexData.Entries.Add(entry);
            else
                cur.IndexData.Entries.Insert(pos, entry);
            if (_v.Db is SatsaviConnection idxInsertConn)
                idxInsertConn.RecordIndexInsert(cur.IndexData, entry);
            cur.IndexData.InvalidateExactKeyCache(suppressRebuild: true);
            break;

        } while (false);
        return true;
    }

    private SatsaviException UniqueConstraintFailure(IndexInfo index)
    {
        RestoreLastInsertRowid();
        return UniqueConstraintException(index);
    }

    private void RestoreLastInsertRowid()
    {
        if (_insertedRowSetLastRowid && _v.Db is SatsaviConnection connection)
            connection.LastInsertRowid = _lastInsertRowidBeforeRow;
        _insertedRowSetLastRowid = false;
    }

    internal static SatsaviException UniqueConstraintException(IndexInfo index)
        => new(UniqueConstraintMessage(index), (int)ResultCode.Constraint, UniqueConstraintCode(index));

    internal static int UniqueConstraintCode(IndexInfo index)
        => index.IsPrimaryKey ? ExtendedResultCode.ConstraintPrimaryKey : ExtendedResultCode.ConstraintUnique;

    internal static string UniqueConstraintMessage(IndexInfo index)
    {
        for (int i = 0; i < index.ColumnExprs.Count; i++)
        {
            if (index.ColumnExprs[i] is { Kind: not ExprKind.Column })
                return $"UNIQUE constraint failed: index '{index.Name}'";
        }

        var columns = new System.Text.StringBuilder("UNIQUE constraint failed: ");
        for (int i = 0; i < index.Columns.Count; i++)
        {
            if (i > 0)
                columns.Append(", ");
            string column = i < index.ColumnExprs.Count && index.ColumnExprs[i] is { } collated
                ? collated.Name ?? ""
                : index.Columns[i];
            columns.Append(index.TableName).Append('.').Append(column);
        }

        return columns.ToString();
    }

    private bool ExecuteIndexDelete(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (cur?.IndexData == null) break;
            int nCols = op.P3;
            long rowid = IntVal(aMem[op.P2 + nCols]);
            if (UsesNativePersistentIndex(cur))
            {
                var nativeDeleteRc = PersistentIndexStore.Delete(
                    cur.PBtCursor!, aMem.AsSpan(op.P2, nCols), rowid);
                if (nativeDeleteRc != ResultCode.OK &&
                    nativeDeleteRc != ResultCode.NotFound)
                {
                    _v.ZErrMsg = $"persistent index delete failed: {nativeDeleteRc}";
                    _v.Rc = (int)nativeDeleteRc;
                    _v.EVdbeState = VdbeState.Halt;
                    return false;
                }
                cur.IndexData.MarkStorageStale();
                break;
            }
            var keys = FillSearchKeyBuf(aMem, op.P2, nCols);
            int pos = cur.IndexData.FindExact(keys, rowid, nCols);
            if (pos >= 0)
            {
                var removed = cur.IndexData.Entries[pos];
                if (cur.PBtCursor != null)
                {
                    var persistRc = PersistentIndexStore.Delete(cur.PBtCursor, keys, rowid);
                    if (persistRc != ResultCode.OK)
                    {
                        _v.ZErrMsg = $"persistent index delete failed: {persistRc}";
                        _v.Rc = (int)persistRc;
                        _v.EVdbeState = VdbeState.Halt;
                        return false;
                    }
                }
                cur.IndexData.Entries.RemoveAt(pos);
                if (_v.Db is SatsaviConnection idxDeleteConn)
                    idxDeleteConn.RecordIndexDelete(cur.IndexData, removed);
                cur.IndexData.InvalidateExactKeyCache(suppressRebuild: true);
            }

            break;
        } while (false);
        return true;
    }

    private bool WriteVirtualTableContent(string? contentTable, long rowid, byte[]? record, int recordLength)
    {
        if (contentTable == null || _v.Btree == null || _v.Db is not SatsaviConnection connection)
            return true;
        (BTree btree, uint rootPage) = connection.VirtualTableContent(contentTable);
        var rc = btree.OpenCursor(out BtCursor? cursor, rootPage, wrFlag: true, keyInfo: null);
        if (rc != ResultCode.OK || cursor == null)
            return FailVirtualTableContentWrite(rc);
        bool written = false;
        try
        {
            rc = cursor.TableMoveto(rowid, 0, out int result);
            if (rc == ResultCode.OK && result == 0 && cursor.EState == CursorState.Valid)
                rc = cursor.Delete(0);
            if (rc == ResultCode.OK && record != null)
            {
                rc = cursor.Insert(new BtreePayload
                {
                    NKey = rowid,
                    PData = record,
                    NData = recordLength,
                }, 0, 0);
            }
            written = rc == ResultCode.OK;
        }
        finally
        {
            cursor.Close();
            if (!written)
                connection.MarkVirtualTablesStale();
        }

        return written || FailVirtualTableContentWrite(rc);
    }

    private bool FailVirtualTableContentWrite(ResultCode rc)
    {
        _v.Rc = (int)rc;
        _v.ZErrMsg = $"virtual table content write failed: {rc}";
        return false;
    }
}
