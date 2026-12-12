using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed class CompoundOrdering
{
    private readonly List<(int Column, bool IsNullTest)> _keys = new();
    private readonly List<int> _descending = new();
    private readonly List<string?> _collations = new();

    private CompoundOrdering()
    {
    }

    public int KeyCount => _keys.Count;

    public int[] Descending => _descending.ToArray();

    public string?[] Collations => _collations.ToArray();

    public static CompoundOrdering Create(
        Select rightmost,
        IReadOnlyList<(Select Sel, CompoundOp Op)> branches,
        IReadOnlyList<string> outputNames,
        DatabaseSchema schema)
    {
        var ordering = new CompoundOrdering();
        for (int i = 0; i < rightmost.OrderBy!.Count; i++)
        {
            OrderByItem item = rightmost.OrderBy[i];
            int column = ResolveColumn(item.Expr, i + 1, branches, outputNames);
            int descending = item.Desc ? 1 : 0;
            if (item.ReversesNulls)
                ordering.Add(column, isNullTest: true, descending, null);
            ordering.Add(column, isNullTest: false, descending,
                item.Expr.Collation ?? ResultCollations.ColumnCollation(rightmost, column, schema, null));
        }

        return ordering;
    }

    public void EmitKeys(VdbeBuilder b, int keyBase, int dataBase)
    {
        for (int k = 0; k < _keys.Count; k++)
        {
            (int column, bool isNullTest) = _keys[k];
            if (isNullTest)
                EmitIsNull(b, dataBase + column, keyBase + k);
            else
                b.AddOp2(Opcode.SCopy, dataBase + column, keyBase + k);
        }
    }

    private static void EmitIsNull(VdbeBuilder b, int valueReg, int targetReg)
    {
        int done = b.MakeLabel();
        b.AddOp2(Opcode.Integer, 1, targetReg);
        b.AddOp2(Opcode.IsNull, valueReg, done);
        b.AddOp2(Opcode.Integer, 0, targetReg);
        b.ResolveLabel(done);
    }

    private void Add(int column, bool isNullTest, int descending, string? collation)
    {
        _keys.Add((column, isNullTest));
        _descending.Add(descending);
        _collations.Add(collation);
    }

    private static int ResolveColumn(
        Expr term, int position, IReadOnlyList<(Select Sel, CompoundOp Op)> branches, IReadOnlyList<string> outputNames)
    {
        if (term.Kind == ExprKind.Lit_Int)
        {
            if (term.IntVal < 1 || term.IntVal > outputNames.Count)
                throw new SatsaviException(
                    $"{Ordinal(position)} ORDER BY term out of range - should be between 1 and {outputNames.Count}");
            return (int)term.IntVal - 1;
        }

        if (term.Kind == ExprKind.Column && term.TableName == null)
        {
            for (int i = 0; i < outputNames.Count; i++)
            {
                if (SqlIdentifier.Equals(outputNames[i], term.Name))
                    return i;
            }
        }

        foreach ((Select branch, _) in branches)
        {
            int column = MatchingResultColumn(term, branch, withinTable: false);
            if (column < 0)
                column = MatchingResultColumn(term, branch, withinTable: true);
            if (column >= 0)
                return column;
        }

        throw new SatsaviException($"{Ordinal(position)} ORDER BY term does not match any column in the result set");
    }

    private static int MatchingResultColumn(Expr term, Select branch, bool withinTable)
    {
        string? key = null;
        for (int i = 0; i < branch.Columns.Count; i++)
        {
            ResultColumn column = branch.Columns[i];
            if (column.IsStar || column.Expression == null || column.Expression.Kind == ExprKind.Star)
                return -1;
            if (term.Kind == ExprKind.Column && term.TableName == null && SqlIdentifier.Equals(column.Alias, term.Name))
                return i;
            if (term.Kind == ExprKind.Column && column.Expression.Kind == ExprKind.Column)
            {
                if (SqlIdentifier.Equals(term.Name, column.Expression.Name) &&
                    (term.TableName == null || column.Expression.TableName == null ||
                     SqlIdentifier.Equals(term.TableName, column.Expression.TableName)))
                    return i;
                continue;
            }

            key ??= StatementSerializer.ExprToSql(WithoutCollation(term));
            Expr candidate = WithoutCollation(column.Expression);
            if (key == (withinTable ? ExpressionText.WithinTable(candidate, out _) : StatementSerializer.ExprToSql(candidate)))
                return i;
        }

        return -1;
    }

    private static Expr WithoutCollation(Expr expr)
    {
        if (expr.Collation == null)
            return expr;
        Expr copy = expr.ShallowCopy();
        copy.Collation = null;
        return copy;
    }

    internal static string Ordinal(int position) => (position % 100 is >= 11 and <= 13 ? 0 : position % 10) switch
    {
        1 => $"{position}st",
        2 => $"{position}nd",
        3 => $"{position}rd",
        _ => $"{position}th",
    };
}
