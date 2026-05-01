using System;
using System.Collections.Generic;
using SatsaviDB.Utils.Caching;

namespace SatsaviDB.Compiler;

public sealed class Parser
{
    private readonly Tokenizer _tok;
    private int _varCounter;

    public Parser(string sql, StringInterningPool? pool = null) => _tok = new Tokenizer(sql, pool);

    public Statement ParseOne()
    {
        _tok.TryConsume(TokenType.Semi);
        var stmt = ParseStatement();
        _tok.TryConsume(TokenType.Semi);
        return stmt;
    }

    public List<Statement> ParseAll()
    {
        var list = new List<Statement>(2);
        while (!_tok.Check(TokenType.Eof))
        {
            _tok.TryConsume(TokenType.Semi);
            if (_tok.Check(TokenType.Eof)) break;
            list.Add(ParseStatement());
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
            TokenType.Commit => ParseCommit(),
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

    internal Select ParseSelect()
    {
        if (_tok.TryConsume(TokenType.With))
        {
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
                    _tok.Expect(TokenType.RParen);
                }
                _tok.Expect(TokenType.As);
                _tok.Expect(TokenType.LParen);
                cte.Body = ParseCompoundSelect();
                _tok.Expect(TokenType.RParen);
                ctes.Add(cte);
            } while (_tok.TryConsume(TokenType.Comma));
            var sel2 = ParseSimpleSelect();
            sel2.Ctes = ctes;
            return sel2;
        }

        var sel = ParseCompoundSelect();

        return sel;
    }

    private Select ParseCompoundSelect()
    {
        var sel = ParseSimpleSelect();

        while (true)
        {
            var pk = _tok.Peek();
            if (pk.Type != TokenType.Id && pk.Type != TokenType.Union &&
                pk.Type != TokenType.Intersect && pk.Type != TokenType.Except) break;

            CompoundOp op;
            if (pk.Type == TokenType.Union || string.Equals(pk.Value, "UNION", StringComparison.OrdinalIgnoreCase))
            {
                _tok.Next();
                op = _tok.TryConsume(TokenType.All) ? CompoundOp.UnionAll : CompoundOp.Union;
            }
            else if (pk.Type == TokenType.Intersect || string.Equals(pk.Value, "INTERSECT", StringComparison.OrdinalIgnoreCase))
            {
                _tok.Next();
                op = CompoundOp.Intersect;
            }
            else if (pk.Type == TokenType.Except || string.Equals(pk.Value, "EXCEPT", StringComparison.OrdinalIgnoreCase))
            {
                _tok.Next();
                op = CompoundOp.Except;
            }
            else break;

            var right = ParseSimpleSelect();
            right.CompoundOp = op;
            right.Prior = sel;
            sel = right;
        }

        return sel;
    }

    private Select ParseSimpleSelect()
    {
        var sel = new Select();

        if (_tok.Check(TokenType.Values))
        {
            _tok.Next();
            sel.Columns = new List<ResultColumn>(8);
            sel.From = new List<FromItem>(2);

            _tok.Expect(TokenType.LParen);
            var vals = new List<Expr>(8);
            do { vals.Add(ParseExpr()); } while (_tok.TryConsume(TokenType.Comma));
            _tok.Expect(TokenType.RParen);
            for (int i = 0; i < vals.Count; i++)
                sel.Columns.Add(new ResultColumn { Expression = vals[i] });
            return sel;
        }

        _tok.Expect(TokenType.Select);

        if (_tok.TryConsume(TokenType.Distinct)) sel.Distinct = true;
        else if (_tok.TryConsume(TokenType.All)) sel.All = true;

        sel.Columns = ParseResultColumns();

        if (_tok.TryConsume(TokenType.From))
            sel.From = ParseFrom();

        if (_tok.TryConsume(TokenType.Where))
            sel.Where = ParseExpr();

        if (_tok.Check(TokenType.Group))
        {
            _tok.Next();
            _tok.Expect(TokenType.By);
            sel.GroupBy = ParseExprList();
        }

        if (_tok.TryConsume(TokenType.Having))
            sel.Having = ParseExpr();

        if (_tok.Check(TokenType.Order))
        {
            _tok.Next();
            _tok.Expect(TokenType.By);
            sel.OrderBy = ParseOrderByList();
        }

        if (_tok.TryConsume(TokenType.Limit))
        {
            sel.Limit = ParseExpr();
            if (_tok.TryConsume(TokenType.Offset))
                sel.Offset = ParseExpr();
            else if (_tok.TryConsume(TokenType.Comma))
                sel.Offset = ParseExpr();
        }

        if (_tok.Check(TokenType.Window))
        {
            _tok.Next();
            sel.WindowDefs = new List<(string Name, WindowSpec Spec)>(4);
            do
            {
                string wname = ExpectName();
                _tok.Expect(TokenType.As);
                _tok.Expect(TokenType.LParen);
                var wspec = ParseWindowSpecBody();
                _tok.Expect(TokenType.RParen);
                sel.WindowDefs.Add((wname, wspec));
            } while (_tok.TryConsume(TokenType.Comma));
        }

        return sel;
    }

    private List<ResultColumn> ParseResultColumns()
    {
        var cols = new List<ResultColumn>(8);
        do
        {
            cols.Add(ParseResultColumn());
        } while (_tok.TryConsume(TokenType.Comma));
        return cols;
    }

    private ResultColumn ParseResultColumn()
    {

        if (_tok.TryConsume(TokenType.Star))
            return new ResultColumn { IsStar = true };

        if (_tok.Check(TokenType.Id))
        {
            var id = _tok.Peek();

        }

        var expr = ParseExpr();

        if (expr.Kind == ExprKind.Column && _tok.Check(TokenType.Dot))
        {

        }

        string? alias = null;
        if (_tok.TryConsume(TokenType.As))
            alias = ExpectName();
        else if (_tok.Check(TokenType.Id))
            alias = _tok.Next().Value;

        return new ResultColumn { Expression = expr, Alias = alias };
    }

    private List<FromItem> ParseFrom()
    {
        var items = new List<FromItem>(2);
        items.Add(ParseFromItem());
        while (true)
        {
            var pk = _tok.Peek();

            if (_tok.TryConsume(TokenType.Comma))
            {
                items.Add(ParseFromItem());
                continue;
            }

            if (IsJoinKeyword(pk.Type))
            {
                var join = ParseFromItem(parseJoin: true);
                items.Add(join);
                continue;
            }
            break;
        }
        return items;
    }

    private bool IsJoinKeyword(TokenType t) =>
        t == TokenType.Join || t == TokenType.Left || t == TokenType.Right ||
        t == TokenType.Inner || t == TokenType.Cross || t == TokenType.Natural ||
        t == TokenType.Outer || t == TokenType.Full;

