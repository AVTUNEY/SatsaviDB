using System;
using System.Collections.Generic;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    internal static string ReconstructCreateTableSql(CreateTableStmt ct)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("CREATE TABLE ");
        if (ct.IfNotExists) sb.Append("IF NOT EXISTS ");
        if (ct.Schema != null && ct.Schema != "main" && ct.Schema != "")
            sb.Append($"\"{EscapeIdent(ct.Schema)}\".");
        sb.Append($"\"{EscapeIdent(ct.Table)}\" (");

        bool first = true;
        foreach (var col in ct.Columns)
        {
            if (!first) sb.Append(", ");
            first = false;
            sb.Append($"\"{EscapeIdent(col.Name)}\"");
            if (col.TypeName != null) sb.Append($" {col.TypeName}");
            if (col.NotNull) sb.Append(" NOT NULL");
            if (col.PrimaryKey)
            {
                sb.Append(" PRIMARY KEY");
                if (col.Autoincrement) sb.Append(" AUTOINCREMENT");
            }
            if (col.Unique && !col.PrimaryKey) sb.Append(" UNIQUE");
        }

        foreach (var tc in ct.Constraints)
        {
            sb.Append(", ");
            switch (tc.Type)
            {
                case TableConstraint.Kind.PrimaryKey:
                    sb.Append("PRIMARY KEY (");
                    sb.Append(string.Join(", ", tc.Columns.Select(c => $"\"{EscapeIdent(c)}\"")));
                    sb.Append(')');
                    break;
                case TableConstraint.Kind.Unique:
                    sb.Append("UNIQUE (");
                    sb.Append(string.Join(", ", tc.Columns.Select(c => $"\"{EscapeIdent(c)}\"")));
                    sb.Append(')');
                    break;
                case TableConstraint.Kind.ForeignKey:
                    sb.Append("FOREIGN KEY (");
                    sb.Append(string.Join(", ", tc.Columns.Select(c => $"\"{EscapeIdent(c)}\"")));
                    sb.Append($") REFERENCES \"{EscapeIdent(tc.FkTable!)}\"");
                    if (tc.FkColumns != null && tc.FkColumns.Count > 0)
                    {
                        sb.Append(" (");
                        sb.Append(string.Join(", ", tc.FkColumns.Select(c => $"\"{EscapeIdent(c)}\"")));
                        sb.Append(')');
                    }
                    break;
            }
        }

        sb.Append(')');
        if (ct.WithoutRowId) sb.Append(" WITHOUT ROWID");
        if (ct.Strict) sb.Append(" STRICT");
        return sb.ToString();
    }

    private static string EscapeIdent(string name) => name.Replace("\"", "\"\"");

    internal static string ReplaceTableNameInSql(string sql, string oldName, string newName)
    {
        var result = System.Text.RegularExpressions.Regex.Replace(
            sql,
            @"(?<![A-Za-z0-9_$""'`\[])(" + System.Text.RegularExpressions.Regex.Escape(oldName) + @")(?![A-Za-z0-9_$""'`\]])",
            newName,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return result;
    }

    internal static string ReconstructCreateIndexSql(CreateIndexStmt ci)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("CREATE ");
        if (ci.Unique) sb.Append("UNIQUE ");
        sb.Append("INDEX ");
        if (ci.IfNotExists) sb.Append("IF NOT EXISTS ");
        sb.Append($"\"{EscapeIdent(ci.Index)}\" ON \"{EscapeIdent(ci.Table)}\" (");
        bool first = true;
        foreach (var col in ci.Columns)
        {
            if (!first) sb.Append(", ");
            first = false;
            if (col.Expr != null && col.Expr.Kind != ExprKind.Column)
            {

                sb.Append(col.Expr.Name ?? "expr");
            }
            else
            {
                sb.Append($"\"{EscapeIdent(col.Expr?.Name ?? "")}\"");
            }
            if (col.Desc) sb.Append(" DESC");
        }
        sb.Append(')');
        return sb.ToString();
    }
}
