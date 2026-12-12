using System.Globalization;
using System.Text;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class ExprCompiler
{
    internal static int EmitTableColumnRead(VdbeBuilder b, int cursor, int column, ColumnInfo? info, int targetReg)
    {
        if (TryGetMissingFieldDefault(info, out Mem defaultValue))
            return b.AddOp4(Opcode.Column, cursor, column, targetReg, new P4Union { P = defaultValue }, P4Type.Mem);
        return b.AddOp3(Opcode.Column, cursor, column, targetReg);
    }

    internal static int EmitTableColumnRead(VdbeBuilder b, int cursor, int column, TableInfo? table, int targetReg)
    {
        ColumnInfo? info = table != null && (uint)column < (uint)table.Columns.Count ? table.Columns[column] : null;
        return EmitTableColumnRead(b, cursor, column, info, targetReg);
    }

    internal static bool HasMissingFieldDefault(ColumnInfo? info) => TryGetMissingFieldDefault(info, out _);

    private static bool TryGetMissingFieldDefault(ColumnInfo? info, out Mem value)
    {
        value = default;
        if (info?.DefaultExpr == null || info.IsGenerated)
            return false;
        if (!TryEvaluateConstantDefault(info.DefaultExpr, out value))
            return false;
        if ((value.Flags & MemFlags.Null) != 0)
            return false;
        VdbeMem.ApplyStorageAffinity(ref value, DeclaredTypeAffinity(info.TypeName), 1);
        if ((value.Flags & (MemFlags.Str | MemFlags.Blob)) != 0)
        {
            byte[] owned = value.Z == null ? System.Array.Empty<byte>() : value.Z.AsSpan(0, value.N).ToArray();
            MemFlags kind = value.Flags & (MemFlags.Str | MemFlags.Blob | MemFlags.Term);
            value.Release();
            value.Z = owned;
            value.N = owned.Length;
            value.Flags = kind | MemFlags.Static;
        }
        return true;
    }

    private static bool TryEvaluateConstantDefault(Expr expr, out Mem value)
    {
        value = new Mem();
        switch (expr.Kind)
        {
            case ExprKind.Lit_Null:
                return true;
            case ExprKind.Lit_Int:
                value.SetInt64(expr.IntVal);
                return true;
            case ExprKind.Lit_Float:
                value.SetDouble(expr.FloatVal);
                return true;
            case ExprKind.Lit_String:
                byte[] text = Encoding.UTF8.GetBytes(expr.StrVal ?? string.Empty);
                value.SetString(text, text.Length);
                value.Flags |= MemFlags.Static;
                return true;
            case ExprKind.Lit_Blob:
                byte[] blob = HexDecode(expr.StrVal ?? string.Empty);
                value.SetBlob(blob, blob.Length);
                value.Flags |= MemFlags.Static;
                return true;
            case ExprKind.Unary when expr.Name == "-" && expr.Args is { Count: 1 }:
                if (!TryEvaluateConstantDefault(expr.Args[0], out Mem operand))
                    return false;
                if ((operand.Flags & MemFlags.Int) != 0 && operand.I != long.MinValue)
                    value.SetInt64(-operand.I);
                else if ((operand.Flags & MemFlags.Real) != 0)
                    value.SetDouble(-operand.R);
                else
                    return false;
                return true;
            default:
                return false;
        }
    }

    internal static Affinity ColumnComparisonAffinity(ColumnInfo column)
    {
        if (column.ResultAffinity is { } resultAffinity)
            return resultAffinity;
        if (QueryPlanningHelpers.IsIntegerPrimaryKey(column))
            return Affinity.Integer;
        var affinity = DeclaredTypeAffinity(column.TypeName);
        return affinity == Affinity.Text ? Affinity.Text : affinity == Affinity.Blob ? Affinity.Blob : Affinity.Numeric;
    }

    internal static Affinity ColumnStorageAffinity(TableInfo table, ColumnInfo column)
    {
        if (table.IsStrict && IsStrictAnyColumn(column))
            return Affinity.Blob;
        return DeclaredTypeAffinity(column.TypeName);
    }

    internal static void EmitStorageAffinity(VdbeBuilder b, TableInfo table, int baseReg, int columnCount)
    {
        int count = Math.Min(columnCount, table.Columns.Count);
        var affinities = new char[count];
        bool converts = false;
        for (int i = 0; i < count; i++)
        {
            affinities[i] = (char)ColumnStorageAffinity(table, table.Columns[i]);
            converts |= affinities[i] != (char)Affinity.Blob;
        }
        if (converts)
            b.AddOp4Str(Opcode.Affinity, baseReg, count, 1, new string(affinities));
    }

    internal static void EmitColumnStorageAffinity(VdbeBuilder b, TableInfo table, int column, int reg)
    {
        Affinity affinity = ColumnStorageAffinity(table, table.Columns[column]);
        if (affinity != Affinity.Blob)
            b.AddOp4Str(Opcode.Affinity, reg, 1, 1, ((char)affinity).ToString());
    }

    private static void CompileVirtualGeneratedColumn(ColumnInfo column, int targetReg, CompileContext ctx)
    {
        Compile(column.GeneratedExpr!, targetReg, ctx);
        Affinity affinity = DeclaredTypeAffinity(column.TypeName);
        if (affinity != Affinity.Blob)
            ctx.Builder.AddOp4Str(Opcode.Affinity, targetReg, 1, 1, ((char)affinity).ToString());
    }

    private static bool IsStrictAnyColumn(ColumnInfo column)
        => string.IsNullOrWhiteSpace(column.TypeName) ||
           SqlIdentifier.Equals(column.TypeName.Trim(), "ANY");

    internal static Affinity DeclaredTypeAffinity(string? typeName)
    {
        if (string.IsNullOrEmpty(typeName))
            return Affinity.Blob;
        string upper = typeName.ToUpper(CultureInfo.InvariantCulture);
        if (upper.Contains("INT", StringComparison.Ordinal))
            return Affinity.Integer;
        if (upper.Contains("CHAR", StringComparison.Ordinal) ||
            upper.Contains("CLOB", StringComparison.Ordinal) ||
            upper.Contains("TEXT", StringComparison.Ordinal))
            return Affinity.Text;
        if (upper.Contains("BLOB", StringComparison.Ordinal))
            return Affinity.Blob;
        if (upper.Contains("REAL", StringComparison.Ordinal) ||
            upper.Contains("FLOA", StringComparison.Ordinal) ||
            upper.Contains("DOUB", StringComparison.Ordinal))
            return Affinity.Real;
        return Affinity.Numeric;
    }
}
