using System;
using System.Collections.Generic;

namespace SatsaviDB.Cli;

internal static class SqlStatementSplitter
{
    public static List<string> Split(string sql, out string remainder)
    {
        var statements = new List<string>();
        var state = new StatementState();
        int start = 0;
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c == '-' && Peek(sql, i + 1) == '-')
            {
                i = SkipLineComment(sql, i);
            }
            else if (c == '/' && Peek(sql, i + 1) == '*')
            {
                i = SkipBlockComment(sql, i);
            }
            else if (c is '\'' or '"' or '`')
            {
                i = SkipQuoted(sql, i, c);
                state.NoteToken(null);
            }
            else if (c == '[')
            {
                i = SkipQuoted(sql, i, ']');
                state.NoteToken(null);
            }
            else if (IsWordStart(c))
            {
                int end = i + 1;
                while (end < sql.Length && IsWordPart(sql[end])) end++;
                state.NoteToken(sql.Substring(i, end - i));
                i = end;
            }
            else if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == ';' && state.CanEndStatement)
            {
                if (state.HasTokens)
                    statements.Add(sql.Substring(start, i + 1 - start).Trim());
                start = i + 1;
                state = new StatementState();
                i++;
            }
            else if (c == ';')
            {
                state.NoteSemicolon();
                i++;
            }
            else
            {
                state.NoteToken(null);
                i++;
            }
        }

        remainder = state.HasTokens ? sql.Substring(start).Trim() : "";
        return statements;
    }

    public static bool IsComplete(string sql)
    {
        Split(sql, out string remainder);
        return remainder.Length == 0;
    }

    private static char Peek(string sql, int index) => index < sql.Length ? sql[index] : '\0';

    private static bool IsWordStart(char c) => char.IsLetter(c) || c == '_';

    private static bool IsWordPart(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

    private static int SkipLineComment(string sql, int index)
    {
        int newline = sql.IndexOf('\n', index);
        return newline < 0 ? sql.Length : newline + 1;
    }

    private static int SkipBlockComment(string sql, int index)
    {
        int close = sql.IndexOf("*/", index + 2, StringComparison.Ordinal);
        return close < 0 ? sql.Length : close + 2;
    }

    private static int SkipQuoted(string sql, int index, char close)
    {
        int i = index + 1;
        while (i < sql.Length)
        {
            if (sql[i] == close)
            {
                if (close != ']' && Peek(sql, i + 1) == close)
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            i++;
        }
        return sql.Length;
    }

    private struct StatementState
    {
        private int _leadingWords;
        private bool _afterCreate;
        private bool _afterTemp;
        private bool _isTrigger;
        private bool _lastWasEnd;
        private bool _lastWasSemicolon;

        public bool HasTokens { get; private set; }

        public readonly bool CanEndStatement => !_isTrigger || _lastWasEnd;

        public void NoteSemicolon()
        {
            NoteToken(null);
            _lastWasSemicolon = true;
        }

        public void NoteToken(string? word)
        {
            HasTokens = true;
            _lastWasEnd = _lastWasSemicolon && word != null && word.Equals("END", StringComparison.OrdinalIgnoreCase);
            _lastWasSemicolon = false;
            if (_leadingWords >= 3) return;
            if (word == null)
            {
                _leadingWords = 3;
                return;
            }

            _leadingWords++;
            if (_leadingWords == 1)
            {
                _afterCreate = word.Equals("CREATE", StringComparison.OrdinalIgnoreCase);
                return;
            }
            if (!_afterCreate) return;
            if (word.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase) && (_leadingWords == 2 || _afterTemp))
            {
                _isTrigger = true;
                return;
            }
            _afterTemp = _leadingWords == 2 &&
                (word.Equals("TEMP", StringComparison.OrdinalIgnoreCase) ||
                 word.Equals("TEMPORARY", StringComparison.OrdinalIgnoreCase));
        }
    }
}
