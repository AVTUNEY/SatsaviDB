using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Caching;

namespace SatsaviDB.Compiler;

internal sealed partial class Parser
{
    private static readonly SatsaviResourceLimits s_defaultLimits = new();
    private readonly Tokenizer _tok;
    private readonly string _sql;
    private readonly SatsaviResourceLimits _limits;
    private int _varCounter;
    private Dictionary<string, int>? _namedVariables;
    private int _parseDepth;

    public Parser(string sql, StringInterningPool? pool = null,
        SatsaviResourceLimits? limits = null)
    {
        _limits = limits ?? s_defaultLimits;
        _limits.Validate();
        sql ??= string.Empty;
        if (sql.Length > _limits.MaxSqlLength)
            throw LimitExceeded($"SQL text exceeds the maximum length of {_limits.MaxSqlLength} characters.");
        _sql = sql;
        _tok = new Tokenizer(sql, pool);
    }

    private SatsaviParseException LimitExceeded(string message, int position = 0)
        => new(message, position, ResultCode.TooBig);

    private void EnterParseDepth(int position = 0)
    {
        int depth = ++_parseDepth;
        if (depth > _limits.MaxParserDepth || depth > _limits.MaxExprDepth)
        {
            _parseDepth--;
            throw LimitExceeded("SQL expression or parser depth limit exceeded.", position);
        }
    }

    private void ExitParseDepth() => _parseDepth--;

    private void CheckColumnCount(int count, int position = 0)
    {
        if (count > _limits.MaxColumn)
            throw LimitExceeded($"SQL statement exceeds the maximum of {_limits.MaxColumn} columns.", position);
    }

    private void CheckFunctionArgCount(int count, int position = 0)
    {
        if (count > _limits.MaxFunctionArg)
            throw LimitExceeded($"SQL function exceeds the maximum of {_limits.MaxFunctionArg} arguments.", position);
    }

    private string SourceTextUntilCurrentToken(int start)
    {
        int end = _tok.Peek().Type == TokenType.Eof ? _sql.Length : _tok.Peek().Pos;
        return end > start ? _sql[start..end].Trim() : string.Empty;
    }

    private bool _sawSchemaQualifiedColumn;
    private bool _sawCte;

    public Statement ParseOne()
    {
        while (_tok.TryConsume(TokenType.Semi))
        {
        }
        _sawSchemaQualifiedColumn = false;
        _sawCte = false;
        var stmt = ParseStatement();
        stmt.VariableCount = _varCounter;
        stmt.HasSchemaQualifiedColumns = _sawSchemaQualifiedColumn;
        stmt.HasCtes = _sawCte;
        bool terminated = false;
        while (_tok.TryConsume(TokenType.Semi))
            terminated = true;
        var next = _tok.Peek();
        if (next.Type != TokenType.Eof)
        {
            if (terminated)
                throw new SatsaviParseException(
                    "only one statement can be prepared at a time; run scripts with ExecuteNonQuery", next.Pos);
            throw new SatsaviParseException($"near \"{next.Value}\": syntax error", next.Pos);
        }
        return stmt;
    }

    public List<Statement> ParseAll()
    {
        var list = new List<Statement>(2);
        while (!_tok.Check(TokenType.Eof))
        {
            _tok.TryConsume(TokenType.Semi);
            if (_tok.Check(TokenType.Eof)) break;
            int start = _tok.Peek().Pos;
            _sawSchemaQualifiedColumn = false;
            _sawCte = false;
            var statement = ParseStatement();
            statement.VariableCount = _varCounter;
            statement.HasSchemaQualifiedColumns = _sawSchemaQualifiedColumn;
            statement.HasCtes = _sawCte;
            int end = _tok.Peek().Type == TokenType.Eof ? _sql.Length : _tok.Peek().Pos;
            statement.OriginalSql ??= _sql[start..Math.Max(start, end)].TrimEnd();
            list.Add(statement);
        }
        return list;
    }

    private Statement ParseStatement()
    {
        var t = _tok.Peek();
        return t.Type switch
        {
            TokenType.Select
            or TokenType.Values => ParseSelect(),
            TokenType.With => ParseWithPrefixed(),
            TokenType.Insert => ParseInsert(),
            TokenType.Replace => ParseInsert(replace: true),
            TokenType.Update => ParseUpdate(),
            TokenType.Delete => ParseDelete(),
            TokenType.Create => ParseCreate(),
            TokenType.Drop => ParseDrop(),
            TokenType.Begin => ParseBegin(),
            TokenType.Commit or TokenType.End => ParseCommit(),
            TokenType.Rollback => ParseRollback(),
            TokenType.Savepoint => ParseSavepoint(),
            TokenType.Release => ParseRelease(),
            TokenType.Pragma => ParsePragma(),
            TokenType.Explain => ParseExplain(),
            TokenType.Analyze => ParseAnalyze(),
            TokenType.Reindex => ParseReindex(),
            TokenType.Vacuum => ParseVacuum(),
            TokenType.Attach => ParseAttach(),
            TokenType.Detach => ParseDetach(),
            TokenType.Alter => ParseAlterTable(),
            _ => throw new SatsaviParseException(
                     $"Unexpected token {t.Type} ('{t.Value}') at start of statement", t.Pos),
        };
    }

