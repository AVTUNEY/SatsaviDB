using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Caching;

namespace SatsaviDB.Compiler;

internal sealed partial class Parser
{
    private Statement ParseWithPrefixed()
    {
        _tok.Expect(TokenType.With);
        _tok.TryConsume(TokenType.Recursive);
        var ctes = new List<CteDefinition>();
        do
        {
            var cte = new CteDefinition();
            cte.Name = ExpectName();
            if (_tok.TryConsume(TokenType.LParen))
            {
                cte.ColumnNames = new List<string>();
                do { cte.ColumnNames.Add(ExpectName()); }
                while (_tok.TryConsume(TokenType.Comma));
                CheckColumnCount(cte.ColumnNames.Count);
                _tok.Expect(TokenType.RParen);
            }
            _tok.Expect(TokenType.As);
            if (_tok.TryConsume(TokenType.Not)) _tok.TryConsume(TokenType.Materialized);
            else _tok.TryConsume(TokenType.Materialized);
            _tok.Expect(TokenType.LParen);
            cte.Body = ParseCompoundSelect();
            _tok.Expect(TokenType.RParen);
            ctes.Add(cte);
        } while (_tok.TryConsume(TokenType.Comma));

        if (_tok.Check(TokenType.Update))
        {
            var upd = ParseUpdate();
            upd.Ctes = ctes;
            return upd;
        }
        if (_tok.Check(TokenType.Delete))
        {
            var del = ParseDelete();
            del.Ctes = ctes;
            return del;
        }
        if (_tok.Check(TokenType.Insert))
        {
            var ins = ParseInsert();
            ins.Ctes = ctes;
            return ins;
        }

        var sel = ParseCompoundSelect();
        sel.Ctes = ctes;
        return sel;
    }

    private InsertStmt ParseInsert(bool replace = false)
    {
        if (!replace)
        {
            _tok.Expect(TokenType.Insert);

        }
        else _tok.Expect(TokenType.Replace);

        ConflictClause cc = ConflictClause.None;
        if (!replace && _tok.Check(TokenType.Or))
        {
            _tok.Next();
            cc = ParseConflictKeyword();
        }

        _tok.TryConsume(TokenType.Into);

        var stmt = new InsertStmt { OnConflict = replace ? ConflictClause.Replace : cc };

        stmt.Table = ExpectName();
        if (_tok.TryConsume(TokenType.Dot))
        {
            stmt.Schema = stmt.Table;
            stmt.Table = ExpectName();
        }

        if (_tok.TryConsume(TokenType.As)) ExpectName();

        if (_tok.TryConsume(TokenType.LParen))
        {
            stmt.Columns = new List<string>();
            do { stmt.Columns.Add(ExpectName()); }
            while (_tok.TryConsume(TokenType.Comma));
            CheckColumnCount(stmt.Columns.Count);
            _tok.Expect(TokenType.RParen);
        }

        if (_tok.Check(TokenType.Select) || _tok.Check(TokenType.With))
        {
            stmt.SelectSource = ParseSelect();
        }
        else if (_tok.Check(TokenType.Default))
        {
            _tok.Next();
            _tok.Expect(TokenType.Values);
            stmt.DefaultValues = true;
        }
        else
        {
            _tok.Expect(TokenType.Values);
            stmt.Values = new List<List<Expr>>();
            do
            {
                _tok.Expect(TokenType.LParen);
                stmt.Values.Add(ParseExprList());
                CheckColumnCount(stmt.Values[^1].Count);
                _tok.Expect(TokenType.RParen);
            } while (_tok.TryConsume(TokenType.Comma));
        }

        if (_tok.Check(TokenType.On))
        {
            var peek2 = _tok.LookAhead(1);
            if (peek2.HasValue && (peek2.Value.Type == TokenType.Conflict ||
                string.Equals(peek2.Value.Value, "CONFLICT", StringComparison.OrdinalIgnoreCase)))
            {
                _tok.Next();
                _tok.Next();
                if (_tok.TryConsume(TokenType.LParen))
                {
                    stmt.UpsertConflictCols = new List<string>();
                    do { stmt.UpsertConflictCols.Add(ExpectName()); }
                    while (_tok.TryConsume(TokenType.Comma));
                    CheckColumnCount(stmt.UpsertConflictCols.Count);
                    _tok.Expect(TokenType.RParen);
                    if (_tok.TryConsume(TokenType.Where))
                        stmt.UpsertConflictWhere = ParseExpr();
                }
                _tok.Expect(TokenType.Do);
                if (_tok.Check(TokenType.Nothing) ||
                    (_tok.Check(TokenType.Id) && string.Equals(_tok.Peek().Value, "NOTHING", StringComparison.OrdinalIgnoreCase)))
                {
                    _tok.Next();
                    stmt.UpsertDoNothing = true;
                }
                else
                {

                    _tok.Expect(TokenType.Update);
                    _tok.Expect(TokenType.Set);
                    stmt.UpsertSetClauses = new List<(string, Expr)>();
                    do
                    {
                        string col = ExpectName();
                        _tok.Expect(TokenType.Eq);
                        var val = ParseExpr();
                        stmt.UpsertSetClauses.Add((col, val));
                        CheckColumnCount(stmt.UpsertSetClauses.Count);
                    } while (_tok.TryConsume(TokenType.Comma));
                    if (_tok.TryConsume(TokenType.Where))
                        stmt.UpsertDoUpdateWhere = ParseExpr();
                }
            }
        }

        if (_tok.Check(TokenType.Returning))
        {
            _tok.Next();
            stmt.Returning = ParseResultColumns();
        }

        return stmt;
    }

