using SatsaviDB.Storage;

namespace SatsaviDB.Vdbe;

public sealed partial class VdbeExecutor
{
    private bool ExecuteRewind(in VdbeOp op)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (cur == null)
            {
                return true;
            }

            if (cur.PVCur is JsonTableCursorState jsonState)
            {
                if (!jsonState.Rewind())
                {
                    cur.NullRow = true;
                    return true;
                }
                cur.NullRow = false;
                cur.CacheStatus = uint.MaxValue;
                break;
            }

            if (cur.FtsTable != null)
            {
                cur.FtsScanEnum?.Dispose();
                IEnumerable<long> ftsRows = cur.FtsMatchRows ?? (IEnumerable<long>)cur.FtsTable.Docs.Keys;
                cur.FtsScanEnum = ftsRows.GetEnumerator();
                if (!cur.FtsScanEnum.MoveNext())
                {
                    cur.NullRow = true;
                    return true;
                }

                cur.FtsCurrentRowid = cur.FtsScanEnum.Current;
                if (_v.Db is SatsaviConnection ftsConn)
                    ftsConn.LastFtsRowid = cur.FtsCurrentRowid;
                cur.NullRow = false;
                break;
            }

            if (cur.Fts5VocabRows != null)
            {
                cur.Fts5VocabIdx = 0;
                if (cur.Fts5VocabRows.Count == 0)
                {
                    cur.NullRow = true;
                    return true;
                }

                cur.NullRow = false;
                break;
            }

            if (cur.RTreeTable != null)
            {
                if (cur.RTreeMatchRowids != null)
                {
                    cur.RTreeMatchIdx = 0;
                    if (cur.RTreeMatchRowids.Count == 0)
                    {
                        cur.NullRow = true;
                        return true;
                    }

                    cur.RTreeCurrentRowid = cur.RTreeMatchRowids[0];
                    cur.RTreeMatchIdx = 1;
                }
                else
                {
                    cur.RTreeScanEnum = cur.RTreeTable.Entries.Keys.GetEnumerator();
                    if (!cur.RTreeScanEnum.MoveNext())
                    {
                        cur.NullRow = true;
                        return true;
                    }

                    cur.RTreeCurrentRowid = cur.RTreeScanEnum.Current;
                }

                cur.NullRow = false;
                break;
            }

            if (cur.ECurType == CursorType.Sorter)
            {
                var s = cur.PSorter;
                if (s == null || s.RowCount == 0)
                {
                    cur.NullRow = true;
                    return true;
                }

                s.ReadIdx = 0;
                cur.NullRow = false;
                break;
            }

            if (UsesNativePersistentIndex(cur))
            {
                var nativeRc = cur.PBtCursor!.First(out int nativeRes);
                if (nativeRc != ResultCode.OK || nativeRes != 0)
                {
                    cur.NullRow = true;
                    return true;
                }
                cur.NullRow = false;
                InvalidateCursorRowCache(cur);
                break;
            }

            if (cur.IndexData != null)
            {
                cur.IndexReadIdx = 0;
                if (cur.IndexData.Entries.Count == 0)
                {
                    cur.NullRow = true;
                    return true;
                }

                cur.NullRow = false;
                break;
            }

            if (cur.IsEphemeral && cur.EphRows != null)
            {
                if (cur.EphRowCount == 0)
                {
                    cur.NullRow = true;
                    return true;
                }

                cur.EphReadIdx = 0;
                cur.EphScanEnd = int.MaxValue;
                cur.NullRow = false;
                cur.LoadEphemeralRow(0);
                cur.CacheStatus = uint.MaxValue;
                break;
            }

            if (cur.PBtCursor == null)
            {
                return true;
            }

            var rc2 = cur.PBtCursor.First(out int pRes);
            if (rc2 != ResultCode.OK || pRes != 0)
            {
                cur.NullRow = true;
                return true;
            }

