using SatsaviDB.Storage;
using SatsaviDB.Utils.Memory;

namespace SatsaviDB.Vdbe;

public sealed partial class VdbeExecutor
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
            bool preserveReadCaches = op.Opcode == Opcode.OpenRead &&
                                      cur.PgnoRoot == rootPage &&
                                      cur.IsTable == isTable;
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
            cur.Fts5VocabRows = null;
            cur.RTreeTable = null;
            cur.RTreeScanEnum = null;
            cur.RTreeMatchRowids = null;
            if (!preserveReadCaches)
            {
                cur.RowidExistsCacheValues = null;
                cur.RowidPayloadCacheKeys = null;
                cur.RowidPayloadCacheRows = null;
                cur.SmallRowidSetValid = false;
                cur.SmallRowidSetLength = 0;
                cur.SmallRowidSetDense = false;
            }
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
                            if (rc3 == ResultCode.OK && btc2 != null)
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
                    if (rc2 == ResultCode.OK && btc != null)
                        cur.PBtCursor = btc;
                }
            }

            break;

        } while (false);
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
                    var openRc = _v.Btree.OpenCursor(
                        out BtCursor? persistentCursor,
                        cur.PgnoRoot,
                        writeCursor,
                        keyInfo: PersistentIndexStore.CreateKeyInfo(idxInfo),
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

            cur.IndexReadIdx = 0;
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
}
