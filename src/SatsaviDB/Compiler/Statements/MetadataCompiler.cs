using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static class MetadataCompiler
{
    internal static void Compile(AnalyzeStmt ana, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        b.AddOp4Str(Opcode.Analyze, 0, 0, 0, ana.Schema ?? "main");
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    internal static void Compile(CreateVirtualTableStmt cvt, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp4Str(Opcode.CreateVirtualTable, 0, 0, 0,
            $"{cvt.Name}|||{cvt.ModuleName}|||{string.Join("|||", cvt.ModuleArgs)}");
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    internal static void Compile(ReindexStmt rei, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        var targets = new List<(TableInfo table, IndexInfo idx)>();
        if (rei.Target != null)
        {
            var tbl = schema.FindTable(rei.Target, rei.Schema ?? "main");
            if (tbl != null)
            {
                foreach (var idx in schema.IndexesForTable(tbl.Name))
                    targets.Add((tbl, idx));
            }
            else
            {
                var ix = schema.FindIndex(rei.Target);
                if (ix != null)
                {
                    var t2 = schema.FindTable(ix.TableName, rei.Schema ?? "main");
                    if (t2 != null) targets.Add((t2, ix));
                }
            }
        }
        else
        {
            foreach (var tbl in schema.Tables)
                foreach (var idx in schema.IndexesForTable(tbl.Name))
                    targets.Add((tbl, idx));
        }

        foreach (var (table, idx) in targets)
        {
            int tblCsr2 = 0, idxCsr2 = 1;
            b.AllocCursor(2);
            b.AddOp3(Opcode.OpenRead, tblCsr2, table.RootPage > 0 ? table.RootPage : 1, 0);
            b.AddOp4Str(Opcode.OpenIndex, idxCsr2, 0, 0, idx.Name);

            b.AddOp2(Opcode.EphClear, idxCsr2, 0);

            var rctx = new CompileContext { Builder = b, Schema = schema };
            rctx.Tables.Add((table.Name, table, tblCsr2));

            int endLbl2 = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, tblCsr2, endLbl2);
            int loopTop2 = b.Vdbe.NOp;

            int nIdxCols = idx.Columns.Count;
            int keysBase = rctx.AllocTemp(nIdxCols + 1);
            int idxRreg = keysBase + nIdxCols;

            int notInIndex = -1;
            if (idx.WhereExpr != null)
            {
                int predicateReg = rctx.AllocTemp();
                ExprCompiler.Compile(idx.WhereExpr, predicateReg, rctx);
                notInIndex = b.AddOp3(Opcode.IfNot, predicateReg, 0, 0);
            }

            for (int ci3 = 0; ci3 < nIdxCols; ci3++)
            {
                var columnExpr = ci3 < idx.ColumnExprs.Count ? idx.ColumnExprs[ci3] : null;
                if (columnExpr != null)
                {
                    ExprCompiler.Compile(columnExpr, keysBase + ci3, rctx);
                    continue;
                }

                int colPos = idx.ColumnIndexes.Count > ci3 ? idx.ColumnIndexes[ci3] : ci3;
                b.AddOp3(Opcode.Column, tblCsr2, colPos, keysBase + ci3);
            }
            b.AddOp2(Opcode.Rowid, tblCsr2, idxRreg);

            int keyRec2 = rctx.AllocTemp();
            b.AddOp3(Opcode.MakeRecord, keysBase, nIdxCols + 1, keyRec2);
            b.AddOp4Str(Opcode.IdxInsert, idxCsr2, keyRec2, 0, idx.Name);
            if (notInIndex >= 0)
                b.JumpHere(notInIndex);

            b.AddOp2(Opcode.Next, tblCsr2, loopTop2);
            b.ResolveLabel(endLbl2);
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    internal static TableInfo MakeStubTable(string name)
        => new TableInfo { Name = name, Schema = "main" };

    internal static TableInfo MakeSubSelectTableInfo(string alias, Select subSel, List<string>? columnNames = null)
    {
        var ti = new TableInfo { Name = alias, Schema = "main" };

        var branch = subSel;
        while (branch.Prior != null) branch = branch.Prior;
        int idx = 0;
        foreach (var col in branch.Columns)
        {
            string colName = (columnNames != null && idx < columnNames.Count)
                ? columnNames[idx]
                : col.Alias ?? (col.Expression?.Kind == ExprKind.Column ? col.Expression.Name ?? $"col{idx}" : $"col{idx}");
            ti.Columns.Add(new ColumnInfo { Name = colName, Index = idx++ });
        }
        return ti;
    }

    internal static TableInfo MakeTvfTableInfo(string funcName, string alias)
    {
        string fn = funcName.ToLowerInvariant();
        if (fn == "pragma_table_info" || fn == "pragma_table_xinfo")
        {
            var ti2 = new TableInfo { Name = alias, Schema = "main" };
            string[] cols2 = { "cid", "name", "type", "notnull", "dflt_value", "pk" };
            for (int i = 0; i < cols2.Length; i++)
                ti2.Columns.Add(new ColumnInfo { Name = cols2[i], Index = i });
            return ti2;
        }
        if (fn == "generate_series")
        {
            var ti3 = new TableInfo { Name = alias, Schema = "main" };
            ti3.Columns.Add(new ColumnInfo { Name = "value", Index = 0 });
            return ti3;
        }
        if (fn == "pragma_index_list")
        {
            var ti4 = new TableInfo { Name = alias, Schema = "main" };
            string[] cols4 = { "seq", "name", "unique", "origin", "partial" };
            for (int i = 0; i < cols4.Length; i++)
                ti4.Columns.Add(new ColumnInfo { Name = cols4[i], Index = i });
            return ti4;
        }
        return MakeJsonEachTableInfo(alias);
    }

    internal static TableInfo MakeJsonEachTableInfo(string alias)
    {
        var ti = new TableInfo { Name = alias, Schema = "main" };
        string[] cols = { "key", "value", "type", "atom", "id", "parent", "fullkey", "path" };
        for (int i = 0; i < cols.Length; i++)
            ti.Columns.Add(new ColumnInfo { Name = cols[i], Index = i });
        return ti;
    }
}