            cur.NullRow = false;
            InvalidateCursorRowCache(cur);
            break;

        } while (false);
        return false;
    }

    private bool ExecuteNext(in VdbeOp op)
    {
        do
        {
            var cur = _v.Cursor(op.P1);

            if (cur?.PVCur is JsonTableCursorState jsonState)
            {
                if (jsonState.MoveNext())
                {
                    cur.NullRow = false;
                    cur.CacheStatus = uint.MaxValue;
                    _v.CacheCtr++;
                    return true;
                }
                cur.NullRow = true;
                break;
            }

            if (cur?.FtsTable != null)
            {
                if (cur.FtsScanEnum != null && cur.FtsScanEnum.MoveNext())
                {
                    cur.FtsCurrentRowid = cur.FtsScanEnum.Current;
                    if (_v.Db is SatsaviConnection ftsConn)
                        ftsConn.LastFtsRowid = cur.FtsCurrentRowid;
                    cur.NullRow = false;
                    _v.CacheCtr++;
                    return true;
                }

                cur.NullRow = true;
                break;
            }

            if (cur?.Fts5VocabRows != null)
            {
                cur.Fts5VocabIdx++;
                if (cur.Fts5VocabIdx < cur.Fts5VocabRows.Count)
                {
                    cur.NullRow = false;
                    _v.CacheCtr++;
                    return true;
                }

                cur.NullRow = true;
                break;
            }

            if (cur?.RTreeTable != null)
            {
                if (cur.RTreeMatchRowids != null)
                {
                    if (cur.RTreeMatchIdx < cur.RTreeMatchRowids.Count)
                    {
                        cur.RTreeCurrentRowid = cur.RTreeMatchRowids[cur.RTreeMatchIdx++];
                        cur.NullRow = false;
                        _v.CacheCtr++;
                        return true;
                    }

                    cur.NullRow = true;
                    break;
                }

                if (cur.RTreeScanEnum != null && cur.RTreeScanEnum.MoveNext())
                {
                    cur.RTreeCurrentRowid = cur.RTreeScanEnum.Current;
                    cur.NullRow = false;
                    _v.CacheCtr++;
                    return true;
                }

                cur.NullRow = true;
                break;
            }

            if (UsesNativePersistentIndex(cur))
            {
                if (cur!.NullRow) break;
                var nativeRc = cur.PBtCursor!.Next(0);
                if (nativeRc == ResultCode.OK && !cur.PBtCursor.Eof())
                {
                    cur.NullRow = false;
                    InvalidateCursorRowCache(cur);
                    _v.CacheCtr++;
                    return true;
                }
                cur.NullRow = true;
                break;
            }

            if (cur?.IndexData != null)
            {
                cur.IndexReadIdx++;
                if (cur.IndexReadIdx < cur.IndexData.Entries.Count)
                {
                    cur.NullRow = false;
                    _v.CacheCtr++;
                    return true;
                }

                cur.NullRow = true;
                break;
            }

            if (cur?.IsEphemeral == true && cur.EphRows != null)
            {
                cur.EphReadIdx++;
                int ephLimit = Math.Min(cur.EphScanEnd, cur.EphRowCount);
                if (cur.EphReadIdx < ephLimit)
                {
                    cur.NullRow = false;
                    cur.LoadEphemeralRow(cur.EphReadIdx);
                    cur.CacheStatus = uint.MaxValue;
                    _v.CacheCtr++;
                    return true;
                }

                cur.NullRow = true;
                break;
            }

            if (cur?.PBtCursor == null || cur.NullRow) break;
            var rc2 = cur.PBtCursor.Next(0);
            if (rc2 == ResultCode.OK && !cur.PBtCursor.Eof())
            {
                cur.NullRow = false;
                InvalidateCursorRowCache(cur);
                _v.CacheCtr++;
                return true;
            }

            cur.NullRow = true;
            break;

        } while (false);
        return false;
    }

    private bool ExecutePrevious(in VdbeOp op)
    {
        do
        {
            var cur = _v.Cursor(op.P1);

            if (UsesNativePersistentIndex(cur))
            {
                if (cur!.NullRow) break;
                var nativeRc = cur.PBtCursor!.Previous(0);
                if (nativeRc == ResultCode.OK && !cur.PBtCursor.Eof())
                {
                    cur.NullRow = false;
                    InvalidateCursorRowCache(cur);
                    _v.CacheCtr++;
                    return true;
                }
                cur.NullRow = true;
                break;
            }

            if (cur?.IndexData != null)
            {
                if (cur.NullRow) break;
                cur.IndexReadIdx--;
                if (cur.IndexReadIdx >= 0)
                {
                    cur.NullRow = false;
                    _v.CacheCtr++;
                    return true;
                }

                cur.NullRow = true;
                break;
            }

            if (cur?.PBtCursor == null || cur.NullRow) break;
            var rc2 = cur.PBtCursor.Previous(0);
            if (rc2 == ResultCode.OK && !cur.PBtCursor.Eof())
            {
                cur.NullRow = false;
                InvalidateCursorRowCache(cur);
                _v.CacheCtr++;
                return true;
            }

            cur.NullRow = true;
            break;

        } while (false);
        return false;
    }

    private bool ExecuteLast(in VdbeOp op)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (cur?.PBtCursor == null && cur?.IndexData == null)
            {
                return true;
            }

            if (UsesNativePersistentIndex(cur))
            {
                var nativeRc = cur.PBtCursor!.Last(out int nativeRes);
                if (nativeRc != ResultCode.OK || nativeRes != 0)
                {
                    cur.NullRow = true;
                    return true;
                }
                cur.NullRow = false;
                InvalidateCursorRowCache(cur);
                break;
            }

            if (cur!.IndexData != null)
            {
                int count = cur.IndexData.Entries.Count;
                if (count == 0)
                {
                    cur.NullRow = true;
                    return true;
                }

                cur.IndexReadIdx = count - 1;
                cur.NullRow = false;
                break;
            }

            var rc2 = cur.PBtCursor!.Last(out int pRes);
            if (rc2 != ResultCode.OK || pRes != 0)
            {
                cur.NullRow = true;
                return true;
            }

            cur.NullRow = false;
            InvalidateCursorRowCache(cur);
            break;

        } while (false);
        return false;
    }
}
