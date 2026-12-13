using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed partial class Parser
{
    private Statement ParseWithPrefixed()
    {
        List<CteDefinition> ctes = ParseCommonTables();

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

        if (_tok.TryConsume(TokenType.As)) stmt.Alias = ExpectName();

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

            if (IsCompoundKeyword(_tok.Peek().Type))
            {
                stmt.SelectSource = ParseCompoundSelect(SelectFromValues(stmt.Values));
                stmt.Values = null;
            }
        }

        while (StartsUpsertClause())
        {
            if (stmt.Upserts.Count > 0 && stmt.Upserts[^1].Target == null)
                throw new SatsaviParseException("near \"ON\": syntax error", _tok.Peek().Pos);
            stmt.Upserts.Add(ParseUpsertClause());
        }

        if (_tok.Check(TokenType.Returning))
        {
            _tok.Next();
            stmt.Returning = ParseResultColumns();
        }

        return stmt;
    }

    private bool StartsUpsertClause()
        => _tok.Check(TokenType.On) && _tok.LookAhead(1) is { } next &&
           (next.Type == TokenType.Conflict || SqlIdentifier.Equals(next.Value, "CONFLICT"));

    private UpsertClause ParseUpsertClause()
    {
        _tok.Next();
        _tok.Next();
        var clause = new UpsertClause();
        if (_tok.TryConsume(TokenType.LParen))
        {
            clause.Target = new List<Expr>();
            do
            {
                clause.Target.Add(ParseExpr());
                if (!_tok.TryConsume(TokenType.Asc))
                    _tok.TryConsume(TokenType.Desc);
            } while (_tok.TryConsume(TokenType.Comma));
            CheckColumnCount(clause.Target.Count);
            _tok.Expect(TokenType.RParen);
            if (_tok.TryConsume(TokenType.Where))
                clause.TargetWhere = ParseExpr();
        }

        _tok.Expect(TokenType.Do);
        if (_tok.Check(TokenType.Nothing) ||
            (_tok.Check(TokenType.Id) && SqlIdentifier.Equals(_tok.Peek().Value, "NOTHING")))
        {
            _tok.Next();
            return clause;
        }

        _tok.Expect(TokenType.Update);
        _tok.Expect(TokenType.Set);
        clause.Sets = ParseAssignments();
        if (_tok.TryConsume(TokenType.Where))
            clause.Where = ParseExpr();
        return clause;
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
        stmt.Sets = ParseAssignments();

        if (_tok.TryConsume(TokenType.From))
            stmt.From = ParseFrom();

        if (_tok.TryConsume(TokenType.Where))
            stmt.Where = ParseExpr();

        if (_tok.Check(TokenType.Order))
        {
            _tok.Next();
            _tok.Expect(TokenType.By);
            stmt.OrderBy = NullsOrdering.Expand(ParseOrderByList(), []);
            CheckColumnCount(stmt.OrderBy.Count);
        }

        if (_tok.TryConsume(TokenType.Limit))
            (stmt.Limit, stmt.Offset) = ParseLimitAndOffset();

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

        if (_tok.TryConsume(TokenType.As)) stmt.Alias = ExpectName();

        if (_tok.TryConsume(TokenType.Where))
            stmt.Where = ParseExpr();

        if (_tok.Check(TokenType.Order))
        {
            _tok.Next();
            _tok.Expect(TokenType.By);
            stmt.OrderBy = NullsOrdering.Expand(ParseOrderByList(), []);
            CheckColumnCount(stmt.OrderBy.Count);
        }

        if (_tok.TryConsume(TokenType.Limit))
            (stmt.Limit, stmt.Offset) = ParseLimitAndOffset();

        if (_tok.Check(TokenType.Returning))
        {
            _tok.Next();
            stmt.Returning = ParseResultColumns();
        }

        return stmt;
    }
}
