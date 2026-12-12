using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class ExpressionText
{
    private const char LiteralQuote = '\'';

    internal static IEqualityComparer<string> Comparer { get; } = new TextComparer();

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
