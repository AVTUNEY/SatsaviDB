using SatsaviDB.Utils.Memory;

namespace SatsaviDB.Vdbe;

public sealed partial class VdbeExecutor
{
    private void ExecuteJsonEachOpen(in VdbeOp op)
    {
        do
        {
            int csr = op.P1;
            int argR = op.P2;
            int nArgsJ = op.P3;
            bool isTree = op.P4.Z != null && op.P4.Z.EndsWith("_tree", StringComparison.OrdinalIgnoreCase);

            EnsureCursor(csr);
            var cur = _v.ApCsr[csr];
            cur.IsEphemeral = true;
            cur.NullRow = false;
            if (cur.EphRows == null)
                cur.EphRows = EphemeralRowListPool.Rent();
            if (cur.EphRows is EphemeralRowList erlJ) erlJ.Reset();
            else cur.EphRows.Clear();
            cur.EphRowHashes?.Clear();
            cur.EphRowFingerprints?.Clear();
            EphemeralSetPool.Return(cur.EphValueSet as EphemeralStringSet);
            cur.EphValueSet = null;
            EphemeralRowFingerprintSetPool.Return(cur.EphFingerprintSet as EphemeralRowFingerprintSet);
            cur.EphFingerprintSet = null;
            cur.EphReadIdx = -1;
            cur.EphScanEnd = int.MaxValue;
            cur.ARow = null;
            cur.CacheStatus = uint.MaxValue;

            string? jsonText = null;
            var jm = _v.AMem[argR];
            if ((jm.Flags & MemFlags.Str) != 0 && jm.Z != null)
                jsonText = Utf8Cache.GetOrCreate(jm.Z, 0, jm.N);
            else if ((jm.Flags & MemFlags.Int) != 0)
                jsonText = jm.I.ToString();
            else if ((jm.Flags & MemFlags.Real) != 0)
                jsonText = jm.R.ToString(System.Globalization.CultureInfo.InvariantCulture);

            string basePath = "$";
            if (nArgsJ >= 2)
            {
                var pm = _v.AMem[argR + 1];
                if ((pm.Flags & MemFlags.Str) != 0 && pm.Z != null)
                    basePath = Utf8Cache.GetOrCreate(pm.Z, 0, pm.N);
            }

            if (jsonText != null)
            {
                try
                {
                    using var jdoc = System.Text.Json.JsonDocument.Parse(jsonText);
                    var startEl = basePath == "$"
                        ? jdoc.RootElement
                        : NavigateJsonPath(jdoc.RootElement, basePath);
                    if (startEl.HasValue)
                    {
                        int idCtr = 0;
                        JsonEachPopulate(startEl.Value, cur.EphRows, ref idCtr, 0, basePath, isTree);
                    }
                }
                catch
                {
                }
            }

            break;

        } while (false);
    }