    private static bool IsCompoundKeyword(TokenType t) =>
        t == TokenType.Union || t == TokenType.Intersect || t == TokenType.Except;
    private static bool IsCompoundKeyword(string value) =>
        string.Equals(value, "UNION", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "INTERSECT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "EXCEPT", StringComparison.OrdinalIgnoreCase);

    private FromItem ParseFromItem(bool parseJoin = false)
    {
        var item = new FromItem();

        if (parseJoin)
        {
            item.Join = ParseJoinType();
            _tok.TryConsume(TokenType.Join);
        }

        if (_tok.TryConsume(TokenType.LParen))
        {
            if (_tok.Check(TokenType.Values))
            {

                _tok.Next();
                item.ValuesList = new List<List<Expr>>(10);
                do
                {
                    _tok.Expect(TokenType.LParen);
                    item.ValuesList.Add(ParseExprList());
                    _tok.Expect(TokenType.RParen);
                } while (_tok.TryConsume(TokenType.Comma));
                _tok.Expect(TokenType.RParen);
            }
            else
            {
                item.SubSelect = ParseSelect();
                _tok.Expect(TokenType.RParen);
            }
        }
        else if (_tok.Check(TokenType.Values))
        {
            _tok.Next();
            item.ValuesList = new List<List<Expr>>(10);
            do
            {
                _tok.Expect(TokenType.LParen);
                item.ValuesList.Add(ParseExprList());
                _tok.Expect(TokenType.RParen);
            } while (_tok.TryConsume(TokenType.Comma));
        }
        else
        {
            string firstName = ExpectName();
            if (_tok.TryConsume(TokenType.LParen))
            {

                item.FuncName = firstName;
                item.FuncArgs = new List<Expr>(4);
                if (!_tok.Check(TokenType.RParen))
                {
                    do { item.FuncArgs.Add(ParseExpr()); }
                    while (_tok.TryConsume(TokenType.Comma));
                }
                _tok.Expect(TokenType.RParen);
            }
            else
            {

                item.TableName = firstName;
                if (_tok.TryConsume(TokenType.Dot))
                {
                    item.SchemaName = item.TableName;
                    item.TableName = ExpectName();
                }
            }
        }

        if (_tok.TryConsume(TokenType.As))
        {
            item.Alias = ExpectName();
            if (_tok.TryConsume(TokenType.LParen) && item.ValuesList != null)
            {
                item.ValuesColumns = new List<string>();
                do { item.ValuesColumns.Add(ExpectName()); }
                while (_tok.TryConsume(TokenType.Comma));
                _tok.Expect(TokenType.RParen);
            }
        }
        else if (_tok.Check(TokenType.Id) && !IsCompoundKeyword(_tok.Peek().Type) && !IsCompoundKeyword(_tok.Peek().Value))
            item.Alias = _tok.Next().Value;

        if (_tok.TryConsume(TokenType.On))
            item.JoinOn = ParseExpr();
        else if (_tok.TryConsume(TokenType.Using))
        {
            _tok.Expect(TokenType.LParen);
            item.JoinUsing = new List<string>(4);
            do { item.JoinUsing.Add(ExpectName()); }
            while (_tok.TryConsume(TokenType.Comma));
            _tok.Expect(TokenType.RParen);
        }

        return item;
    }

    private JoinType ParseJoinType()
    {
        var jt = JoinType.None;
        var pk = _tok.Peek();
        while (IsJoinKeyword(pk.Type) && pk.Type != TokenType.Join)
        {
            switch (pk.Type)
            {
                case TokenType.Left: jt |= JoinType.Left; break;
                case TokenType.Right: jt |= JoinType.Right; break;
                case TokenType.Inner: jt |= JoinType.Inner; break;
                case TokenType.Cross: jt |= JoinType.Cross; break;
                case TokenType.Natural: jt |= JoinType.Natural; break;
                case TokenType.Outer: jt |= JoinType.Outer; break;
                case TokenType.Full: jt |= JoinType.Full; break;
            }
            _tok.Next();
            pk = _tok.Peek();
        }
        if (jt == JoinType.None) jt = JoinType.Inner;
        return jt;
    }

    private List<OrderByItem> ParseOrderByList()
    {
        var list = new List<OrderByItem>(2);
        do
        {
            var item = new OrderByItem { Expr = ParseExpr() };
            if (_tok.TryConsume(TokenType.Desc)) item.Desc = true;
            else _tok.TryConsume(TokenType.Asc);

            if (_tok.TryConsume(TokenType.Nulls))
            {
                if (_tok.TryConsume(TokenType.Last2)) item.NullsLast = true;
                else _tok.TryConsume(TokenType.First);
            }
            list.Add(item);
        } while (_tok.TryConsume(TokenType.Comma));
        return list;
    }

    private WindowSpec ParseWindowSpecBody()
    {
        var spec = new WindowSpec();

        if ((_tok.Check(TokenType.Id) || IsKeywordUsedAsId(_tok.Peek().Type)) &&
            !_tok.Check(TokenType.Rows) && !_tok.Check(TokenType.Range) &&
            !_tok.Check(TokenType.Groups) && !_tok.Check(TokenType.RParen))
        {
            var pk = _tok.Peek();
            bool isPartition = string.Equals(pk.Value, "PARTITION", StringComparison.OrdinalIgnoreCase);
            bool isOrder = pk.Type == TokenType.Order;
            bool isExclude = string.Equals(pk.Value, "EXCLUDE", StringComparison.OrdinalIgnoreCase);
            if (!isPartition && !isOrder && !isExclude)
                spec.WindowName = _tok.Next().Value;
        }
        if (_tok.Check(TokenType.Partition))
        {
            _tok.Next();
            _tok.Expect(TokenType.By);
            spec.PartitionBy = ParseExprList();
        }
        if (_tok.TryConsume(TokenType.Order))
        {
            _tok.Expect(TokenType.By);
            spec.OrderBy = ParseOrderByList();
        }
        if (_tok.Check(TokenType.Rows) || _tok.Check(TokenType.Range) || _tok.Check(TokenType.Groups))
        {
            var ftTok = _tok.Next();
            spec.FrameType = ftTok.Type switch
            {
                TokenType.Rows => WindowFrameType.Rows,
                TokenType.Groups => WindowFrameType.Groups,
                _ => WindowFrameType.Range,
            };
            if (_tok.TryConsume(TokenType.Between))
            {
                (spec.FrameStart, spec.FrameStartOffset) = ParseFrameBound();
                _tok.Expect(TokenType.And);
                (spec.FrameEnd, spec.FrameEndOffset) = ParseFrameBound();
            }
            else
            {
                (spec.FrameStart, spec.FrameStartOffset) = ParseFrameBound();
                spec.FrameEnd = WindowFrameBound.CurrentRow;
            }
        }
        if (_tok.Check(TokenType.Exclude))
        {
            _tok.Next();
            while (!_tok.Check(TokenType.RParen) && !_tok.Check(TokenType.Eof))
                _tok.Next();
        }
        return spec;
    }

    private (WindowFrameBound bound, Expr? offset) ParseFrameBound()
    {
        if (_tok.TryConsume(TokenType.Unbounded))
        {
            if (_tok.TryConsume(TokenType.Preceding)) return (WindowFrameBound.UnboundedPreceding, null);
            _tok.TryConsume(TokenType.Following);
            return (WindowFrameBound.UnboundedFollowing, null);
        }
        if (_tok.Check(TokenType.Current))
        {
            _tok.Next();
            if (_tok.Check(TokenType.Row2) ||
                (_tok.Check(TokenType.Id) && string.Equals(_tok.Peek().Value, "ROW", StringComparison.OrdinalIgnoreCase)))
                _tok.Next();
            return (WindowFrameBound.CurrentRow, null);
        }
        var offsetExpr = ParsePrimary();
        if (_tok.TryConsume(TokenType.Preceding)) return (WindowFrameBound.Preceding, offsetExpr);
        _tok.TryConsume(TokenType.Following);
        return (WindowFrameBound.Following, offsetExpr);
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

    private Statement ParseCreate()
    {
        _tok.Expect(TokenType.Create);

        bool unique = _tok.TryConsume(TokenType.Unique);
        bool temp = _tok.TryConsume(TokenType.Temp) || _tok.TryConsume(TokenType.Temporary);

        if (_tok.TryConsume(TokenType.Virtual2))
        {
            return ParseCreateVirtualTable();
        }

        var pk = _tok.Peek();
        if (pk.Type == TokenType.Table) return ParseCreateTable(temp);
        if (pk.Type == TokenType.View) return ParseCreateView(temp);
        if (pk.Type == TokenType.Index) return ParseCreateIndex(unique);
        if (pk.Type == TokenType.Trigger) return ParseCreateTrigger();

        throw new SatsaviParseException($"Expected TABLE/VIEW/INDEX/TRIGGER after CREATE", pk.Pos);
    }

    private CreateVirtualTableStmt ParseCreateVirtualTable()
    {
        _tok.Expect(TokenType.Table);
        var stmt = new CreateVirtualTableStmt();
        if (_tok.TryConsume(TokenType.If))
        {
            _tok.Expect(TokenType.Not);
            _tok.Expect(TokenType.Exists);
            stmt.IfNotExists = true;
        }
        var nameTok = _tok.Peek();
        stmt.Name = ExpectName();
        if (_tok.TryConsume(TokenType.Dot))
        {
            stmt.Schema = stmt.Name;
            stmt.Name = ExpectName();
        }
        var usingTok = _tok.Peek();
        if (usingTok.Value?.ToLowerInvariant() != "using")
            throw new SatsaviParseException("Expected USING after table name in CREATE VIRTUAL TABLE", usingTok.Pos);
        _tok.Next();
        stmt.ModuleName = ExpectName().ToLowerInvariant();
        if (_tok.TryConsume(TokenType.LParen))
        {
            while (_tok.Peek().Type != TokenType.RParen && _tok.Peek().Type != TokenType.Eof)
            {
                var arg = new System.Text.StringBuilder();
                var depth = 0;
                while (_tok.Peek().Type != TokenType.Eof)
                {
                    var t2 = _tok.Peek();
                    if (t2.Type == TokenType.RParen && depth == 0) break;
                    if (t2.Type == TokenType.Comma && depth == 0) { _tok.Next(); break; }
                    if (t2.Type == TokenType.LParen) depth++;
                    if (t2.Type == TokenType.RParen) depth--;
                    arg.Append(t2.Value ?? t2.Type.ToString().ToLower());
                    arg.Append(' ');
                    _tok.Next();
                }
                var argStr = arg.ToString().Trim();
                if (argStr.Length > 0) stmt.ModuleArgs.Add(argStr);
            }
            _tok.TryConsume(TokenType.RParen);
        }
        return stmt;
    }

    private CreateTableStmt ParseCreateTable(bool temp)
    {
        _tok.Expect(TokenType.Table);

        var stmt = new CreateTableStmt { Temp = temp };

        if (_tok.Check(TokenType.If))
        {
            _tok.Next();
            _tok.Expect(TokenType.Not);
            _tok.Expect(TokenType.Exists);
            stmt.IfNotExists = true;
        }

        stmt.Table = ExpectName();
        if (_tok.TryConsume(TokenType.Dot))
        {
            stmt.Schema = stmt.Table;
            stmt.Table = ExpectName();
        }

        if (_tok.Check(TokenType.As))
        {
            _tok.Next();
            stmt.AsSelect = ParseSelect();
            return stmt;
        }

        _tok.Expect(TokenType.LParen);

        do
        {
            var pk = _tok.Peek();
            if (pk.Type == TokenType.Primary || pk.Type == TokenType.Unique ||
                pk.Type == TokenType.Check || pk.Type == TokenType.Foreign ||
                pk.Type == TokenType.Constraint)
            {
                stmt.Constraints.Add(ParseTableConstraint());
            }
            else
            {
                stmt.Columns.Add(ParseColumnDef());
            }
        } while (_tok.TryConsume(TokenType.Comma) && !_tok.Check(TokenType.RParen));

        _tok.Expect(TokenType.RParen);

        while (_tok.Check(TokenType.Without) || _tok.Check(TokenType.Strict) ||
               (_tok.Check(TokenType.Id) &&
                (string.Equals(_tok.Peek().Value, "WITHOUT", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(_tok.Peek().Value, "STRICT", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(_tok.Peek().Value, "ROWID", StringComparison.OrdinalIgnoreCase))))
        {
            if (_tok.Check(TokenType.Without) ||
                (_tok.Check(TokenType.Id) && string.Equals(_tok.Peek().Value, "WITHOUT", StringComparison.OrdinalIgnoreCase)))
            {
                _tok.Next(); _tok.Next();
                stmt.WithoutRowId = true;
            }
            else if (_tok.Check(TokenType.Strict) ||
                     (_tok.Check(TokenType.Id) && string.Equals(_tok.Peek().Value, "STRICT", StringComparison.OrdinalIgnoreCase)))
            {
                _tok.Next();
                stmt.Strict = true;
            }
            else break;
            if (!_tok.TryConsume(TokenType.Comma)) break;
        }

        return stmt;
    }

    private Statement ParseCreateView(bool temp)
    {
        _tok.Expect(TokenType.View);
        bool ifNotExists = false;
        if (_tok.Check(TokenType.If))
        {
            _tok.Next(); _tok.Expect(TokenType.Not); _tok.Expect(TokenType.Exists);
            ifNotExists = true;
        }
        string name = ExpectName();
        if (_tok.TryConsume(TokenType.Dot)) { var _ = name; name = ExpectName(); }
        _tok.Expect(TokenType.As);
        var sel = ParseSelect();

        return new CreateTableStmt { Table = name, Temp = temp, IfNotExists = ifNotExists, AsSelect = sel, IsView = true };
    }

    private CreateIndexStmt ParseCreateIndex(bool unique)
    {
        _tok.Expect(TokenType.Index);

        var stmt = new CreateIndexStmt { Unique = unique };

        if (_tok.Check(TokenType.If))
        {
            _tok.Next(); _tok.Expect(TokenType.Not); _tok.Expect(TokenType.Exists);
            stmt.IfNotExists = true;
        }

        stmt.Index = ExpectName();
        if (_tok.TryConsume(TokenType.Dot))
        {
            stmt.Schema = stmt.Index;
            stmt.Index = ExpectName();
        }

        _tok.Expect(TokenType.On);
        stmt.Table = ExpectName();

        _tok.Expect(TokenType.LParen);
        do
        {
            var ic = new IndexedColumn { Expr = ParseExpr() };
            if (_tok.TryConsume(TokenType.Collate)) ic.Collation = ExpectName();
            if (_tok.TryConsume(TokenType.Desc)) ic.Desc = true;
            else _tok.TryConsume(TokenType.Asc);
            stmt.Columns.Add(ic);
        } while (_tok.TryConsume(TokenType.Comma));
        _tok.Expect(TokenType.RParen);

        if (_tok.TryConsume(TokenType.Where))
            stmt.Where = ParseExpr();

        return stmt;
    }

    private CreateTriggerStmt ParseCreateTrigger()
    {
        _tok.Expect(TokenType.Trigger);
        var stmt = new CreateTriggerStmt();

        if (_tok.Check(TokenType.If))
        {
            _tok.Next(); _tok.Expect(TokenType.Not); _tok.Expect(TokenType.Exists);
            stmt.IfNotExists = true;
        }

        stmt.Name = ExpectName();
        if (_tok.TryConsume(TokenType.Dot)) { stmt.Schema = stmt.Name; stmt.Name = ExpectName(); }

        if (_tok.TryConsume(TokenType.Before)) stmt.Timing = TriggerTiming.Before;
        else if (_tok.TryConsume(TokenType.After)) stmt.Timing = TriggerTiming.After;
        else if (_tok.TryConsume(TokenType.Instead)) { _tok.Expect(TokenType.Of); stmt.Timing = TriggerTiming.InsteadOf; }
        else throw new SatsaviParseException("Expected BEFORE/AFTER/INSTEAD OF in trigger", _tok.Peek().Pos);

        if (_tok.TryConsume(TokenType.Insert)) stmt.Event = TriggerEvent.Insert;
        else if (_tok.TryConsume(TokenType.Delete)) stmt.Event = TriggerEvent.Delete;
        else if (_tok.TryConsume(TokenType.Update))
        {
            stmt.Event = TriggerEvent.Update;
            if (_tok.TryConsume(TokenType.Of))
            {
                stmt.UpdateCols = new List<string>();
                do { stmt.UpdateCols.Add(ExpectName()); } while (_tok.TryConsume(TokenType.Comma));
            }
        }
        else throw new SatsaviParseException("Expected INSERT/DELETE/UPDATE in trigger", _tok.Peek().Pos);

        if (!_tok.Check(TokenType.On))
            throw new SatsaviParseException("Expected ON in trigger", _tok.Peek().Pos);
        _tok.Next();
        stmt.Table = ExpectName();

        if (_tok.Check(TokenType.For))
        {
            _tok.Next();
            _tok.Expect(TokenType.Each);
            _tok.Expect(TokenType.Row2);
        }

        if (_tok.TryConsume(TokenType.When))
            stmt.When = ParseExpr();

        _tok.Expect(TokenType.Begin);
        while (!_tok.Check(TokenType.End) && !_tok.Check(TokenType.Eof))
        {
            var s = ParseStatement();
            if (s != null) stmt.Body.Add(s);
            _tok.TryConsume(TokenType.Semi);
        }
        _tok.Expect(TokenType.End);

        return stmt;
    }

    private Statement ParseDrop()
    {
        _tok.Expect(TokenType.Drop);
        var pk = _tok.Peek();
        if (pk.Type == TokenType.Table || pk.Type == TokenType.View)
        {
            bool isView = pk.Type == TokenType.View;
            _tok.Next();
            var stmt = new DropTableStmt { IsView = isView };
            if (_tok.Check(TokenType.If))
            {
                _tok.Next(); _tok.Expect(TokenType.Exists);
                stmt.IfExists = true;
            }
            stmt.Table = ExpectName();
            if (_tok.TryConsume(TokenType.Dot)) { stmt.Schema = stmt.Table; stmt.Table = ExpectName(); }
            return stmt;
        }
        if (pk.Type == TokenType.Index)
        {
            _tok.Next();
            var stmt = new DropIndexStmt();
            if (_tok.Check(TokenType.If)) { _tok.Next(); _tok.Expect(TokenType.Exists); stmt.IfExists = true; }
            stmt.Index = ExpectName();
            if (_tok.TryConsume(TokenType.Dot)) { stmt.Schema = stmt.Index; stmt.Index = ExpectName(); }
            return stmt;
        }
        if (pk.Type == TokenType.Trigger)
        {
            _tok.Next();
            var stmt = new DropTriggerStmt();
            if (_tok.Check(TokenType.If)) { _tok.Next(); _tok.Expect(TokenType.Exists); stmt.IfExists = true; }
            stmt.Name = ExpectName();
            if (_tok.TryConsume(TokenType.Dot)) { stmt.Schema = stmt.Name; stmt.Name = ExpectName(); }
            return stmt;
        }
        throw new SatsaviParseException($"Expected TABLE/VIEW/INDEX/TRIGGER after DROP", pk.Pos);
    }

    private BeginStmt ParseBegin()
    {
        _tok.Expect(TokenType.Begin);
        var stmt = new BeginStmt { Mode = TransactionMode.Deferred };
        if (_tok.TryConsume(TokenType.Deferred)) stmt.Mode = TransactionMode.Deferred;
        else if (_tok.TryConsume(TokenType.Immediate)) stmt.Mode = TransactionMode.Immediate;
        else if (_tok.TryConsume(TokenType.Exclusive)) stmt.Mode = TransactionMode.Exclusive;
        _tok.TryConsume(TokenType.Transaction);
        return stmt;
    }

    private CommitStmt ParseCommit()
    {
        if (!_tok.TryConsume(TokenType.Commit))
            _tok.Expect(TokenType.End);
        _tok.TryConsume(TokenType.Transaction);
        return new CommitStmt();
    }

    private RollbackStmt ParseRollback()
    {
        _tok.Expect(TokenType.Rollback);
        _tok.TryConsume(TokenType.Transaction);
        var stmt = new RollbackStmt();

        if (_tok.Check(TokenType.To) ||
            (_tok.Check(TokenType.Id) &&
             string.Equals(_tok.Peek().Value, "TO", StringComparison.OrdinalIgnoreCase)))
        {
            _tok.Next();
            _tok.TryConsume(TokenType.Savepoint);
            stmt.Savepoint = ExpectName();
        }
        return stmt;
    }

    private SavepointStmt ParseSavepoint()
    {
        _tok.Expect(TokenType.Savepoint);
        return new SavepointStmt { Name = ExpectName() };
    }

    private ReleaseStmt ParseRelease()
    {
        _tok.Expect(TokenType.Release);
        _tok.TryConsume(TokenType.Savepoint);
        return new ReleaseStmt { Name = ExpectName() };
    }

    private PragmaStmt ParsePragma()
    {
        _tok.Expect(TokenType.Pragma);
        var stmt = new PragmaStmt();
        stmt.Name = ExpectName();
        if (_tok.TryConsume(TokenType.Dot))
        {
            stmt.Schema = stmt.Name;
            stmt.Name = ExpectName();
        }
        if (_tok.TryConsume(TokenType.Eq))
        {
            stmt.Value = ParsePragmaValue();
        }
        else if (_tok.TryConsume(TokenType.LParen))
        {
            stmt.Value = ParsePragmaValue();
            stmt.IsCall = true;
            _tok.Expect(TokenType.RParen);
        }
        return stmt;
    }

    private Expr ParsePragmaValue()
    {
        var t = _tok.Peek();

        if (t.Type != TokenType.Integer && t.Type != TokenType.Float &&
            t.Type != TokenType.String && t.Type != TokenType.Id &&
            t.Type != TokenType.Minus)
        {
            _tok.Next();
            return new Expr { Kind = ExprKind.Lit_String, StrVal = t.Value ?? t.Type.ToString() };
        }
        return ParseExpr();
    }

    private ExplainStmt ParseExplain()
    {
        _tok.Expect(TokenType.Explain);
        bool qp = false;
        if (_tok.Check(TokenType.Query) ||
            (_tok.Check(TokenType.Id) && string.Equals(_tok.Peek().Value, "QUERY", StringComparison.OrdinalIgnoreCase)))
        {
            _tok.Next();
            if (_tok.Check(TokenType.Plan) ||
                (_tok.Check(TokenType.Id) && string.Equals(_tok.Peek().Value, "PLAN", StringComparison.OrdinalIgnoreCase)))
            {
                _tok.Next();
                qp = true;
            }
        }
        return new ExplainStmt { Inner = ParseStatement(), QueryPlan = qp };
    }

    private Statement ParseAnalyze()
    {
        _tok.Expect(TokenType.Analyze);
        var stmt = new AnalyzeStmt();
        if (_tok.Check(TokenType.Id) || IsKeywordUsedAsId(_tok.Peek().Type))
        {
            stmt.Target = ExpectName();
            if (_tok.TryConsume(TokenType.Dot))
            {
                stmt.Schema = stmt.Target;
                stmt.Target = ExpectName();
            }
        }
        return stmt;
    }

    private Statement ParseReindex()
    {
        _tok.Expect(TokenType.Reindex);
        var stmt = new ReindexStmt();
        if (_tok.Check(TokenType.Id) || IsKeywordUsedAsId(_tok.Peek().Type))
        {
            stmt.Target = ExpectName();
            if (_tok.TryConsume(TokenType.Dot))
            {
                stmt.Schema = stmt.Target;
                stmt.Target = ExpectName();
            }
        }
        return stmt;
    }

    private Statement ParseVacuum()
    {
        _tok.Expect(TokenType.Vacuum);
        var stmt = new VacuumStmt();

        if (_tok.Check(TokenType.Id))
        {
            stmt.Schema = _tok.Peek().Value;
            _tok.Next();
        }
        if (_tok.Check(TokenType.Id) &&
            string.Equals(_tok.Peek().Value, "INTO", StringComparison.OrdinalIgnoreCase))
        {
            _tok.Next();
            stmt.IntoFile = ParsePrimary();
        }
        return stmt;
    }

    private Statement ParseAttach()
    {
        _tok.Expect(TokenType.Attach);
        _tok.TryConsume(TokenType.Database);
        var fileExpr = ParseExpr();
        _tok.Expect(TokenType.As);
        string schemaName = ExpectName();
        return new AttachStmt { FileName = fileExpr, SchemaName = schemaName };
    }

    private Statement ParseDetach()
    {
        _tok.Expect(TokenType.Detach);
        _tok.TryConsume(TokenType.Database);
        string schemaName = ExpectName();
        return new DetachStmt { SchemaName = schemaName };
    }

    private AlterTableStmt ParseAlterTable()
    {
        _tok.Expect(TokenType.Alter);
        if (!_tok.TryConsume(TokenType.Table))
        {
            var t = _tok.Peek();
            if (t.Type == TokenType.Id && string.Equals(t.Value, "TABLE", StringComparison.OrdinalIgnoreCase))
                _tok.Next();
            else
                throw new SatsaviParseException($"Expected TABLE after ALTER", t.Pos);
        }
        var stmt = new AlterTableStmt();
        stmt.Table = ExpectName();
        if (_tok.TryConsume(TokenType.Dot)) { stmt.Schema = stmt.Table; stmt.Table = ExpectName(); }
        var pk = _tok.Peek();
        if (pk.Type == TokenType.Rename || (pk.Type == TokenType.Id && string.Equals(pk.Value, "RENAME", StringComparison.OrdinalIgnoreCase)))
        {
            _tok.Next();
            var pk2 = _tok.Peek();
            if (pk2.Type == TokenType.Column || (pk2.Type == TokenType.Id && string.Equals(pk2.Value, "COLUMN", StringComparison.OrdinalIgnoreCase)))
            {
                _tok.Next();
                stmt.OldColumnName = ExpectName();
                var toT = _tok.Peek();
                if (toT.Type == TokenType.To || (toT.Type == TokenType.Id && string.Equals(toT.Value, "TO", StringComparison.OrdinalIgnoreCase)))
                    _tok.Next();
                stmt.NewColumnName = ExpectName();
                stmt.Action = AlterAction.RenameColumn;
            }
            else
            {
                var toT = _tok.Peek();
                if (toT.Type == TokenType.To || (toT.Type == TokenType.Id && string.Equals(toT.Value, "TO", StringComparison.OrdinalIgnoreCase)))
                    _tok.Next();
                stmt.NewTableName = ExpectName();
                stmt.Action = AlterAction.Rename;
            }
        }
        else if (pk.Type == TokenType.Add || (pk.Type == TokenType.Id && string.Equals(pk.Value, "ADD", StringComparison.OrdinalIgnoreCase)))
        {
            _tok.Next();
            var pk2 = _tok.Peek();
            if (pk2.Type == TokenType.Constraint || pk2.Type == TokenType.Check)
            {
                string? cname = null;
                if (pk2.Type == TokenType.Constraint)
                {
                    _tok.Next();
                    cname = ExpectName();
                    pk2 = _tok.Peek();
                }
                if (pk2.Type == TokenType.Check)
                {
                    _tok.Next();
                    _tok.Expect(TokenType.LParen);
                    stmt.AddCheckExpr = ParseExpr();
                    _tok.Expect(TokenType.RParen);
                    ConsumeOptionalConflictClause();
                    stmt.ConstraintName = cname;
                    stmt.Action = AlterAction.AddConstraintCheck;
                }
                else
                    throw new SatsaviParseException($"Expected CHECK after ADD CONSTRAINT", _tok.Peek().Pos);
            }
            else
            {
                if (pk2.Type == TokenType.Column || (pk2.Type == TokenType.Id && string.Equals(pk2.Value, "COLUMN", StringComparison.OrdinalIgnoreCase)))
                    _tok.Next();
                stmt.NewColumn = ParseColumnDef();
                stmt.Action = AlterAction.AddColumn;
            }
        }
        else if (pk.Type == TokenType.Drop)
        {
            _tok.Next();
            var pk2 = _tok.Peek();
            var pk2Val = pk2.Type == TokenType.Id ? pk2.Value.ToUpperInvariant() : "";
            if (pk2.Type == TokenType.Column || pk2Val == "COLUMN")
            {
                _tok.Next();
                stmt.DropColumnName = ExpectName();
                stmt.Action = AlterAction.DropColumn;
            }
            else if (pk2.Type == TokenType.Constraint)
            {
                _tok.Next();
                stmt.ConstraintName = ExpectName();
                stmt.Action = AlterAction.DropConstraint;
            }
            else
            {
                stmt.DropColumnName = ExpectName();
                stmt.Action = AlterAction.DropColumn;
            }
        }
        else if (pk.Type == TokenType.Alter)
        {
            _tok.Next();
            var pk2 = _tok.Peek();
            if (pk2.Type == TokenType.Column || (pk2.Type == TokenType.Id && string.Equals(pk2.Value, "COLUMN", StringComparison.OrdinalIgnoreCase)))
                _tok.Next();
            stmt.AlterColumnName = ExpectName();
            var pk3 = _tok.Peek();
            if (pk3.Type == TokenType.Drop)
            {
                _tok.Next();
                var pk4 = _tok.Peek();
                if (pk4.Type == TokenType.Not)
                {
                    _tok.Next();
                    _tok.Expect(TokenType.Null);
                    stmt.Action = AlterAction.AlterColumnDropNotNull;
                }
                else
                    throw new SatsaviParseException("Expected NOT NULL after ALTER COLUMN name DROP", pk4.Pos);
            }
            else if (pk3.Type == TokenType.Set)
            {
                _tok.Next();
                var pk4 = _tok.Peek();
                if (pk4.Type == TokenType.Not)
                {
                    _tok.Next();
                    _tok.Expect(TokenType.Null);
                    ConsumeOptionalConflictClause();
                    stmt.Action = AlterAction.AlterColumnSetNotNull;
                }
                else
                    throw new SatsaviParseException("Expected NOT NULL after ALTER COLUMN name SET", pk4.Pos);
            }
            else
                throw new SatsaviParseException("Expected DROP or SET after ALTER COLUMN name", pk3.Pos);
        }
        else
        {
            throw new SatsaviParseException($"Expected RENAME/ADD/DROP/ALTER after ALTER TABLE tablename", pk.Pos);
        }
        return stmt;
    }

    private void ConsumeOptionalConflictClause()
    {
        var pk = _tok.Peek();
        if (pk.Type == TokenType.On || (pk.Type == TokenType.Id && string.Equals(pk.Value, "ON", StringComparison.OrdinalIgnoreCase)))
        {
            _tok.Next();
            var pk2 = _tok.Peek();
            if (pk2.Type == TokenType.Id && string.Equals(pk2.Value, "CONFLICT", StringComparison.OrdinalIgnoreCase))
            {
                _tok.Next();
                _tok.Next();
            }
        }
    }

    private FkAction ParseFkActionKind()
    {
        var pk = _tok.Peek();
        if (pk.Type == TokenType.Id)
        {
            string v = pk.Value.ToUpperInvariant();
            if (v == "CASCADE") { _tok.Next(); return FkAction.Cascade; }
            if (v == "RESTRICT") { _tok.Next(); return FkAction.Restrict; }
            if (v == "NO") { _tok.Next(); if (_tok.Peek().Type == TokenType.Id) _tok.Next(); return FkAction.NoAction; }
            if (v == "SET")
            {
                _tok.Next();
                var pk2 = _tok.Peek();
                if (pk2.Type == TokenType.Null) { _tok.Next(); return FkAction.SetNull; }
                if (pk2.Type == TokenType.Default) { _tok.Next(); return FkAction.SetDefault; }
                return FkAction.SetNull;
            }
        }
        if (pk.Type == TokenType.Cascade) { _tok.Next(); return FkAction.Cascade; }
        if (pk.Type == TokenType.Restrict) { _tok.Next(); return FkAction.Restrict; }
        if (pk.Type == TokenType.No)
        {
            _tok.Next();
            if (_tok.Check(TokenType.Action) || _tok.Check(TokenType.Id)) _tok.Next();
            return FkAction.NoAction;
        }
        return FkAction.NoAction;
    }

    private bool ParseFkInitialConstraint()
    {
        var pk = _tok.Peek();
        if (pk.Type == TokenType.Id)
        {
            string v = pk.Value.ToUpperInvariant();
            if (v == "DEFERRED") { _tok.Next(); return true; }
            if (v == "IMMEDIATE") { _tok.Next(); return false; }
        }
        if (pk.Type == TokenType.Deferred) { _tok.Next(); return true; }
        if (pk.Type == TokenType.Immediate) { _tok.Next(); return false; }
        return false;
    }

    private ColumnDef ParseColumnDef()
    {
        var col = new ColumnDef { Name = ExpectName() };

        if (_tok.Check(TokenType.Id) && !IsConstraintKeyword(_tok.Peek()))
        {
            var typeParts = new System.Text.StringBuilder(ExpectName());

            while (_tok.Check(TokenType.Id) && !IsConstraintKeyword(_tok.Peek()))
                typeParts.Append(' ').Append(ExpectName());
            col.TypeName = typeParts.ToString();

            if (_tok.TryConsume(TokenType.LParen))
            {
                while (!_tok.Check(TokenType.RParen) && !_tok.Check(TokenType.Eof))
                    _tok.Next();
                _tok.Expect(TokenType.RParen);
            }
        }

        while (IsConstraintKeyword(_tok.Peek()))
        {
            ParseInlineConstraint(col);
        }

        if (_tok.TryConsume(TokenType.Generated))
        {
            _tok.TryConsume(TokenType.Always);
            _tok.Expect(TokenType.As);
            _tok.Expect(TokenType.LParen);
            col.GeneratedExpr = ParseExpr();
            _tok.Expect(TokenType.RParen);
            col.IsGenerated = true;
            if (_tok.TryConsume(TokenType.Stored))
                col.IsStored = true;
            else
                _tok.TryConsume(TokenType.Virtual2);
        }

        return col;
    }

    private bool IsConstraintKeyword(Token t) =>
        t.Type == TokenType.Primary || t.Type == TokenType.Not ||
        t.Type == TokenType.Unique || t.Type == TokenType.Check ||
        t.Type == TokenType.Default || t.Type == TokenType.Collate ||
        t.Type == TokenType.Constraint || t.Type == TokenType.References ||
        t.Type == TokenType.Autoincrement;

    private void ParseInlineConstraint(ColumnDef col)
    {
        var pk = _tok.Peek();

        if (_tok.TryConsume(TokenType.Constraint))
        {
            ExpectName();
            pk = _tok.Peek();
        }

        if (pk.Type == TokenType.Primary)
        {
            _tok.Next();
            _tok.Expect(TokenType.Key);
            col.PrimaryKey = true;
            if (_tok.TryConsume(TokenType.Asc)) { }
            else _tok.TryConsume(TokenType.Desc);
            col.PkConflict = TryConflictClause();
            if (_tok.TryConsume(TokenType.Autoincrement))
                col.Autoincrement = true;
        }
        else if (pk.Type == TokenType.Not)
        {
            _tok.Next();
            _tok.Expect(TokenType.Null);
            col.NotNull = true;
            TryConflictClause();
        }
        else if (pk.Type == TokenType.Unique)
        {
            _tok.Next();
            col.Unique = true;
            TryConflictClause();
        }
        else if (pk.Type == TokenType.Check)
        {
            _tok.Next();
            _tok.Expect(TokenType.LParen);
            col.CheckExpr = ParseExpr();
            _tok.Expect(TokenType.RParen);
        }
        else if (pk.Type == TokenType.Default)
        {
            _tok.Next();
            col.DefaultExpr = ParseDefaultExpr();
        }
        else if (pk.Type == TokenType.Collate)
        {
            _tok.Next();
            col.Collation = ExpectName();
        }
        else if (pk.Type == TokenType.References)
        {
            _tok.Next();
            col.FkTable = ExpectName();
            if (_tok.TryConsume(TokenType.LParen))
            {
                col.FkColumn = ExpectName();
                _tok.Expect(TokenType.RParen);
            }
            while (_tok.Check(TokenType.On))
            {
                _tok.Next();
                var actionPk = _tok.Peek();
                bool isDelete = actionPk.Type == TokenType.Id && string.Equals(actionPk.Value, "DELETE", StringComparison.OrdinalIgnoreCase);
                bool isUpdate = actionPk.Type == TokenType.Id && string.Equals(actionPk.Value, "UPDATE", StringComparison.OrdinalIgnoreCase);
                if (!isDelete && !isUpdate) break;
                _tok.Next();
                var action = ParseFkActionKind();
                if (isDelete) col.FkOnDelete = action;
                else col.FkOnUpdate = action;
            }
            if (_tok.Check(TokenType.Deferrable))
            {
                _tok.Next(); col.FkDeferrable = true;
                if (_tok.Check(TokenType.Initially)) { _tok.Next(); col.FkInitiallyDeferred = ParseFkInitialConstraint(); }
            }
            else if (_tok.Check(TokenType.Not))
            {
                var saved = _tok.Peek();
                _tok.Next();
                if (_tok.Check(TokenType.Deferrable))
                { _tok.Next(); col.FkDeferrable = false; }
            }
        }
        else if (pk.Type == TokenType.Autoincrement)
        {
            _tok.Next();
            col.Autoincrement = true;
        }
    }

    private Expr ParseDefaultExpr()
    {
        if (_tok.TryConsume(TokenType.LParen))
        {
            var e = ParseExpr();
            _tok.Expect(TokenType.RParen);
            return e;
        }
        return ParsePrimary();
    }

    private ConflictClause TryConflictClause()
    {
        if (_tok.Check(TokenType.On))
        {
            var pk = _tok.Peek();

            _tok.Next();
            if (_tok.Check(TokenType.Id) &&
                string.Equals(_tok.Peek().Value, "CONFLICT", StringComparison.OrdinalIgnoreCase))
            {
                _tok.Next();
                return ParseConflictKeyword();
            }
            if (_tok.Check(TokenType.Conflict))
            {
                _tok.Next();
                return ParseConflictKeyword();
            }
        }
        return ConflictClause.None;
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

    private TableConstraint ParseTableConstraint()
    {
        var tc = new TableConstraint();

        if (_tok.TryConsume(TokenType.Constraint))
            ExpectName();

        var pk = _tok.Peek();
        if (pk.Type == TokenType.Primary)
        {
            _tok.Next(); _tok.Expect(TokenType.Key);
            tc.Type = TableConstraint.Kind.PrimaryKey;
            _tok.Expect(TokenType.LParen);
            do { tc.Columns.Add(ExpectName()); _tok.TryConsume(TokenType.Asc); _tok.TryConsume(TokenType.Desc); }
            while (_tok.TryConsume(TokenType.Comma));
            _tok.Expect(TokenType.RParen);
        }
        else if (pk.Type == TokenType.Unique)
        {
            _tok.Next();
            tc.Type = TableConstraint.Kind.Unique;
            _tok.Expect(TokenType.LParen);
            do { tc.Columns.Add(ExpectName()); _tok.TryConsume(TokenType.Asc); _tok.TryConsume(TokenType.Desc); }
            while (_tok.TryConsume(TokenType.Comma));
            _tok.Expect(TokenType.RParen);
        }
        else if (pk.Type == TokenType.Check)
        {
            _tok.Next();
            tc.Type = TableConstraint.Kind.Check;
            _tok.Expect(TokenType.LParen);
            tc.CheckExpr = ParseExpr();
            _tok.Expect(TokenType.RParen);
        }
        else if (pk.Type == TokenType.Foreign)
        {
            _tok.Next(); _tok.Expect(TokenType.Key);
            tc.Type = TableConstraint.Kind.ForeignKey;
            _tok.Expect(TokenType.LParen);
            do { tc.Columns.Add(ExpectName()); } while (_tok.TryConsume(TokenType.Comma));
            _tok.Expect(TokenType.RParen);
            _tok.Expect(TokenType.References);
            tc.FkTable = ExpectName();
            if (_tok.TryConsume(TokenType.LParen))
            {
                tc.FkColumns = new List<string>();
                do { tc.FkColumns.Add(ExpectName()); } while (_tok.TryConsume(TokenType.Comma));
                _tok.Expect(TokenType.RParen);
            }
            while (_tok.Check(TokenType.On))
            {
                _tok.Next();
                var actionPk = _tok.Peek();
                bool isDelete = actionPk.Type == TokenType.Id && string.Equals(actionPk.Value, "DELETE", StringComparison.OrdinalIgnoreCase);
                bool isUpdate = actionPk.Type == TokenType.Id && string.Equals(actionPk.Value, "UPDATE", StringComparison.OrdinalIgnoreCase);
                if (!isDelete && !isUpdate) break;
                _tok.Next();
                var action = ParseFkActionKind();
                if (isDelete) tc.FkOnDelete = action;
                else tc.FkOnUpdate = action;
            }
            if (_tok.Check(TokenType.Deferrable))
            {
                _tok.Next(); tc.FkDeferrable = true;
                if (_tok.Check(TokenType.Initially)) { _tok.Next(); tc.FkInitiallyDeferred = ParseFkInitialConstraint(); }
            }
            else if (_tok.Check(TokenType.Not))
            {
                _tok.Next();
                if (_tok.Check(TokenType.Deferrable))
                { _tok.Next(); tc.FkDeferrable = false; }
            }
        }

        return tc;
    }

    public Expr ParseExpr() => ParseBinaryExpr(0);

    private Expr ParseBinaryExpr(int minPrec)
    {
        var lhs = ParseUnary();

        while (true)
        {
            var (op, prec, rightAssoc) = GetBinaryOp(_tok.Peek());
            if (op == null || prec < minPrec) break;

            _tok.Next();

            bool negated = false;

            if (op == "NOT")
            {

                var pk2 = _tok.Peek();
                if (pk2.Type == TokenType.In)
                {
                    _tok.Next();
                    lhs = ParseIn(lhs, negated: true);
                    continue;
                }
                else if (pk2.Type == TokenType.Like)
                {
                    _tok.Next();
                    lhs = ParseLikeGlob(lhs, "LIKE", negated: true);
                    continue;
                }
                else if (pk2.Type == TokenType.Glob)
                {
                    _tok.Next();
                    lhs = ParseLikeGlob(lhs, "GLOB", negated: true);
                    continue;
                }
                else if (pk2.Type == TokenType.Between)
                {
                    _tok.Next();
                    lhs = ParseBetween(lhs, negated: true);
                    continue;
                }
                else if (pk2.Type == TokenType.Regexp)
                {
                    _tok.Next();
                    lhs = ParseLikeGlob(lhs, "REGEXP", negated: true);
                    continue;
                }
                break;
            }

            if (op == "IN")
            {
                lhs = ParseIn(lhs, negated: false);
                continue;
            }
            if (op == "BETWEEN")
            {
                lhs = ParseBetween(lhs, negated: false);
                continue;
            }
            if (op == "LIKE")
            {
                lhs = ParseLikeGlob(lhs, "LIKE", negated: false);
                continue;
            }
            if (op == "GLOB")
            {
                lhs = ParseLikeGlob(lhs, "GLOB", negated: false);
                continue;
            }
            if (op == "REGEXP")
            {
                lhs = ParseLikeGlob(lhs, "REGEXP", negated: false);
                continue;
            }
            if (op == "IS")
            {
                bool notIs = _tok.TryConsume(TokenType.Not);
                if (_tok.Check(TokenType.Null))
                {
                    _tok.Next();
                    lhs = new Expr { Kind = notIs ? ExprKind.IsNotNull : ExprKind.IsNull, Args = new List<Expr> { lhs } };
                }
                else if (_tok.Check(TokenType.Distinct))
                {

                    _tok.Next();
                    _tok.Expect(TokenType.From);
                    var rhs = ParseBinaryExpr(prec + (rightAssoc ? 0 : 1));

                    lhs = new Expr
                    {
                        Kind = ExprKind.Binary,
                        Name = notIs ? "IS" : "IS NOT",
                        Args = new List<Expr> { lhs, rhs }
                    };
                }
                else
                {
                    var rhs = ParseBinaryExpr(prec + (rightAssoc ? 0 : 1));
                    lhs = new Expr
                    {
                        Kind = ExprKind.Binary,
                        Name = notIs ? "IS NOT" : "IS",
                        Args = new List<Expr> { lhs, rhs }
                    };
                }
                continue;
            }
            if (op == "ISNULL")
            {
                lhs = new Expr { Kind = ExprKind.IsNull, Args = new List<Expr> { lhs } };
                continue;
            }
            if (op == "NOTNULL")
            {
                lhs = new Expr { Kind = ExprKind.IsNotNull, Args = new List<Expr> { lhs } };
                continue;
            }

            var rhs2 = ParseBinaryExpr(prec + (rightAssoc ? 0 : 1));
            lhs = new Expr
            {
                Kind = ExprKind.Binary,
                Name = op,
                Args = new List<Expr> { lhs, rhs2 },
            };
        }

        return lhs;
    }

    private static (string? op, int prec, bool ra) GetBinaryOp(Token t)
    {
        return t.Type switch
        {
            TokenType.Or => ("OR", 1, false),
            TokenType.And => ("AND", 2, false),
            TokenType.Not => ("NOT", 3, false),
            TokenType.In => ("IN", 4, false),
            TokenType.Like => ("LIKE", 4, false),
            TokenType.Glob => ("GLOB", 4, false),
            TokenType.Regexp => ("REGEXP", 4, false),
            TokenType.Between => ("BETWEEN", 4, false),
            TokenType.Is => ("IS", 4, false),
            TokenType.Isnull => ("ISNULL", 4, false),
            TokenType.Notnull => ("NOTNULL", 4, false),
            TokenType.Eq => ("=", 5, false),
            TokenType.EqEq => ("=", 5, false),
            TokenType.Ne => ("!=", 5, false),
            TokenType.LtGt => ("!=", 5, false),
            TokenType.Lt => ("<", 5, false),
            TokenType.Le => ("<=", 5, false),
            TokenType.Gt => (">", 5, false),
            TokenType.Ge => (">=", 5, false),
            TokenType.Ampersand => ("&", 6, false),
            TokenType.Pipe => ("|", 6, false),
            TokenType.Caret => ("^", 6, false),
            TokenType.LShift => ("<<", 7, false),
            TokenType.RShift => (">>", 7, false),
            TokenType.Plus => ("+", 8, false),
            TokenType.Minus => ("-", 8, false),
            TokenType.Star => ("*", 9, false),
            TokenType.Slash => ("/", 9, false),
            TokenType.Percent => ("%", 9, false),
            TokenType.PipePipe => ("||", 10, false),
            TokenType.Arrow => ("->", 11, false),
            TokenType.ArrowArrow => ("->>", 11, false),
            TokenType.Match => ("MATCH", 4, false),
            _ => (null, 0, false),
        };
    }

    private Expr ParseUnary()
    {
        var pk = _tok.Peek();
        if (pk.Type == TokenType.Not)
        {
            _tok.Next();
            var operand = ParseUnary();
            return new Expr { Kind = ExprKind.Unary, Name = "NOT", Args = new List<Expr> { operand } };
        }
        if (pk.Type == TokenType.Minus)
        {
            _tok.Next();
            var operand = ParseUnary();
            return new Expr { Kind = ExprKind.Unary, Name = "-", Args = new List<Expr> { operand } };
        }
        if (pk.Type == TokenType.Plus)
        {
            _tok.Next();
            return ParseUnary();
        }
        if (pk.Type == TokenType.Tilde)
        {
            _tok.Next();
            var operand = ParseUnary();
            return new Expr { Kind = ExprKind.Unary, Name = "~", Args = new List<Expr> { operand } };
        }
        return ParsePostfix();
    }

    private Expr ParsePostfix()
    {
        var e = ParsePrimary();

        while (true)
        {
            if (_tok.TryConsume(TokenType.Isnull))
            {
                e = new Expr { Kind = ExprKind.IsNull, Args = new List<Expr> { e } };
                continue;
            }
            if (_tok.TryConsume(TokenType.Notnull))
            {
                e = new Expr { Kind = ExprKind.IsNotNull, Args = new List<Expr> { e } };
                continue;
            }
            if (_tok.TryConsume(TokenType.Collate))
            {
                e.Collation = ExpectName();
                continue;
            }
            break;
        }
        return e;
    }

    private Expr ParsePrimary()
    {
        var t = _tok.Peek();

        if (t.Type == TokenType.Null) { _tok.Next(); return new Expr { Kind = ExprKind.Lit_Null }; }

        if (t.Type == TokenType.CurrentDate) { _tok.Next(); return new Expr { Kind = ExprKind.Function, Name = "current_date", Args = new List<Expr>() }; }
        if (t.Type == TokenType.CurrentTime) { _tok.Next(); return new Expr { Kind = ExprKind.Function, Name = "current_time", Args = new List<Expr>() }; }
        if (t.Type == TokenType.CurrentTimestamp) { _tok.Next(); return new Expr { Kind = ExprKind.Function, Name = "current_timestamp", Args = new List<Expr>() }; }

        if (t.Type == TokenType.True2) { _tok.Next(); return new Expr { Kind = ExprKind.Lit_Int, IntVal = 1 }; }
        if (t.Type == TokenType.False2) { _tok.Next(); return new Expr { Kind = ExprKind.Lit_Int, IntVal = 0 }; }

        if (t.Type == TokenType.Integer)
        {
            _tok.Next();
            string raw = t.Value.Replace("_", "");
            long v;
            if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("0X", StringComparison.OrdinalIgnoreCase))
                v = Convert.ToInt64(raw, 16);
            else
                v = long.TryParse(raw, out var iv) ? iv : 0;
            return new Expr { Kind = ExprKind.Lit_Int, IntVal = v };
        }

        if (t.Type == TokenType.Float)
        {
            _tok.Next();
            string raw = t.Value.Replace("_", "");
            double v = double.TryParse(raw, System.Globalization.NumberStyles.Float,
                                        System.Globalization.CultureInfo.InvariantCulture, out var fv) ? fv : 0.0;
            return new Expr { Kind = ExprKind.Lit_Float, FloatVal = v };
        }

        if (t.Type == TokenType.String)
        {
            _tok.Next();
            return new Expr { Kind = ExprKind.Lit_String, StrVal = t.Value };
        }

        if (t.Type == TokenType.Blob)
        {
            _tok.Next();
            return new Expr { Kind = ExprKind.Lit_Blob, StrVal = t.Value };
        }

        if (t.Type == TokenType.Variable)
        {
            _tok.Next();
            if (t.Value.StartsWith('?'))
            {
                _varCounter++;
                int num = t.Value.Length > 1 && int.TryParse(t.Value[1..], out int n) ? n : _varCounter;
                return new Expr { Kind = ExprKind.Variable, VarNumber = num };
            }
            return new Expr { Kind = ExprKind.Variable, VarName = t.Value, VarNumber = ++_varCounter };
        }

        if (t.Type == TokenType.Cast)
        {
            _tok.Next();
            _tok.Expect(TokenType.LParen);
            var inner = ParseExpr();
            _tok.Expect(TokenType.As);
            string typeName = ExpectName();
            if (_tok.TryConsume(TokenType.LParen)) { while (!_tok.Check(TokenType.RParen)) _tok.Next(); _tok.Expect(TokenType.RParen); }
            _tok.Expect(TokenType.RParen);
            return new Expr { Kind = ExprKind.Cast, CastType = typeName, Args = new List<Expr> { inner } };
        }

        if (t.Type == TokenType.Case)
            return ParseCase();

        if (t.Type == TokenType.Exists)
        {
            _tok.Next();
            _tok.Expect(TokenType.LParen);
            var sub = ParseSelect();
            _tok.Expect(TokenType.RParen);
            return new Expr { Kind = ExprKind.Exists, SubSelect = sub };
        }

        if (t.Type == TokenType.Not)
        {
            _tok.Next();
            if (_tok.TryConsume(TokenType.Exists))
            {
                _tok.Expect(TokenType.LParen);
                var sub = ParseSelect();
                _tok.Expect(TokenType.RParen);
                return new Expr { Kind = ExprKind.Exists, SubSelect = sub, Negated = true };
            }

            var operand = ParseUnary();
            return new Expr { Kind = ExprKind.Unary, Name = "NOT", Args = new List<Expr> { operand } };
        }

        if (t.Type == TokenType.LParen)
        {
            _tok.Next();
            if (_tok.Check(TokenType.Select))
            {
                var sub = ParseSelect();
                _tok.Expect(TokenType.RParen);
                return new Expr { Kind = ExprKind.Subquery, SubSelect = sub };
            }
            var e = ParseExpr();
            _tok.Expect(TokenType.RParen);
            return e;
        }

        if (t.Type == TokenType.Star)
        {
            _tok.Next();
            return new Expr { Kind = ExprKind.Star };
        }

        if (t.Type == TokenType.Raise)
        {
            _tok.Next(); _tok.Expect(TokenType.LParen);
            var raiseHow = RaiseType.Abort;
            var raiseT = _tok.Peek();
            if (raiseT.Type == TokenType.Abort || (raiseT.Type == TokenType.Id && string.Equals(raiseT.Value, "ABORT", StringComparison.OrdinalIgnoreCase))) { _tok.Next(); raiseHow = RaiseType.Abort; }
            else if (raiseT.Type == TokenType.Fail || (raiseT.Type == TokenType.Id && string.Equals(raiseT.Value, "FAIL", StringComparison.OrdinalIgnoreCase))) { _tok.Next(); raiseHow = RaiseType.Fail; }
            else if (raiseT.Type == TokenType.Ignore || (raiseT.Type == TokenType.Id && string.Equals(raiseT.Value, "IGNORE", StringComparison.OrdinalIgnoreCase))) { _tok.Next(); raiseHow = RaiseType.Ignore; }
            else if (raiseT.Type == TokenType.Rollback2 || (raiseT.Type == TokenType.Id && string.Equals(raiseT.Value, "ROLLBACK", StringComparison.OrdinalIgnoreCase))) { _tok.Next(); raiseHow = RaiseType.Rollback; }
            string? raiseMsg = null;
            if (_tok.TryConsume(TokenType.Comma))
            {
                var msgTok = _tok.Peek();
                if (msgTok.Type == TokenType.String) { _tok.Next(); raiseMsg = msgTok.Value; }
                else if (msgTok.Type == TokenType.Id) { _tok.Next(); raiseMsg = msgTok.Value; }
            }
            _tok.Expect(TokenType.RParen);
            return new Expr { Kind = ExprKind.Raise, RaiseHow = raiseHow, StrVal = raiseMsg };
        }

        if (t.Type == TokenType.Id || IsKeywordUsedAsId(t.Type))
        {
            _tok.Next();
            string name = t.Value;

            if (_tok.TryConsume(TokenType.Dot))
            {
                if (_tok.Check(TokenType.Star))
                {
                    _tok.Next();
                    return new Expr { Kind = ExprKind.Star, TableName = name };
                }
                string colName = ExpectName();
                if (_tok.TryConsume(TokenType.Dot))
                {

                    string actualCol = ExpectName();
                    return new Expr { Kind = ExprKind.Column, TableName = colName, Name = actualCol };
                }
                return new Expr { Kind = ExprKind.Column, TableName = name, Name = colName };
            }

            if (_tok.TryConsume(TokenType.LParen))
            {
                bool distinct = _tok.TryConsume(TokenType.Distinct);
                var args = new List<Expr>();
                if (!_tok.Check(TokenType.RParen))
                {
                    if (_tok.Check(TokenType.Star))
                    {
                        _tok.Next();
                        args.Add(new Expr { Kind = ExprKind.Star });
                    }
                    else
                    {
                        args = ParseExprList();
                    }
                }
                _tok.Expect(TokenType.RParen);

                Expr? filterExpr = null;
                if (_tok.Check(TokenType.Filter))
                {
                    _tok.Next();
                    _tok.Expect(TokenType.LParen);
                    _tok.Expect(TokenType.Where);
                    filterExpr = ParseExpr();
                    _tok.Expect(TokenType.RParen);
                }

                WindowSpec? over = null;
                if (_tok.TryConsume(TokenType.Over))
                {
                    if (_tok.Check(TokenType.LParen))
                    {
                        _tok.Expect(TokenType.LParen);
                        over = ParseWindowSpecBody();
                        _tok.Expect(TokenType.RParen);
                    }
                    else
                    {
                        string wrefName = ExpectName();
                        over = new WindowSpec { WindowName = wrefName };
                    }
                }
                return new Expr { Kind = ExprKind.Function, Name = name.ToUpperInvariant(), Args = args, Distinct = distinct, Over = over, Filter = filterExpr };
            }

            if (string.Equals(name, "rowid", StringComparison.OrdinalIgnoreCase))
                return new Expr { Kind = ExprKind.Rowid };

            return new Expr { Kind = ExprKind.Column, Name = name };
        }

        throw new SatsaviParseException($"Unexpected token {t.Type} ('{t.Value}') in expression", t.Pos);
    }

    private Expr ParseCase()
    {
        _tok.Expect(TokenType.Case);
        var args = new List<Expr>();
        Expr? caseVal = null;

        if (!_tok.Check(TokenType.When))
            caseVal = ParseExpr();

        while (_tok.TryConsume(TokenType.When))
        {
            args.Add(ParseExpr());
            _tok.Expect(TokenType.Then);
            args.Add(ParseExpr());
        }

        Expr? elseExpr = null;
        if (_tok.TryConsume(TokenType.Else))
            elseExpr = ParseExpr();

        _tok.Expect(TokenType.End);

        if (elseExpr != null) args.Add(elseExpr);

        return new Expr { Kind = ExprKind.Case, Args = args, LeftExpr = caseVal };
    }

    private Expr ParseIn(Expr lhs, bool negated)
    {
        _tok.Expect(TokenType.LParen);
        if (_tok.Check(TokenType.Select))
        {
            var sub = ParseSelect();
            _tok.Expect(TokenType.RParen);
            return new Expr { Kind = ExprKind.In_Select, Args = new List<Expr> { lhs }, SubSelect = sub, Negated = negated };
        }
        if (_tok.Check(TokenType.RParen))
        {
            _tok.Next();
            return new Expr { Kind = ExprKind.In_List, Args = new List<Expr> { lhs }, Negated = negated };
        }
        var list = ParseExprList();
        _tok.Expect(TokenType.RParen);
        list.Insert(0, lhs);
        return new Expr { Kind = ExprKind.In_List, Args = list, Negated = negated };
    }

    private Expr ParseBetween(Expr lhs, bool negated)
    {
        var lo = ParseBinaryExpr(9);
        _tok.Expect(TokenType.And);
        var hi = ParseBinaryExpr(9);
        return new Expr { Kind = ExprKind.Between, Args = new List<Expr> { lhs, lo, hi }, Negated = negated };
    }

    private Expr ParseLikeGlob(Expr lhs, string kind, bool negated)
    {
        var rhs = ParseBinaryExpr(5);
        Expr? escape = null;
        if (_tok.Check(TokenType.Escape) ||
            (_tok.Check(TokenType.Id) && string.Equals(_tok.Peek().Value, "ESCAPE", StringComparison.OrdinalIgnoreCase)))
        {
            _tok.Next();
            escape = ParsePrimary();
        }
        var args = escape != null
            ? new List<Expr> { lhs, rhs, escape }
            : new List<Expr> { lhs, rhs };
        var ek = kind switch { "LIKE" => ExprKind.Like, "GLOB" => ExprKind.Glob, _ => ExprKind.Regexp };
        return new Expr { Kind = ek, Args = args, Negated = negated };
    }

    public List<Expr> ParseExprList()
    {
        var list = new List<Expr> { ParseExpr() };
        while (_tok.TryConsume(TokenType.Comma))
            list.Add(ParseExpr());
        return list;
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

    private static bool IsKeywordUsedAsId(TokenType t) =>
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

