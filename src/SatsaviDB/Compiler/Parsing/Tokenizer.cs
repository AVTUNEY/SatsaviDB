using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed class SatsaviParseException : Exception
{
    public int Position { get; }
    public ResultCode ResultCode { get; }
    public SatsaviParseException(string message, int position = 0,
        ResultCode resultCode = ResultCode.Error)
        : base(message)
    {
        Position = position;
        ResultCode = resultCode;
    }
}

internal sealed class Tokenizer
{
    private readonly string _sql;
    private int _pos;
    private Token? _peeked;
    private Token? _peeked2;
    private readonly StringInterningPool? _pool;

    public Tokenizer(string sql, StringInterningPool? pool = null)
    {
        _sql = sql ?? "";
        _pos = 0;
        _pool = pool;
    }

    internal int Position => _pos;

    public Token Peek()
    {
        _peeked ??= ReadNext();
        return _peeked.Value;
    }

    public Token? LookAhead(int offset)
    {
        if (offset == 0) return Peek();
        if (offset == 1)
        {
            _peeked ??= ReadNext();
            _peeked2 ??= ReadNext();
            return _peeked2;
        }
        return null;
    }

    public Token Next()
    {
        if (_peeked.HasValue)
        {
            var t = _peeked.Value;
            _peeked = _peeked2;
            _peeked2 = null;
            return t;
        }
        return ReadNext();
    }

    public bool Check(TokenType t) => Peek().Type == t;

    public Token Expect(TokenType t)
    {
        var tok = Next();
        if (tok.Type != t)
            throw new SatsaviParseException(
                $"Expected {t} but got {tok.Type} ('{tok.Value}')", tok.Pos);
        return tok;
    }

    public bool TryConsume(TokenType t)
    {
        if (Peek().Type == t) { Next(); return true; }
        return false;
    }

    private Token ReadNext()
    {
        SkipWhitespaceAndComments();
        int start = _pos;

        if (_pos >= _sql.Length)
            return new Token(TokenType.Eof, "", _pos);

        char c = _sql[_pos];

        if (c == '\'')
            return ReadStringLiteral(start);

        if ((c == 'x' || c == 'X') && _pos + 1 < _sql.Length && _sql[_pos + 1] == '\'')
        {
            _pos++;
            var blob = ReadStringLiteral(start);
            if (blob.Value.Length % 2 != 0 || !blob.Value.All(char.IsAsciiHexDigit))
                throw Unrecognized(start);
            return new Token(TokenType.Blob, blob.Value, start);
        }

        if (char.IsDigit(c))
            return ReadNumber(start);

        if (c == '.' && _pos + 1 < _sql.Length && char.IsDigit(_sql[_pos + 1]))
            return ReadNumber(start);

        if (IsIdStart(c))
            return ReadIdentifierOrKeyword(start);

        if (c == '"') return ReadQuotedId('"', '"', start);
        if (c == '`') return ReadQuotedId('`', '`', start);
        if (c == '[') return ReadQuotedId('[', ']', start);

        if (c == '?')
        {
            _pos++;
            while (_pos < _sql.Length && char.IsDigit(_sql[_pos])) _pos++;
            _pos = OuterColumnMarker.SkipFrom(_sql, _pos);
            return new Token(TokenType.Variable, _sql[start.._pos], start);
        }
        if (c == ':' || c == '@' || c == '$' || c == '#')
        {
            _pos++;
            int nameStart = _pos;
            while (_pos < _sql.Length && (char.IsLetterOrDigit(_sql[_pos]) || _sql[_pos] == '_' || _sql[_pos] == ':'))
                _pos++;
            if (_pos == nameStart)
                throw Unrecognized(start);
            return new Token(TokenType.Variable, _sql[start.._pos], start);
        }

        return ReadOperator(start);
    }

