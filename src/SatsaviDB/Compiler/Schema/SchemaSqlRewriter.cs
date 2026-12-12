using System;
using System.Collections.Generic;
using System.Text;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal readonly record struct SqlToken(TokenType Type, string Value, int Start, int End);

internal static class SchemaSqlRewriter
{
    internal static string QuoteIdentifier(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    private static string ColumnText(string sql, SqlToken original, string newName)
    {
        char first = sql[original.Start];
        if (first is '"' or '[' or '`' || !IsPlainIdentifier(newName))
            return QuoteIdentifier(newName);
        return newName;
    }

    internal static string IdentifierText(string name)
        => IsPlainIdentifier(name) ? name : QuoteIdentifier(name);

    private static bool IsPlainIdentifier(string name)
    {
        if (name.Length == 0 || !(char.IsAsciiLetter(name[0]) || name[0] == '_'))
            return false;
        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
                return false;
        }

        var tokens = Tokenize(name);
        return tokens.Count == 1 && tokens[0].Type == TokenType.Id;
    }

    internal static List<SqlToken> Tokenize(string sql)
    {
        var tokens = new List<SqlToken>();
        var tokenizer = new Tokenizer(sql);
        while (true)
        {
            var token = tokenizer.Next();
            if (token.Type == TokenType.Eof)
                break;
            tokens.Add(new SqlToken(token.Type, token.Value ?? string.Empty, token.Pos, tokenizer.Position));
        }

        return tokens;
    }

    internal static string TrimStatementText(string sql)
    {
        var tokens = Tokenize(sql);
        int last = tokens.Count - 1;
        while (last >= 0 && tokens[last].Type == TokenType.Semi)
            last--;
        if (last < 0)
            return sql.Trim();
        return sql[tokens[0].Start..tokens[last].End];
    }

    internal static string CatalogStatementText(string sql)
    {
        var tokens = Tokenize(sql);
        int nameIndex = FindObjectNameIndex(tokens);
        if (nameIndex < 0)
            return TrimStatementText(sql);

        bool unique = false;
        bool isVirtual = false;
        TokenType kind = TokenType.Table;
        for (int i = 1; i < nameIndex; i++)
        {
            switch (tokens[i].Type)
            {
                case TokenType.Temp:
                case TokenType.Temporary:
                    break;
                case TokenType.Unique:
                    unique = true;
                    break;
                case TokenType.Virtual2:
                    isVirtual = true;
                    break;
                case TokenType.Table or TokenType.View or TokenType.Index or TokenType.Trigger:
                    kind = tokens[i].Type;
                    break;
            }
        }

        int last = tokens.Count - 1;
        while (last > nameIndex && tokens[last].Type == TokenType.Semi)
            last--;
        int end = kind == TokenType.Index && last + 1 < tokens.Count ? tokens[last + 1].Start : tokens[last].End;

        string keyword = kind switch
        {
            TokenType.View => "VIEW",
            TokenType.Index => "INDEX",
            TokenType.Trigger => "TRIGGER",
            _ => "TABLE",
        };
        return string.Concat(
            "CREATE ",
            unique ? "UNIQUE " : "",
            isVirtual ? "VIRTUAL " : "",
            keyword,
            " ",
            sql[tokens[nameIndex].Start..end]);
    }

    internal static bool IsNameToken(SqlToken token)
        => token.Type == TokenType.Id || Parser.IsKeywordUsedAsId(token.Type);

    internal static bool IsName(SqlToken token, string name)
        => IsNameToken(token) && SqlIdentifier.Equals(token.Value, name);

    internal static string RenameObjectName(string sql, string newName)
    {
        var tokens = Tokenize(sql);
        int nameIndex = FindObjectNameIndex(tokens);
        if (nameIndex < 0)
            return sql;
        return Replace(sql, new List<(int, int, string)> { (tokens[nameIndex].Start, tokens[nameIndex].End, QuoteIdentifier(newName)) });
    }