    private UpdateStmt ParseUpdate()
    {
        _tok.Expect(TokenType.Update);

        ConflictClause cc = ConflictClause.None;
        if (_tok.Check(TokenType.Or))
        {
            _tok.Next();
            cc = ParseConflictKeyword();
        }

        var stmt = new UpdateStmt { OnConflict = cc };
        stmt.Table = ExpectName();
        if (_tok.TryConsume(TokenType.Dot))
        {
            stmt.Schema = stmt.Table;
            stmt.Table = ExpectName();
        }
        if (_tok.TryConsume(TokenType.As)) stmt.Alias = ExpectName();
        else if (_tok.Check(TokenType.Id)) stmt.Alias = _tok.Next().Value;

        _tok.Expect(TokenType.Set);
        do
        {
            var col = ExpectName();
            _tok.Expect(TokenType.Eq);
            var val = ParseExpr();
            stmt.Sets.Add((col, val));
            CheckColumnCount(stmt.Sets.Count);
        } while (_tok.TryConsume(TokenType.Comma));

        if (_tok.TryConsume(TokenType.From))
            stmt.From = ParseFrom();

        if (_tok.TryConsume(TokenType.Where))
            stmt.Where = ParseExpr();

        if (_tok.Check(TokenType.Order))
        {
            _tok.Next();
            _tok.Expect(TokenType.By);
            stmt.OrderBy = ParseOrderByList();
            CheckColumnCount(stmt.OrderBy.Count);
        }

        if (_tok.TryConsume(TokenType.Limit))
        {
            stmt.Limit = ParseExpr();
            if (_tok.TryConsume(TokenType.Offset))
                stmt.Offset = ParseExpr();
            else if (_tok.TryConsume(TokenType.Comma))
                stmt.Offset = ParseExpr();
        }

        if (_tok.Check(TokenType.Returning))
        {
            _tok.Next();
            stmt.Returning = ParseResultColumns();
        }

        return stmt;
    }

    private DeleteStmt ParseDelete()
    {
        _tok.Expect(TokenType.Delete);
        _tok.TryConsume(TokenType.From);

        var stmt = new DeleteStmt();
        stmt.Table = ExpectName();
        if (_tok.TryConsume(TokenType.Dot))
        {
            stmt.Schema = stmt.Table;
            stmt.Table = ExpectName();
        }

        if (_tok.TryConsume(TokenType.Where))
            stmt.Where = ParseExpr();

        if (_tok.Check(TokenType.Order))
        {
            _tok.Next();
            _tok.Expect(TokenType.By);
            stmt.OrderBy = ParseOrderByList();
            CheckColumnCount(stmt.OrderBy.Count);
        }

        if (_tok.TryConsume(TokenType.Limit))
        {
            stmt.Limit = ParseExpr();
            if (_tok.TryConsume(TokenType.Offset))
                stmt.Offset = ParseExpr();
            else if (_tok.TryConsume(TokenType.Comma))
                stmt.Offset = ParseExpr();
        }

        if (_tok.Check(TokenType.Returning))
        {
            _tok.Next();
            stmt.Returning = ParseResultColumns();
        }

        return stmt;
    }
}