    private Token ReadStringLiteral(int start)
    {
        char q = _sql[_pos++];
        int contentStart = _pos;


        while (_pos < _sql.Length)
        {
            char c = _sql[_pos];
            if (c == q)
            {
                if (_pos + 1 < _sql.Length && _sql[_pos + 1] == q)
                    break;
                string val = _sql[contentStart.._pos];
                _pos++;
                return new Token(TokenType.String, val, start);
            }
            _pos++;
        }


        _pos = contentStart;
        var sb = new StringBuilder(_pos - contentStart + 16);
        while (_pos < _sql.Length)
        {
            char c = _sql[_pos++];
            if (c == q)
            {
                if (_pos >= _sql.Length || _sql[_pos] != q)
                    return new Token(TokenType.String, sb.ToString(), start);
                sb.Append(q);
                _pos++;
            }
            else sb.Append(c);
        }
        throw Unrecognized(start);
    }

    private Token ReadNumber(int start)
    {
        bool isFloat = false;

        if (_pos < _sql.Length && _sql[_pos] == '.')
        {
            isFloat = true;
            _pos++;
            while (_pos < _sql.Length && (char.IsDigit(_sql[_pos]) || _sql[_pos] == '_')) _pos++;
            if (_pos < _sql.Length && (_sql[_pos] == 'e' || _sql[_pos] == 'E'))
            {
                _pos++;
                if (_pos < _sql.Length && (_sql[_pos] == '+' || _sql[_pos] == '-')) _pos++;
                while (_pos < _sql.Length && (char.IsDigit(_sql[_pos]) || _sql[_pos] == '_')) _pos++;
            }
            return new Token(TokenType.Float, _sql[start.._pos], start);
        }

        if (_sql[_pos] == '0' && _pos + 1 < _sql.Length && (_sql[_pos + 1] == 'x' || _sql[_pos + 1] == 'X'))
        {
            _pos += 2;
            int hexStart = _pos;
            while (_pos < _sql.Length && (IsHexDigit(_sql[_pos]) || _sql[_pos] == '_')) _pos++;
            bool hasHexDigits = _pos > hexStart;
            while (_pos < _sql.Length && (char.IsLetterOrDigit(_sql[_pos]) || _sql[_pos] == '_'))
            {
                hasHexDigits = false;
                _pos++;
            }
            if (!hasHexDigits)
                throw Unrecognized(start);
            return new Token(TokenType.Integer, _sql[start.._pos], start);
        }

        while (_pos < _sql.Length && (char.IsDigit(_sql[_pos]) || _sql[_pos] == '_')) _pos++;
        if (_pos < _sql.Length && _sql[_pos] == '.')
        {

            if (_pos + 1 < _sql.Length && (char.IsDigit(_sql[_pos + 1]) || _sql[_pos + 1] == '_'))
            {
                isFloat = true;
                _pos++;
                while (_pos < _sql.Length && (char.IsDigit(_sql[_pos]) || _sql[_pos] == '_')) _pos++;
            }
        }
        if (_pos < _sql.Length && (_sql[_pos] == 'e' || _sql[_pos] == 'E'))
        {
            int eSave = _pos;
            _pos++;
            if (_pos < _sql.Length && (_sql[_pos] == '+' || _sql[_pos] == '-')) _pos++;
            if (_pos < _sql.Length && char.IsDigit(_sql[_pos]))
            {
                isFloat = true;
                while (_pos < _sql.Length && (char.IsDigit(_sql[_pos]) || _sql[_pos] == '_')) _pos++;
            }
            else
            {
                _pos = eSave;
            }
        }

        if (_pos < _sql.Length && (char.IsLetter(_sql[_pos]) || _sql[_pos] == '_'))
        {
            while (_pos < _sql.Length && (char.IsLetterOrDigit(_sql[_pos]) || _sql[_pos] == '_')) _pos++;
            throw Unrecognized(start);
        }
        string text = _sql[start.._pos];
        return new Token(isFloat ? TokenType.Float : TokenType.Integer, text, start);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    private Token ReadIdentifierOrKeyword(int start)
    {
        while (_pos < _sql.Length && IsIdContinue(_sql[_pos]))
            _pos++;
        string text = _sql[start.._pos];


        if (_pool != null)
        {
            text = _pool.Intern(text);
        }

        var tt = MapKeyword(text);
        return new Token(tt, text, start);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIdStart(char c) =>
        char.IsLetter(c) || c == '_' || c > '\x7F';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIdContinue(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c > '\x7F';

    public bool IsDoubleQuoted(in Token token)
        => token.Type == TokenType.Id && (uint)token.Pos < (uint)_sql.Length && _sql[token.Pos] == '"';

    private Token ReadQuotedId(char open, char close, int start)
    {
        _pos++;
        var sb = new StringBuilder();
        while (_pos < _sql.Length)
        {
            char c = _sql[_pos++];
            if (c == close)
            {
                if (close == ']' || _pos >= _sql.Length || _sql[_pos] != close)
                    return new Token(TokenType.Id, sb.ToString(), start);
                sb.Append(c);
                _pos++;
            }
            else sb.Append(c);
        }
        throw Unrecognized(start);
    }

    private SatsaviParseException Unrecognized(int start)
        => new($"unrecognized token: \"{_sql[start.._pos]}\"", start);

    private Token ReadOperator(int start)
    {
        char c = _sql[_pos++];
        char next = _pos < _sql.Length ? _sql[_pos] : '\0';

        switch (c)
        {
            case '*': return new Token(TokenType.Star, "*", start);
            case '+': return new Token(TokenType.Plus, "+", start);
            case '-':
                if (next == '>')
                {
                    _pos++;
                    if (_pos < _sql.Length && _sql[_pos] == '>')
                    { _pos++; return new Token(TokenType.ArrowArrow, "->>", start); }
                    return new Token(TokenType.Arrow, "->", start);
                }
                return new Token(TokenType.Minus, "-", start);
            case '/': return new Token(TokenType.Slash, "/", start);
            case '%': return new Token(TokenType.Percent, "%", start);
            case '&': return new Token(TokenType.Ampersand, "&", start);
            case '~': return new Token(TokenType.Tilde, "~", start);
            case '(': return new Token(TokenType.LParen, "(", start);
            case ')': return new Token(TokenType.RParen, ")", start);
            case ',': return new Token(TokenType.Comma, ",", start);
            case '.': return new Token(TokenType.Dot, ".", start);
            case ';': return new Token(TokenType.Semi, ";", start);
            case ':': return new Token(TokenType.Colon, ":", start);

            case '|':
                if (next == '|') { _pos++; return new Token(TokenType.PipePipe, "||", start); }
                return new Token(TokenType.Pipe, "|", start);

            case '=':
                if (next == '=') { _pos++; return new Token(TokenType.EqEq, "==", start); }
                return new Token(TokenType.Eq, "=", start);

            case '!':
                if (next == '=') { _pos++; return new Token(TokenType.Ne, "!=", start); }
                throw Unrecognized(start);

            case '<':
                if (next == '<') { _pos++; return new Token(TokenType.LShift, "<<", start); }
                if (next == '>') { _pos++; return new Token(TokenType.LtGt, "<>", start); }
                if (next == '=') { _pos++; return new Token(TokenType.Le, "<=", start); }
                return new Token(TokenType.Lt, "<", start);

            case '>':
                if (next == '>') { _pos++; return new Token(TokenType.RShift, ">>", start); }
                if (next == '=') { _pos++; return new Token(TokenType.Ge, ">=", start); }
                return new Token(TokenType.Gt, ">", start);

            default:
                throw Unrecognized(start);
        }
    }

    private void SkipWhitespaceAndComments()
    {

        if (_pos == 0 && _pos + 2 < _sql.Length &&
            _sql[0] == '\xEF' && _sql[1] == '\xBB' && _sql[2] == '\xBF')
            _pos += 3;

        while (_pos < _sql.Length)
        {
            char c = _sql[_pos];
            if (char.IsWhiteSpace(c)) { _pos++; continue; }

            if (c == '-' && _pos + 1 < _sql.Length && _sql[_pos + 1] == '-')
            {
                while (_pos < _sql.Length && _sql[_pos] != '\n') _pos++;
                continue;
            }

            if (c == '/' && _pos + 1 < _sql.Length && _sql[_pos + 1] == '*')
            {
                _pos += 2;
                while (_pos + 1 < _sql.Length && !(_sql[_pos] == '*' && _sql[_pos + 1] == '/'))
                    _pos++;
                if (_pos + 1 < _sql.Length) _pos += 2;
                continue;
            }

            break;
        }
    }

    private static readonly Dictionary<string, TokenType> Keywords =
        new(SqlIdentifier.Comparer)
        {
            ["select"] = TokenType.Select,
            ["from"] = TokenType.From,
            ["where"] = TokenType.Where,
            ["order"] = TokenType.Order,
            ["by"] = TokenType.By,
            ["group"] = TokenType.Group,
            ["having"] = TokenType.Having,
            ["limit"] = TokenType.Limit,
            ["offset"] = TokenType.Offset,
            ["distinct"] = TokenType.Distinct,
            ["all"] = TokenType.All,
            ["as"] = TokenType.As,
            ["on"] = TokenType.On,
            ["using"] = TokenType.Using,
            ["join"] = TokenType.Join,
            ["left"] = TokenType.Left,
            ["right"] = TokenType.Right,
            ["inner"] = TokenType.Inner,
            ["cross"] = TokenType.Cross,
            ["natural"] = TokenType.Natural,
            ["outer"] = TokenType.Outer,
            ["insert"] = TokenType.Insert,
            ["into"] = TokenType.Into,
            ["values"] = TokenType.Values,
            ["default"] = TokenType.Default,
            ["update"] = TokenType.Update,
            ["set"] = TokenType.Set,
            ["delete"] = TokenType.Delete,
            ["create"] = TokenType.Create,
            ["table"] = TokenType.Table,
            ["temp"] = TokenType.Temp,
            ["temporary"] = TokenType.Temporary,
            ["view"] = TokenType.View,
            ["index"] = TokenType.Index,
            ["unique"] = TokenType.Unique,
            ["if"] = TokenType.If,
            ["not"] = TokenType.Not,
            ["exists"] = TokenType.Exists,
            ["drop"] = TokenType.Drop,
            ["begin"] = TokenType.Begin,
            ["commit"] = TokenType.Commit,
            ["rollback"] = TokenType.Rollback,
            ["transaction"] = TokenType.Transaction,
            ["deferred"] = TokenType.Deferred,
            ["immediate"] = TokenType.Immediate,
            ["exclusive"] = TokenType.Exclusive,
            ["savepoint"] = TokenType.Savepoint,
            ["release"] = TokenType.Release,
            ["pragma"] = TokenType.Pragma,
            ["attach"] = TokenType.Attach,
            ["detach"] = TokenType.Detach,
            ["primary"] = TokenType.Primary,
            ["key"] = TokenType.Key,
            ["foreign"] = TokenType.Foreign,
            ["references"] = TokenType.References,
            ["check"] = TokenType.Check,
            ["constraint"] = TokenType.Constraint,
            ["autoincrement"] = TokenType.Autoincrement,
            ["collate"] = TokenType.Collate,
            ["asc"] = TokenType.Asc,
            ["desc"] = TokenType.Desc,
            ["nulls"] = TokenType.Nulls,
            ["first"] = TokenType.First,
            ["last"] = TokenType.Last2,
            ["case"] = TokenType.Case,
            ["when"] = TokenType.When,
            ["then"] = TokenType.Then,
            ["else"] = TokenType.Else,
            ["end"] = TokenType.End,
            ["in"] = TokenType.In,
            ["like"] = TokenType.Like,
            ["glob"] = TokenType.Glob,
            ["regexp"] = TokenType.Regexp,
            ["between"] = TokenType.Between,
            ["is"] = TokenType.Is,
            ["isnull"] = TokenType.Isnull,
            ["notnull"] = TokenType.Notnull,
            ["and"] = TokenType.And,
            ["or"] = TokenType.Or,
            ["cast"] = TokenType.Cast,
            ["raise"] = TokenType.Raise,
            ["abort"] = TokenType.Abort,
            ["fail"] = TokenType.Fail,
            ["ignore"] = TokenType.Ignore,
            ["replace"] = TokenType.Replace,
            ["explain"] = TokenType.Explain,
            ["analyze"] = TokenType.Analyze,
            ["reindex"] = TokenType.Reindex,
            ["vacuum"] = TokenType.Vacuum,
            ["with"] = TokenType.With,
            ["recursive"] = TokenType.Recursive,
            ["alter"] = TokenType.Alter,
            ["null"] = TokenType.Null,
            ["true"] = TokenType.True2,
            ["false"] = TokenType.False2,
            ["returning"] = TokenType.Returning,
            ["do"] = TokenType.Do,
            ["filter"] = TokenType.Filter,
            ["full"] = TokenType.Full,
            ["over"] = TokenType.Over,
            ["partition"] = TokenType.Partition,
            ["window"] = TokenType.Window,
            ["rows"] = TokenType.Rows,
            ["range"] = TokenType.Range,
            ["groups"] = TokenType.Groups,
            ["unbounded"] = TokenType.Unbounded,
            ["preceding"] = TokenType.Preceding,
            ["following"] = TokenType.Following,
            ["current"] = TokenType.Current,
            ["exclude"] = TokenType.Exclude,
            ["generated"] = TokenType.Generated,
            ["always"] = TokenType.Always,
            ["stored"] = TokenType.Stored,
            ["virtual"] = TokenType.Virtual2,
            ["trigger"] = TokenType.Trigger,
            ["before"] = TokenType.Before,
            ["after"] = TokenType.After,
            ["instead"] = TokenType.Instead,
            ["of"] = TokenType.Of,
            ["for"] = TokenType.For,
            ["each"] = TokenType.Each,
            ["row"] = TokenType.Row2,
            ["union"] = TokenType.Union,
            ["intersect"] = TokenType.Intersect,
            ["except"] = TokenType.Except,
            ["action"] = TokenType.Action,
            ["cascade"] = TokenType.Cascade,
            ["restrict"] = TokenType.Restrict,
            ["initially"] = TokenType.Initially,
            ["deferrable"] = TokenType.Deferrable,
            ["no"] = TokenType.No,
            ["nothing"] = TokenType.Nothing,
            ["conflict"] = TokenType.Conflict,
            ["add"] = TokenType.Add,
            ["column"] = TokenType.Column,
            ["rename"] = TokenType.Rename,
            ["to"] = TokenType.To,
            ["database"] = TokenType.Database,
            ["escape"] = TokenType.Escape,
            ["indexed"] = TokenType.Indexed,
            ["match"] = TokenType.Match,
            ["without"] = TokenType.Without,
            ["materialized"] = TokenType.Materialized,
            ["others"] = TokenType.Others,
            ["ties"] = TokenType.Ties,
            ["within"] = TokenType.Within,
            ["plan"] = TokenType.Plan,
            ["query"] = TokenType.Query,
            ["strict"] = TokenType.Strict,
            ["current_date"] = TokenType.CurrentDate,
            ["current_time"] = TokenType.CurrentTime,
            ["current_timestamp"] = TokenType.CurrentTimestamp,
        };

    internal static bool IsKeyword(string text) => Keywords.ContainsKey(text);

    private static TokenType MapKeyword(string text)
        => Keywords.TryGetValue(text, out var tt) ? tt : TokenType.Id;
}