    internal static string RenameTableReferences(string sql, string oldName, string newName)
    {
        var tokens = Tokenize(sql);
        var edits = new List<(int, int, string)>();
        bool[] references = FindTableReferences(tokens, oldName);
        for (int i = 0; i < tokens.Count; i++)
        {
            if (references[i])
                edits.Add((tokens[i].Start, tokens[i].End, QuoteIdentifier(newName)));
        }

        return Replace(sql, edits);
    }

    internal static bool ReferencesTable(string sql, string tableName)
    {
        var tokens = Tokenize(sql);
        bool[] references = FindTableReferences(tokens, tableName);
        for (int i = 0; i < references.Length; i++)
        {
            if (references[i])
                return true;
        }

        return false;
    }

    internal static bool ContainsName(string sql, string name)
    {
        foreach (var token in Tokenize(sql))
        {
            if (IsName(token, name))
                return true;
        }

        return false;
    }

    internal static string RenameColumnInTableDefinition(string sql, string tableName, string oldColumn, string newColumn)
    {
        var tokens = Tokenize(sql);
        var edits = new List<(int, int, string)>();
        int open = FindColumnListOpen(tokens);
        if (open < 0)
            return sql;

        int depth = 0;
        bool itemStart = false;
        bool skippingType = false;
        int referenceDepth = -1;
        bool referenceIsSelf = false;
        for (int i = open; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Type == TokenType.LParen)
            {
                depth++;
                if (depth == 1)
                    itemStart = true;
                skippingType = false;
                continue;
            }

            if (token.Type == TokenType.RParen)
            {
                if (depth == referenceDepth)
                    referenceDepth = -1;
                depth--;
                if (depth == 0)
                    break;
                continue;
            }

            if (token.Type == TokenType.Comma && depth == 1)
            {
                itemStart = true;
                skippingType = false;
                continue;
            }

            if (itemStart)
            {
                itemStart = false;
                if (!IsTableConstraintStart(token.Type))
                {
                    if (IsName(token, oldColumn))
                        edits.Add((token.Start, token.End, ColumnText(sql, token, newColumn)));
                    skippingType = true;
                    continue;
                }
            }

            if (skippingType)
            {
                if (token.Type == TokenType.Id)
                    continue;
                skippingType = false;
            }

            if (token.Type == TokenType.References && i + 1 < tokens.Count)
            {
                referenceIsSelf = IsName(tokens[i + 1], tableName);
                if (i + 2 < tokens.Count && tokens[i + 2].Type == TokenType.LParen)
                    referenceDepth = depth + 1;
                i++;
                continue;
            }

            if (!IsName(token, oldColumn))
                continue;
            if (referenceDepth >= 0 && depth >= referenceDepth)
            {
                if (referenceIsSelf)
                    edits.Add((token.Start, token.End, ColumnText(sql, token, newColumn)));
                continue;
            }

            if (IsColumnReference(tokens, i, tableName))
                edits.Add((token.Start, token.End, ColumnText(sql, token, newColumn)));
        }

