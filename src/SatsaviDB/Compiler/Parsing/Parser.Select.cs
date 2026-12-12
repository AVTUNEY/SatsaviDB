using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed partial class Parser
{
    internal Select ParseSelect()
    {
        if (!_tok.Check(TokenType.With))
            return ParseCompoundSelect();

        List<CteDefinition> ctes = ParseCommonTables();
        Select select = ParseCompoundSelect();
        select.Ctes = ctes;
        return select;
    }

    private List<CteDefinition> ParseCommonTables()
    {
        _tok.Expect(TokenType.With);
        _tok.TryConsume(TokenType.Recursive);
        _sawCte = true;
        var ctes = new List<CteDefinition>();
        do
        {
            var cte = new CteDefinition { Name = ExpectName() };
            if (_tok.TryConsume(TokenType.LParen))
            {
                cte.ColumnNames = new List<string>();
                do
                    cte.ColumnNames.Add(ExpectName());
                while (_tok.TryConsume(TokenType.Comma));
                CheckColumnCount(cte.ColumnNames.Count);
                _tok.Expect(TokenType.RParen);
            }

            _tok.Expect(TokenType.As);
            if (_tok.TryConsume(TokenType.Not))
                _tok.Expect(TokenType.Materialized);
            else
                _tok.TryConsume(TokenType.Materialized);
            _tok.Expect(TokenType.LParen);
            cte.Body = ParseSelect();
            _tok.Expect(TokenType.RParen);
            ctes.Add(cte);
        }
        while (_tok.TryConsume(TokenType.Comma));
        return ctes;
    }

    private bool AtSelectStart()
        => _tok.Check(TokenType.Select) || _tok.Check(TokenType.With) ||
           (_tok.Check(TokenType.Values) && _tok.LookAhead(1)?.Type == TokenType.LParen);

    private Select ParseCompoundSelect(Select? first = null)
    {
        var sel = first ?? ParseSimpleSelect();
        int termCount = 1;

        while (true)
        {
            var pk = _tok.Peek();
            if (pk.Type != TokenType.Id && pk.Type != TokenType.Union &&
                pk.Type != TokenType.Intersect && pk.Type != TokenType.Except) break;

            CompoundOp op;
            if (pk.Type == TokenType.Union || SqlIdentifier.Equals(pk.Value, "UNION"))
            {
                _tok.Next();
                op = _tok.TryConsume(TokenType.All) ? CompoundOp.UnionAll : CompoundOp.Union;
            }
            else if (pk.Type == TokenType.Intersect || SqlIdentifier.Equals(pk.Value, "INTERSECT"))
            {
                _tok.Next();
                op = CompoundOp.Intersect;
            }
            else if (pk.Type == TokenType.Except || SqlIdentifier.Equals(pk.Value, "EXCEPT"))
            {
                _tok.Next();
                op = CompoundOp.Except;
            }
            else break;

            if (++termCount > _limits.MaxCompoundSelect)
                throw LimitExceeded($"Compound SELECT exceeds the maximum of {_limits.MaxCompoundSelect} terms.", pk.Pos);

            var right = ParseSimpleSelect();
            right.CompoundOp = op;
            right.Prior = sel;
            sel = right;
        }

        NullsOrdering.Expand(sel);
        return sel;
    }

    private Select ParseSimpleSelect()
    {
        var sel = new Select();

        if (_tok.Check(TokenType.Values))
        {
            _tok.Next();
            return SelectFromValues(ParseValuesRows());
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
            CheckColumnCount(sel.GroupBy.Count);
        }

        if (_tok.TryConsume(TokenType.Having))
            sel.Having = ParseExpr();

        ParseWindowDefinitions(sel);

        if (_tok.Check(TokenType.Order))
        {
            _tok.Next();
            _tok.Expect(TokenType.By);
            sel.OrderBy = ParseOrderByList();
            CheckColumnCount(sel.OrderBy.Count);
        }

        if (_tok.TryConsume(TokenType.Limit))
        {
            (sel.Limit, sel.Offset) = ParseLimitAndOffset();
            if (_tok.TryConsume(TokenType.With))
            {
                _tok.Expect(TokenType.Ties);
                sel.WithTies = true;
            }
        }
        else if (_tok.Peek().Type == TokenType.Id &&
                 SqlIdentifier.Equals(_tok.Peek().Value, "fetch"))
        {
            _tok.Next();
            _tok.TryConsume(TokenType.First);
            if (!_tok.Check(TokenType.First)) _tok.TryConsume(TokenType.Id);
            sel.Limit = ParseExpr();
            _tok.TryConsume(TokenType.Rows);
            if (!_tok.Check(TokenType.Rows)) _tok.TryConsume(TokenType.Row2);
            if (_tok.TryConsume(TokenType.With))
            {
                _tok.Expect(TokenType.Ties);
                sel.WithTies = true;
            }
            else
            {
                var pk2 = _tok.Peek();
                if (pk2.Type == TokenType.Id &&
                    SqlIdentifier.Equals(pk2.Value, "only"))
                    _tok.Next();
            }
        }

        ParseWindowDefinitions(sel);

        return sel;
    }

    private List<List<Expr>> ParseValuesRows()
    {
        var rows = new List<List<Expr>>();
        do
        {
            int start = _tok.Expect(TokenType.LParen).Pos;
            List<Expr> row = ParseExprList();
            CheckColumnCount(row.Count);
            _tok.Expect(TokenType.RParen);
            if (rows.Count > 0 && rows[0].Count != row.Count)
                throw new SatsaviParseException("all VALUES must have the same number of terms", start);
            rows.Add(row);
        } while (_tok.TryConsume(TokenType.Comma));
        return rows;
    }

    private static Select SelectFromValues(List<List<Expr>> rows)
    {
        var select = new Select();
        if (rows.Count > 1)
        {
            select.Columns.Add(new ResultColumn { IsStar = true });
            select.From.Add(new FromItem { ValuesList = rows });
            return select;
        }

        for (int i = 0; i < rows[0].Count; i++)
            select.Columns.Add(new ResultColumn { Expression = rows[0][i], Alias = $"column{i + 1}" });
        return select;
    }

    private (Expr Limit, Expr? Offset) ParseLimitAndOffset()
    {
        var first = ParseExpr();
        if (_tok.TryConsume(TokenType.Offset))
            return (first, ParseExpr());
        if (_tok.TryConsume(TokenType.Comma))
            return (ParseExpr(), first);
        return (first, null);
    }

    private void ParseWindowDefinitions(Select sel)
    {
        if (!_tok.Check(TokenType.Window))
            return;

        _tok.Next();
        sel.WindowDefs ??= new List<(string Name, WindowSpec Spec)>(4);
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

    private List<ResultColumn> ParseResultColumns()
    {
        var cols = new List<ResultColumn>(8);
        do
        {
            cols.Add(ParseResultColumn());
            CheckColumnCount(cols.Count);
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

        int start = _tok.Peek().Pos;
        var expr = ParseExpr();
        string? sourceName = expr.Kind is ExprKind.Column or ExprKind.Star && expr.Collation == null
            ? null
            : SourceTextUntilCurrentToken(start);

        string? alias = null;
        if (_tok.TryConsume(TokenType.As))
            alias = ExpectName();
        else if (_tok.Check(TokenType.Id))
            alias = _tok.Next().Value;

        return new ResultColumn { Expression = expr, Alias = alias, SourceName = sourceName };
    }

    private List<FromItem> ParseFrom()
    {
        var items = new List<FromItem>(2);
        AddFromItem(items, ParseFromItem());
        while (true)
        {
            var pk = _tok.Peek();

            if (_tok.TryConsume(TokenType.Comma))
            {
                AddFromItem(items, ParseFromItem());
                CheckColumnCount(items.Count);
                continue;
            }

            if (IsJoinKeyword(pk.Type))
            {
                AddFromItem(items, ParseFromItem(parseJoin: true));
                CheckColumnCount(items.Count);
                continue;
            }
            break;
        }
        return items;
    }

    private static void AddFromItem(List<FromItem> items, FromItem item)
    {
        if (item.JoinedItems is not { } joined)
        {
            items.Add(item);
            return;
        }

        const JoinType nestingJoins = JoinType.Left | JoinType.Right | JoinType.Full | JoinType.Outer | JoinType.Natural;
        bool mergesIntoOuterJoin = items.Count > 0 &&
            (item.JoinUsing != null || (item.Join & nestingJoins) != 0 ||
             joined.Exists(static inner => (inner.Join & nestingJoins) != 0 || inner.JoinUsing != null));
        if (mergesIntoOuterJoin || item.Alias != null)
            throw new SatsaviParseException("this form of parenthesized join is not supported; use a subquery instead");

        if (items.Count > 0)
            joined[0].Join = item.Join;
        FromItem last = joined[^1];
        if (item.JoinOn != null)
        {
            last.JoinOn = last.JoinOn == null ? item.JoinOn : Binary("AND", last.JoinOn, item.JoinOn);
            if (last.Join == JoinType.None)
                last.Join = JoinType.Inner;
        }

        items.AddRange(joined);
    }

    private bool IsJoinKeyword(TokenType t) =>
        t == TokenType.Join || t == TokenType.Left || t == TokenType.Right ||
        t == TokenType.Inner || t == TokenType.Cross || t == TokenType.Natural ||
        t == TokenType.Outer || t == TokenType.Full;

    private static bool IsCompoundKeyword(TokenType t) =>
        t == TokenType.Union || t == TokenType.Intersect || t == TokenType.Except;
    private static bool IsCompoundKeyword(string value) =>
        SqlIdentifier.Equals(value, "UNION") ||
        SqlIdentifier.Equals(value, "INTERSECT") ||
        SqlIdentifier.Equals(value, "EXCEPT");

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
            if (_tok.TryConsume(TokenType.Values))
            {
                List<List<Expr>> rows = ParseValuesRows();
                if (_tok.Check(TokenType.RParen))
                    item.ValuesList = rows;
                else
                    item.SubSelect = ParseCompoundSelect(SelectFromValues(rows));
                _tok.Expect(TokenType.RParen);
            }
            else if (_tok.Check(TokenType.Select) || _tok.Check(TokenType.With))
            {
                item.SubSelect = ParseSelect();
                _tok.Expect(TokenType.RParen);
            }
            else
            {
                item.JoinedItems = ParseFrom();
                _tok.Expect(TokenType.RParen);
            }
        }
        else if (_tok.TryConsume(TokenType.Values))
        {
            item.ValuesList = ParseValuesRows();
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
                    CheckFunctionArgCount(item.FuncArgs.Count);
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
                CheckColumnCount(item.ValuesColumns.Count);
                _tok.Expect(TokenType.RParen);
            }
        }
        else if (_tok.Check(TokenType.Id) && !IsCompoundKeyword(_tok.Peek().Type) && !IsCompoundKeyword(_tok.Peek().Value))
            item.Alias = _tok.Next().Value;

        ParseIndexHint(item);

        if (_tok.TryConsume(TokenType.On))
            item.JoinOn = ParseExpr();
        else if (_tok.TryConsume(TokenType.Using))
        {
            _tok.Expect(TokenType.LParen);
            item.JoinUsing = new List<string>(4);
            do { item.JoinUsing.Add(ExpectName()); }
            while (_tok.TryConsume(TokenType.Comma));
            CheckColumnCount(item.JoinUsing.Count);
            _tok.Expect(TokenType.RParen);
        }

        return item;
    }

    private void ParseIndexHint(FromItem item)
    {
        if (_tok.TryConsume(TokenType.Indexed))
        {
            _tok.Expect(TokenType.By);
            item.IndexedBy = ExpectName();
            return;
        }

        var next = _tok.LookAhead(1);
        if (_tok.Check(TokenType.Not) && next.HasValue && next.Value.Type == TokenType.Indexed)
        {
            _tok.Next();
            _tok.Next();
        }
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
                if (_tok.TryConsume(TokenType.Last2))
                {
                    item.NullsLast = !item.Desc;
                }
                else
                {
                    _tok.Expect(TokenType.First);
                    item.NullsFirst = item.Desc;
                }
            }
            list.Add(item);
        } while (_tok.TryConsume(TokenType.Comma));
        return list;
    }

    private WindowSpec ParseWindowSpecBody()
    {
        var spec = new WindowSpec();
        if ((_tok.Check(TokenType.Id) || IsKeywordUsedAsId(_tok.Peek().Type)) &&
            !_tok.Check(TokenType.Partition) && !_tok.Check(TokenType.Order) && !AtFrameStart())
            spec.WindowName = _tok.Next().Value;

        if (_tok.TryConsume(TokenType.Partition))
        {
            _tok.Expect(TokenType.By);
            spec.PartitionBy = ParseExprList();
            CheckColumnCount(spec.PartitionBy.Count);
        }

        if (_tok.TryConsume(TokenType.Order))
        {
            _tok.Expect(TokenType.By);
            spec.OrderBy = ParseOrderByList();
            CheckColumnCount(spec.OrderBy.Count);
        }

        if (AtFrameStart())
            ParseWindowFrame(spec);
        return spec;
    }

    private bool AtFrameStart()
        => _tok.Check(TokenType.Rows) || _tok.Check(TokenType.Range) || _tok.Check(TokenType.Groups);

    private void ParseWindowFrame(WindowSpec spec)
    {
        Token unit = _tok.Next();
        spec.HasExplicitFrame = true;
        spec.FrameType = unit.Type switch
        {
            TokenType.Rows => WindowFrameType.Rows,
            TokenType.Groups => WindowFrameType.Groups,
            _ => WindowFrameType.Range,
        };

        if (_tok.TryConsume(TokenType.Between))
        {
            (spec.FrameStart, spec.FrameStartOffset) = ParseFrameBound(isEnd: false);
            _tok.Expect(TokenType.And);
            (spec.FrameEnd, spec.FrameEndOffset) = ParseFrameBound(isEnd: true);
        }
        else
        {
            (spec.FrameStart, spec.FrameStartOffset) = ParseFrameBound(isEnd: false);
            spec.FrameEnd = WindowFrameBound.CurrentRow;
        }

        if ((spec.FrameStart == WindowFrameBound.CurrentRow && spec.FrameEnd == WindowFrameBound.Preceding) ||
            (spec.FrameStart == WindowFrameBound.Following &&
             spec.FrameEnd is WindowFrameBound.Preceding or WindowFrameBound.CurrentRow))
            throw new SatsaviParseException("unsupported frame specification", unit.Pos);

        if (_tok.TryConsume(TokenType.Exclude))
            spec.Exclusion = ParseFrameExclusion();
    }

    private WindowFrameExclusion ParseFrameExclusion()
    {
        Token kind = _tok.Next();
        switch (kind.Type)
        {
            case TokenType.No:
                _tok.Expect(TokenType.Others);
                return WindowFrameExclusion.NoOthers;
            case TokenType.Current:
                ExpectRowKeyword();
                return WindowFrameExclusion.CurrentRow;
            case TokenType.Group:
                return WindowFrameExclusion.Group;
            case TokenType.Ties:
                return WindowFrameExclusion.Ties;
            default:
                throw new SatsaviParseException($"near \"{kind.Value}\": syntax error", kind.Pos);
        }
    }

    private void ExpectRowKeyword()
    {
        Token row = _tok.Next();
        if (row.Type != TokenType.Row2 && !SqlIdentifier.Equals(row.Value, "ROW"))
            throw new SatsaviParseException($"near \"{row.Value}\": syntax error", row.Pos);
    }

    private (WindowFrameBound Bound, Expr? Offset) ParseFrameBound(bool isEnd)
    {
        if (_tok.Check(TokenType.Unbounded) &&
            _tok.LookAhead(1)?.Type is TokenType.Preceding or TokenType.Following)
        {
            _tok.Next();
            Token side = _tok.Next();
            if (isEnd != (side.Type == TokenType.Following))
                throw new SatsaviParseException($"near \"{side.Value}\": syntax error", side.Pos);
            return (isEnd ? WindowFrameBound.UnboundedFollowing : WindowFrameBound.UnboundedPreceding, null);
        }

        if (_tok.Check(TokenType.Current) &&
            (_tok.LookAhead(1)?.Type == TokenType.Row2 || SqlIdentifier.Equals(_tok.LookAhead(1)?.Value, "ROW")))
        {
            _tok.Next();
            _tok.Next();
            return (WindowFrameBound.CurrentRow, null);
        }

        Expr offset = ParseExpr();
        if (_tok.TryConsume(TokenType.Preceding))
            return (WindowFrameBound.Preceding, offset);
        _tok.Expect(TokenType.Following);
        return (WindowFrameBound.Following, offset);
    }
}