    private void ExecuteTableFunctionOpen(in VdbeOp op)
    {
        do
        {
            int csr = op.P1;
            int arg0Reg = op.P2;
            int nArgs = op.P3;
            string tvfName = op.P4.Z ?? "";

            EnsureCursor(csr);
            var tvfCur = _v.ApCsr[csr];
            tvfCur.IsEphemeral = true;
            tvfCur.NullRow = false;
            if (tvfCur.EphRows == null)
                tvfCur.EphRows = EphemeralRowListPool.Rent();
            if (tvfCur.EphRows is EphemeralRowList erlT) erlT.Reset();
            else tvfCur.EphRows.Clear();
            tvfCur.EphRowHashes?.Clear();
            tvfCur.EphRowFingerprints?.Clear();
            EphemeralSetPool.Return(tvfCur.EphValueSet as EphemeralStringSet);
            tvfCur.EphValueSet = null;
            EphemeralRowFingerprintSetPool.Return(tvfCur.EphFingerprintSet as EphemeralRowFingerprintSet);
            tvfCur.EphFingerprintSet = null;
            tvfCur.EphReadIdx = -1;
            tvfCur.EphScanEnd = int.MaxValue;
            tvfCur.ARow = null;
            tvfCur.CacheStatus = uint.MaxValue;

            if (string.Equals(tvfName, "json_each", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tvfName, "json_tree", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tvfName, "jsonb_each", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tvfName, "jsonb_tree", StringComparison.OrdinalIgnoreCase))
            {
                bool isTree2 = tvfName.EndsWith("_tree", StringComparison.OrdinalIgnoreCase);
                string? jsonText2 = null;
                var jm2 = _v.AMem[arg0Reg];
                if ((jm2.Flags & MemFlags.Str) != 0 && jm2.Z != null)
                    jsonText2 = Utf8Cache.GetOrCreate(jm2.Z, 0, jm2.N);
                else if ((jm2.Flags & MemFlags.Int) != 0)
                    jsonText2 = jm2.I.ToString();
                else if ((jm2.Flags & MemFlags.Real) != 0)
                    jsonText2 = jm2.R.ToString(System.Globalization.CultureInfo.InvariantCulture);

                string basePath2 = "$";
                if (nArgs >= 2)
                {
                    var pm2 = _v.AMem[arg0Reg + 1];
                    if ((pm2.Flags & MemFlags.Str) != 0 && pm2.Z != null)
                        basePath2 = Utf8Cache.GetOrCreate(pm2.Z, 0, pm2.N);
                }

                if (jsonText2 != null)
                {
                    try
                    {
                        using var jdoc2 = System.Text.Json.JsonDocument.Parse(jsonText2);
                        var startEl2 = basePath2 == "$"
                            ? jdoc2.RootElement
                            : NavigateJsonPath(jdoc2.RootElement, basePath2);
                        if (startEl2.HasValue)
                        {
                            int idCtr2 = 0;
                            JsonEachPopulate(startEl2.Value, tvfCur.EphRows, ref idCtr2, 0, basePath2, isTree2);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            else if (string.Equals(tvfName, "pragma_table_info", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(tvfName, "pragma_table_xinfo", StringComparison.OrdinalIgnoreCase))
            {
                string? tblArg = null;
                var am0 = _v.AMem[arg0Reg];
                if ((am0.Flags & MemFlags.Str) != 0 && am0.Z != null)
                    tblArg = Utf8Cache.GetOrCreate(am0.Z, 0, am0.N);
                if (tblArg != null && _v.Db is SatsaviConnection ptiConn)
                {
                    var ptiTbl = ptiConn.Schema.FindTable(tblArg, "main");
                    if (ptiTbl != null)
                    {
                        var row2 = new Mem[6];
                        for (int ci2 = 0; ci2 < ptiTbl.Columns.Count; ci2++)
                        {
                            var col2 = ptiTbl.Columns[ci2];
                            row2[0] = new Mem { Flags = MemFlags.Int, I = ci2 };
                            row2[1] = StringMem(col2.Name);
                            row2[2] = StringMem(col2.TypeName ?? "");
                            row2[3] = new Mem { Flags = MemFlags.Int, I = col2.NotNull ? 1 : 0 };
                            row2[4] = new Mem { Flags = MemFlags.Null };
                            row2[5] = new Mem { Flags = MemFlags.Int, I = col2.PrimaryKey ? 1 : 0 };
                            AddSerializedEphRow(tvfCur.EphRows, row2);
                            (tvfCur.EphRowHashes ??= new List<string>()).Add(MakeRowHash(row2));
                        }
                    }
                }
            }
            else if (string.Equals(tvfName, "generate_series", StringComparison.OrdinalIgnoreCase))
            {
                long start = 0, stop = 0, step = 1;
                if (nArgs >= 1)
                {
                    var ma = _v.AMem[arg0Reg];
                    start = IntVal(ma);
                }

                if (nArgs >= 2)
                {
                    var mb = _v.AMem[arg0Reg + 1];
                    stop = IntVal(mb);
                }

                if (nArgs >= 3)
                {
                    var mc = _v.AMem[arg0Reg + 2];
                    step = IntVal(mc);
                    if (step == 0) step = 1;
                }

                var oneMem = new Mem[1];
                oneMem[0].Flags = MemFlags.Int;
                if (step > 0)
                    for (long v = start; v <= stop; v += step)
                    { oneMem[0].I = v; AddSerializedEphRow(tvfCur.EphRows, oneMem); (tvfCur.EphRowHashes ??= new List<string>()).Add(MakeRowHash(oneMem)); }
                else
                    for (long v = start; v >= stop; v += step)
                    { oneMem[0].I = v; AddSerializedEphRow(tvfCur.EphRows, oneMem); (tvfCur.EphRowHashes ??= new List<string>()).Add(MakeRowHash(oneMem)); }
            }

            break;

        } while (false);
    }
}