        return Replace(sql, edits);
    }

    internal static string RenameColumnInIndex(string sql, string oldColumn, string newColumn)
    {
        var tokens = Tokenize(sql);
        var edits = new List<(int, int, string)>();
        int on = FindHeaderOn(tokens);
        if (on < 0)
            return sql;
        for (int i = on + 2; i < tokens.Count; i++)
        {
            if (IsName(tokens[i], oldColumn) && IsColumnReference(tokens, i, null))
                edits.Add((tokens[i].Start, tokens[i].End, ColumnText(sql, tokens[i], newColumn)));
        }

        return Replace(sql, edits);
    }

    internal static string RenameReferencedColumn(string sql, string parentTable, string oldColumn, string newColumn)
    {
        var tokens = Tokenize(sql);
        var edits = new List<(int, int, string)>();
        for (int i = 0; i + 2 < tokens.Count; i++)
        {
            if (tokens[i].Type != TokenType.References || !IsName(tokens[i + 1], parentTable) ||
                tokens[i + 2].Type != TokenType.LParen)
                continue;
            for (int j = i + 3; j < tokens.Count && tokens[j].Type != TokenType.RParen; j++)
            {
                if (IsName(tokens[j], oldColumn))
                    edits.Add((tokens[j].Start, tokens[j].End, ColumnText(sql, tokens[j], newColumn)));
            }
        }

        return Replace(sql, edits);
    }

    internal static string RenameColumnUses(
        string sql, string tableName, string oldColumn, string newColumn, bool triggerOnTable, HashSet<int> positions)
    {
        var tokens = Tokenize(sql);
        AddWriteTargets(tokens, tableName, triggerOnTable, positions);
        var edits = new List<(int, int, string)>();
        foreach (SqlToken token in tokens)
        {
            if (positions.Contains(token.Start) && IsName(token, oldColumn))
                edits.Add((token.Start, token.End, ColumnText(sql, token, newColumn)));
        }

        return Replace(sql, edits);
    }

    private static void AddWriteTargets(
        List<SqlToken> tokens, string tableName, bool triggerOnTable, HashSet<int> positions)
    {
        int headerOn = IsTrigger(tokens) ? FindHeaderOn(tokens) : -1;
        for (int i = 0; triggerOnTable && i < headerOn; i++)
        {
            if (i > 0 && tokens[i - 1].Type is TokenType.Of or TokenType.Comma)
                positions.Add(tokens[i].Start);
        }

        bool[] tables = FindTableReferences(tokens, tableName);
        for (int i = headerOn + 1; i < tokens.Count; i++)
        {
            if (!tables[i] || !IsWrittenTable(tokens, i))
                continue;
            int next = i + 1;
            if (next < tokens.Count && tokens[next].Type == TokenType.As)
                next += 2;
            if (next < tokens.Count && tokens[next].Type == TokenType.LParen)
                AddListedNames(tokens, next, positions);
            AddAssignedNames(tokens, next, positions);
        }
    }

    private static bool IsWrittenTable(List<SqlToken> tokens, int index)
    {
        int before = index - 1;
        if (before >= 1 && tokens[before].Type == TokenType.Dot)
            before -= 2;
        return before >= 0 && (tokens[before].Type is TokenType.Into or TokenType.Update ||
                               before >= 2 && tokens[before - 1].Type == TokenType.Or &&
                               tokens[before - 2].Type == TokenType.Update);
    }

    private static void AddListedNames(List<SqlToken> tokens, int open, HashSet<int> positions)
    {
        for (int i = open + 1; i < tokens.Count && tokens[i].Type != TokenType.RParen; i++)
            positions.Add(tokens[i].Start);
    }

    private static void AddAssignedNames(List<SqlToken> tokens, int start, HashSet<int> positions)
    {
        int depth = 0;
        bool assigning = false;
        for (int i = start; i < tokens.Count && tokens[i].Type != TokenType.Semi; i++)
        {
            TokenType type = tokens[i].Type;
            if (type == TokenType.LParen)
                depth++;
            else if (type == TokenType.RParen)
                depth--;
            if (depth != 0 && type != TokenType.LParen)
                continue;
            if (type is TokenType.From or TokenType.Where or TokenType.Returning or TokenType.Order or TokenType.Limit)
                assigning = false;
            else if (type == TokenType.Set)
                assigning = true;
            if (type == TokenType.LParen && (tokens[i - 1].Type == TokenType.Conflict || IsName(tokens[i - 1], "conflict")))
                AddListedNames(tokens, i, positions);
            if (!assigning || !(type == TokenType.Set || type == TokenType.Comma) || i + 1 >= tokens.Count)
                continue;
            if (tokens[i + 1].Type == TokenType.LParen)
                AddListedNames(tokens, i + 1, positions);
            else
                positions.Add(tokens[i + 1].Start);
        }
    }

    internal static string AppendDefinition(string createSql, string definition)
    {
        var tokens = Tokenize(createSql);
        int close = FindColumnListClose(tokens);
        if (close < 0)
            throw new SatsaviException("malformed table definition", ResultCode.Corrupt);
        int insertAt = tokens[close].Start;
        return createSql[..insertAt].TrimEnd() + ", " + definition + createSql[insertAt..];
    }

    internal static string RemoveColumnDefinition(string createSql, string column)
    {
        var tokens = Tokenize(createSql);
        var items = FindDefinitionItems(tokens);
        for (int i = 0; i < items.Count; i++)
        {
            var (first, last) = items[i];
            if (IsTableConstraintStart(tokens[first].Type) || !IsName(tokens[first], column))
                continue;
            return RemoveItem(createSql, tokens, items, i);
        }

        return createSql;
    }

    internal static string RemoveCheckConstraint(string createSql, string constraintName)
    {
        var tokens = Tokenize(createSql);
        var items = FindDefinitionItems(tokens);
        for (int i = 0; i < items.Count; i++)
        {
            var (first, last) = items[i];
            if (tokens[first].Type == TokenType.Constraint && first + 2 <= last &&
                IsName(tokens[first + 1], constraintName) && tokens[first + 2].Type == TokenType.Check)
                return RemoveItem(createSql, tokens, items, i);

            for (int j = first; j + 2 <= last; j++)
            {
                if (tokens[j].Type != TokenType.Constraint || !IsName(tokens[j + 1], constraintName) ||
                    tokens[j + 2].Type != TokenType.Check)
                    continue;
                int end = FindMatchingParen(tokens, j + 3);
                if (end < 0)
                    break;
                return createSql[..tokens[j].Start].TrimEnd() + createSql[tokens[end].End..];
            }
        }

        return createSql;
    }

    internal static string AppendToColumnDefinition(string createSql, string column, string text)
    {
        var tokens = Tokenize(createSql);
        foreach (var (first, last) in FindDefinitionItems(tokens))
        {
            if (IsTableConstraintStart(tokens[first].Type) || !IsName(tokens[first], column))
                continue;
            int insertAt = tokens[last].End;
            return createSql[..insertAt] + " " + text + createSql[insertAt..];
        }

        return createSql;
    }

    internal static string RemoveNotNull(string createSql, string column)
    {
        var tokens = Tokenize(createSql);
        foreach (var (first, last) in FindDefinitionItems(tokens))
        {
            if (IsTableConstraintStart(tokens[first].Type) || !IsName(tokens[first], column))
                continue;
            var edits = new List<(int, int, string)>();
            for (int i = first + 1; i < last; i++)
            {
                if (tokens[i].Type != TokenType.Not || tokens[i + 1].Type != TokenType.Null)
                    continue;
                int start = i;
                if (start >= first + 2 && tokens[start - 2].Type == TokenType.Constraint)
                    start -= 2;
                int end = i + 1;
                if (end + 2 <= last && tokens[end + 1].Type == TokenType.On &&
                    (tokens[end + 2].Type == TokenType.Conflict || IsName(tokens[end + 2], "conflict")) &&
                    end + 3 <= last)
                    end += 3;
                edits.Add((tokens[start].Start, tokens[end].End, string.Empty));
                i = end;
            }

            return Replace(createSql, edits);
        }

        return createSql;
    }

    internal static string? TextAfter(string sql, Func<List<SqlToken>, int> findStart)
    {
        var tokens = Tokenize(sql);
        int start = findStart(tokens);
        if (start < 0 || start >= tokens.Count)
            return null;
        int last = tokens.Count - 1;
        while (last >= start && tokens[last].Type == TokenType.Semi)
            last--;
        return last < start ? null : sql[tokens[start].Start..tokens[last].End];
    }

    internal static string? SelectTextOfCreate(string sql)
        => TextAfter(sql, static tokens =>
        {
            int depth = 0;
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Type == TokenType.LParen) depth++;
                else if (tokens[i].Type == TokenType.RParen) depth--;
                else if (tokens[i].Type == TokenType.As && depth == 0) return i + 1;
            }

            return -1;
        });

    private static bool IsTrigger(List<SqlToken> tokens)
    {
        for (int i = 0; i < tokens.Count && i < 4; i++)
        {
            if (tokens[i].Type == TokenType.Trigger)
                return true;
        }

        return false;
    }

    private static bool IsColumnReference(List<SqlToken> tokens, int index, string? tableName)
    {
        if (index + 1 < tokens.Count && (tokens[index + 1].Type == TokenType.LParen || tokens[index + 1].Type == TokenType.Dot))
            return false;
        if (index == 0)
            return true;
        var previous = tokens[index - 1];
        if (previous.Type == TokenType.Dot)
            return index >= 2 && tableName != null && IsName(tokens[index - 2], tableName);
        return previous.Type is not (TokenType.Collate or TokenType.Constraint or TokenType.References or
            TokenType.As or TokenType.Table or TokenType.View or TokenType.Index or TokenType.Trigger or
            TokenType.From or TokenType.Join or TokenType.Into or TokenType.Update);
    }

    private static bool[] FindTableReferences(List<SqlToken> tokens, string tableName)
    {
        var result = new bool[tokens.Count];
        for (int i = 0; i < tokens.Count; i++)
        {
            if (IsName(tokens[i], tableName) && IsTableReferencePosition(tokens, i))
                result[i] = true;
        }

        int headerOn = FindHeaderOn(tokens);
        if (headerOn >= 0 && headerOn + 1 < tokens.Count && IsName(tokens[headerOn + 1], tableName))
            result[headerOn + 1] = true;
        return result;
    }

    private static bool IsTableReferencePosition(List<SqlToken> tokens, int index)
    {
        if (index > 0 && tokens[index - 1].Type == TokenType.Dot)
            return index >= 2 && IsName(tokens[index - 2], "main") &&
                   (index < 3 || tokens[index - 3].Type != TokenType.Dot);
        if (index + 1 < tokens.Count && tokens[index + 1].Type == TokenType.Dot)
            return true;
        if (index == 0)
            return false;
        var previous = tokens[index - 1].Type;
        if (previous is TokenType.From or TokenType.Join or TokenType.Into or TokenType.Update or TokenType.References)
            return true;
        if (previous is TokenType.Replace or TokenType.Ignore or TokenType.Abort or TokenType.Fail or TokenType.Rollback)
            return index >= 3 && tokens[index - 2].Type == TokenType.Or && tokens[index - 3].Type == TokenType.Update;
        if (previous == TokenType.Comma)
            return IsInFromList(tokens, index - 1);
        return false;
    }

    private static bool IsInFromList(List<SqlToken> tokens, int commaIndex)
    {
        int depth = 0;
        for (int i = commaIndex - 1; i >= 0; i--)
        {
            var type = tokens[i].Type;
            if (type == TokenType.RParen)
            {
                depth++;
                continue;
            }

            if (type == TokenType.LParen)
            {
                if (depth == 0)
                    return false;
                depth--;
                continue;
            }

            if (depth > 0)
                continue;
            if (type is TokenType.From or TokenType.Join)
                return true;
            if (type is TokenType.Select or TokenType.Where or TokenType.Group or TokenType.Order or
                TokenType.Having or TokenType.Limit or TokenType.On or TokenType.Using or TokenType.Set or
                TokenType.Values or TokenType.Semi or TokenType.Begin or TokenType.Returning or TokenType.Window)
                return false;
        }

        return false;
    }

    private static int FindObjectNameIndex(List<SqlToken> tokens)
    {
        int i = 0;
        if (i < tokens.Count && tokens[i].Type == TokenType.Create)
            i++;
        while (i < tokens.Count && tokens[i].Type is TokenType.Temp or TokenType.Temporary or TokenType.Unique or TokenType.Virtual2)
            i++;
        if (i >= tokens.Count || tokens[i].Type is not (TokenType.Table or TokenType.View or TokenType.Index or TokenType.Trigger))
            return -1;
        i++;
        if (i + 2 < tokens.Count && tokens[i].Type == TokenType.If)
            i += 3;
        if (i >= tokens.Count)
            return -1;
        if (i + 2 < tokens.Count && tokens[i + 1].Type == TokenType.Dot)
            i += 2;
        return i;
    }

    private static int FindHeaderOn(List<SqlToken> tokens)
    {
        bool isIndexOrTrigger = false;
        for (int i = 0; i < tokens.Count; i++)
        {
            var type = tokens[i].Type;
            if (i < 4 && type is TokenType.Index or TokenType.Trigger)
                isIndexOrTrigger = true;
            if (!isIndexOrTrigger)
                continue;
            if (type == TokenType.On)
                return i + 1 < tokens.Count ? i : -1;
            if (type is TokenType.Begin or TokenType.LParen)
                return -1;
        }

        return -1;
    }

    private static int FindColumnListOpen(List<SqlToken> tokens)
    {
        int nameIndex = FindObjectNameIndex(tokens);
        if (nameIndex < 0 || nameIndex + 1 >= tokens.Count || tokens[nameIndex + 1].Type != TokenType.LParen)
            return -1;
        return nameIndex + 1;
    }

    private static int FindColumnListClose(List<SqlToken> tokens)
    {
        int open = FindColumnListOpen(tokens);
        return open < 0 ? -1 : FindMatchingParen(tokens, open);
    }

    private static int FindMatchingParen(List<SqlToken> tokens, int open)
    {
        if (open >= tokens.Count || tokens[open].Type != TokenType.LParen)
            return -1;
        int depth = 0;
        for (int i = open; i < tokens.Count; i++)
        {
            if (tokens[i].Type == TokenType.LParen)
                depth++;
            else if (tokens[i].Type == TokenType.RParen && --depth == 0)
                return i;
        }

        return -1;
    }

    private static List<(int First, int Last)> FindDefinitionItems(List<SqlToken> tokens)
    {
        var items = new List<(int, int)>();
        int open = FindColumnListOpen(tokens);
        int close = open < 0 ? -1 : FindMatchingParen(tokens, open);
        if (close < 0)
            return items;
        int depth = 0;
        int start = open + 1;
        for (int i = open + 1; i < close; i++)
        {
            if (tokens[i].Type == TokenType.LParen)
                depth++;
            else if (tokens[i].Type == TokenType.RParen)
                depth--;
            else if (tokens[i].Type == TokenType.Comma && depth == 0)
            {
                if (i > start)
                    items.Add((start, i - 1));
                start = i + 1;
            }
        }

        if (close > start)
            items.Add((start, close - 1));
        return items;
    }

    private static string RemoveItem(string sql, List<SqlToken> tokens, List<(int First, int Last)> items, int itemIndex)
    {
        var (first, last) = items[itemIndex];
        if (itemIndex > 0)
        {
            int previousEnd = tokens[items[itemIndex - 1].Last].End;
            return sql[..previousEnd] + sql[tokens[last].End..];
        }

        if (items.Count > 1)
            return sql[..tokens[first].Start] + sql[tokens[items[1].First].Start..];
        return sql[..tokens[first].Start] + sql[tokens[last].End..];
    }

    private static bool IsTableConstraintStart(TokenType type)
        => type is TokenType.Constraint or TokenType.Primary or TokenType.Unique or TokenType.Check or TokenType.Foreign;

    private static string Replace(string sql, List<(int Start, int End, string Text)> edits)
    {
        if (edits.Count == 0)
            return sql;
        edits.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var builder = new StringBuilder(sql.Length + 16);
        int position = 0;
        foreach (var (start, end, text) in edits)
        {
            if (start < position)
                continue;
            builder.Append(sql, position, start - position).Append(text);
            position = end;
        }

        builder.Append(sql, position, sql.Length - position);
        return builder.ToString();
    }
}