    private ConflictClause ParseConflictKeyword()
    {
        var pk = _tok.Peek();
        if (pk.Type == TokenType.Rollback) { _tok.Next(); return ConflictClause.Rollback; }
        if (pk.Type == TokenType.Abort) { _tok.Next(); return ConflictClause.Abort; }
        if (pk.Type == TokenType.Fail) { _tok.Next(); return ConflictClause.Fail; }
        if (pk.Type == TokenType.Ignore) { _tok.Next(); return ConflictClause.Ignore; }
        if (pk.Type == TokenType.Replace) { _tok.Next(); return ConflictClause.Replace; }
        return ConflictClause.None;
    }

    private string ExpectName()
    {
        var t = _tok.Peek();
        if (t.Type == TokenType.Id || IsKeywordUsedAsId(t.Type))
        {
            _tok.Next();
            return t.Value;
        }
        throw new SatsaviParseException($"Expected identifier, got {t.Type} ('{t.Value}')", t.Pos);
    }

    internal static bool IsKeywordUsedAsId(TokenType t) =>
        t == TokenType.Key || t == TokenType.Table || t == TokenType.Index ||
        t == TokenType.View || t == TokenType.Temp || t == TokenType.Begin ||
        t == TokenType.End || t == TokenType.Commit || t == TokenType.Rollback ||
        t == TokenType.Set || t == TokenType.First || t == TokenType.Last2 ||
        t == TokenType.Asc || t == TokenType.Desc || t == TokenType.Replace ||
        t == TokenType.Abort || t == TokenType.Fail || t == TokenType.Ignore ||
        t == TokenType.Values || t == TokenType.Into || t == TokenType.From ||
        t == TokenType.Where || t == TokenType.Group || t == TokenType.Having ||
        t == TokenType.Order || t == TokenType.By || t == TokenType.Limit ||
        t == TokenType.Offset || t == TokenType.Pragma || t == TokenType.Default ||
        t == TokenType.Action || t == TokenType.Cascade || t == TokenType.Restrict ||
        t == TokenType.Initially || t == TokenType.Deferrable ||
        t == TokenType.No || t == TokenType.Nothing || t == TokenType.Conflict ||
        t == TokenType.Add || t == TokenType.Column || t == TokenType.Rename ||
        t == TokenType.To || t == TokenType.Database ||
        t == TokenType.Escape || t == TokenType.Indexed || t == TokenType.Match ||
        t == TokenType.Without || t == TokenType.Materialized ||
        t == TokenType.Others || t == TokenType.Ties || t == TokenType.Within ||
        t == TokenType.Plan || t == TokenType.Query ||
        t == TokenType.Union || t == TokenType.Intersect || t == TokenType.Except ||
        t == TokenType.True2 || t == TokenType.False2 ||

        t == TokenType.Filter || t == TokenType.Over || t == TokenType.Partition ||
        t == TokenType.Window || t == TokenType.Rows || t == TokenType.Range ||
        t == TokenType.Groups || t == TokenType.Unbounded || t == TokenType.Preceding ||
        t == TokenType.Following || t == TokenType.Current || t == TokenType.Exclude ||
        t == TokenType.Generated || t == TokenType.Always || t == TokenType.Stored ||
        t == TokenType.Virtual2 || t == TokenType.Before || t == TokenType.After ||
        t == TokenType.Instead || t == TokenType.Of || t == TokenType.For ||
        t == TokenType.Each || t == TokenType.Row2 || t == TokenType.Trigger ||
        t == TokenType.Deferred || t == TokenType.Immediate || t == TokenType.Exclusive ||
        t == TokenType.Release || t == TokenType.Savepoint || t == TokenType.Returning ||
        t == TokenType.Do || t == TokenType.Full || t == TokenType.Natural ||
        t == TokenType.Cross || t == TokenType.Attach || t == TokenType.Detach ||
        t == TokenType.Analyze || t == TokenType.Reindex || t == TokenType.Vacuum ||
        t == TokenType.Strict || t == TokenType.Nulls ||
        t == TokenType.CurrentDate || t == TokenType.CurrentTime || t == TokenType.CurrentTimestamp ||
        t == TokenType.If;

}
