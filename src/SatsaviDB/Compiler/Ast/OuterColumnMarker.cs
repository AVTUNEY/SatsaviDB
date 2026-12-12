using System.Globalization;
using System.Text;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static class OuterColumnMarker
{
    internal const char Delimiter = '\u0001';
    private const int AffinityDigits = 2;

    internal static void Append(StringBuilder sql, Expr variable)
    {
        if (variable.OuterAffinity == Affinity.None && variable.OuterCollation == null)
            return;
        sql.Append(Delimiter)
            .Append(((int)variable.OuterAffinity).ToString("X2", CultureInfo.InvariantCulture))
            .Append(variable.OuterCollation)
            .Append(Delimiter);
    }

    internal static int SkipFrom(string sql, int position)
    {
        if (position >= sql.Length || sql[position] != Delimiter)
            return position;
        int end = sql.IndexOf(Delimiter, position + 1);
        return end > position + AffinityDigits ? end + 1 : position;
    }

    internal static void Apply(Expr variable, string token)
    {
        int start = token.IndexOf(Delimiter);
        if (start < 0)
            return;
        string content = token[(start + 1)..^1];
        variable.OuterAffinity = (Affinity)int.Parse(
            content.AsSpan(0, AffinityDigits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        variable.OuterCollation = content.Length > AffinityDigits ? content[AffinityDigits..] : null;
    }

    internal static string WithoutMarker(string token)
    {
        int start = token.IndexOf(Delimiter);
        return start < 0 ? token : token[..start];
    }
}
