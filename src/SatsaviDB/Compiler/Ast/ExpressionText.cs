using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class ExpressionText
{
    private const char LiteralQuote = '\'';

    internal static IEqualityComparer<string> Comparer { get; } = new TextComparer();

    internal static string WithinTable(Expr expression, out string table)
    {
        string? qualifier = null;
        Expr copy = AstCloner.Clone(expression);
        if (!TryRemoveQualifier(copy, ref qualifier))
        {
            table = "";
            return StatementSerializer.ExprToSql(expression);
        }

        table = qualifier ?? "";
        return StatementSerializer.ExprToSql(copy);
    }

    private static bool TryRemoveQualifier(Expr? expression, ref string? qualifier)
    {
        if (expression == null)
            return true;
        if (expression.SubSelect != null || expression.Over != null)
            return false;
        if (expression.Kind is ExprKind.Column or ExprKind.Rowid && !string.IsNullOrEmpty(expression.TableName))
        {
            if (qualifier != null && !SqlIdentifier.Equals(qualifier, expression.TableName))
                return false;
            qualifier = expression.TableName;
            expression.TableName = null;
        }

        if (expression.Args != null)
        {
            foreach (Expr argument in expression.Args)
            {
                if (!TryRemoveQualifier(argument, ref qualifier))
                    return false;
            }
        }

        return TryRemoveQualifier(expression.LeftExpr, ref qualifier) && TryRemoveQualifier(expression.Filter, ref qualifier);
    }

    internal static bool Same(Expr? left, Expr? right)
        => ReferenceEquals(left, right) ||
           Same(StatementSerializer.ExprToSql(left), StatementSerializer.ExprToSql(right));

    internal static bool Same(Expr? left, string? rightText)
        => Same(StatementSerializer.ExprToSql(left), rightText);

    internal static bool Same(string? leftText, string? rightText)
    {
        if (ReferenceEquals(leftText, rightText))
            return true;
        if (leftText is null || rightText is null || leftText.Length != rightText.Length)
            return false;

        bool insideLiteral = false;
        bool insideIdentifier = false;
        for (int i = 0; i < leftText.Length; i++)
        {
            char left = leftText[i];
            char right = rightText[i];
            if (left != right &&
                (insideLiteral || SqlIdentifier.FoldAscii(left) != SqlIdentifier.FoldAscii(right)))
                return false;

            if (left == LiteralQuote && !insideIdentifier)
                insideLiteral = !insideLiteral;
            else if (left == '"' && !insideLiteral)
                insideIdentifier = !insideIdentifier;
        }

        return true;
    }

    private sealed class TextComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) => Same(x, y);

        public int GetHashCode(string obj) => SqlIdentifier.GetHashCode(obj);
    }
}
