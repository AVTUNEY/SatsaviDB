namespace SatsaviDB;

internal static class SqlTextScanner
{
    internal static int SkipTrivia(string sql, int i)
    {
        while (i < sql.Length)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c) || c == '﻿')
                i++;
            else if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
                i = SkipLineComment(sql, i + 2);
            else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                i = SkipBlockComment(sql, i + 2);
            else
                break;
        }
        return i;
    }

    internal static int SkipNonCode(string sql, int i)
    {
        char c = sql[i];
        return c switch
        {
            '-' when i + 1 < sql.Length && sql[i + 1] == '-' => SkipLineComment(sql, i + 2),
            '/' when i + 1 < sql.Length && sql[i + 1] == '*' => SkipBlockComment(sql, i + 2),
            '\'' or '"' or '`' => SkipQuoted(sql, i + 1, c),
            '[' => SkipBracketIdentifier(sql, i + 1),
            _ => i,
        };
    }

    internal static int FindStatementEnd(string sql, int i)
    {
        while (i < sql.Length)
        {
            int next = SkipNonCode(sql, i);
            if (next != i)
            {
                i = next;
                continue;
            }
            if (sql[i] == ';')
                return i;
            i++;
        }
        return sql.Length;
    }

    internal static ReadOnlySpan<char> ReadWord(string sql, int i)
    {
        int end = i;
        while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_'))
            end++;
        return sql.AsSpan(i, end - i);
    }

    private static int SkipLineComment(string sql, int i)
    {
        while (i < sql.Length && sql[i] != '\n')
            i++;
        return i;
    }

    private static int SkipBlockComment(string sql, int i)
    {
        while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
            i++;
        return Math.Min(i + 2, sql.Length);
    }

    private static int SkipQuoted(string sql, int i, char quote)
    {
        while (i < sql.Length)
        {
            if (sql[i] == quote)
            {
                if (i + 1 < sql.Length && sql[i + 1] == quote)
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            i++;
        }
        return i;
    }

    private static int SkipBracketIdentifier(string sql, int i)
    {
        while (i < sql.Length && sql[i] != ']')
            i++;
        return Math.Min(i + 1, sql.Length);
    }
}
