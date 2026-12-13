using System.Collections.Generic;
using System.Linq;

namespace SatsaviDB.Compiler;

internal sealed partial class Parser
{
    private const string RowSourceName = "__row";

    private Expr ParseParenthesized()
    {
        int start = _tok.Expect(TokenType.LParen).Pos;
        if (AtSelectStart())
        {
            Select query = ParseSelect();
            _tok.Expect(TokenType.RParen);
            return new Expr { Kind = ExprKind.Subquery, SubSelect = query };
        }

        Expr first = ParseBinaryExpr(0);
        if (!_tok.Check(TokenType.Comma))
        {
            _tok.Expect(TokenType.RParen);
            return first;
        }

        var row = new Expr { Kind = ExprKind.Row, Args = new List<Expr> { RequireScalar(first, start) } };
        while (_tok.TryConsume(TokenType.Comma))
            row.Args.Add(ParseExpr());
        CheckColumnCount(row.Args.Count, start);
        _tok.Expect(TokenType.RParen);
        return row;
    }

    private static Expr RequireScalar(Expr expr, int position)
        => expr.Kind == ExprKind.Row ? throw RowValueMisused(position) : expr;

    private static SatsaviParseException RowValueMisused(int position) => new("row value misused", position);

    private Expr Comparison(string op, Expr left, Expr right, int position)
    {
        if (left.Kind != ExprKind.Row && right.Kind != ExprKind.Row)
            return Binary(op, left, right);

        int width = (left.Kind == ExprKind.Row ? left : right).Args!.Count;
        List<Expr> leftFields = RowFields(left, width, position);
        List<Expr> rightFields = RowFields(right, width, position);
        return op switch
        {
            "=" or "IS" => Combine("AND", op, leftFields, rightFields),
            "!=" or "IS NOT" => Combine("OR", op, leftFields, rightFields),
            "<" or "<=" or ">" or ">=" => OrderedComparison(op, leftFields, rightFields, 0),
            _ => throw RowValueMisused(position),
        };
    }

    private List<Expr> RowFields(Expr operand, int width, int position)
    {
        if (operand.Kind == ExprKind.Row && operand.Args!.Count == width)
            return operand.Args;
        if (operand.Kind != ExprKind.Subquery)
            throw RowValueMisused(position);

        var fields = new List<Expr>(width);
        for (int i = 0; i < width; i++)
        {
            Select query = SelectFromRowSource(AstCloner.Clone(operand.SubSelect!), width);
            query.Columns.Add(new ResultColumn { Expression = RowSourceColumn(i) });
            query.Limit = new Expr { Kind = ExprKind.Lit_Int, IntVal = 1 };
            fields.Add(new Expr { Kind = ExprKind.Subquery, SubSelect = query });
        }

        return fields;
    }

    private static Expr Combine(string connective, string op, List<Expr> left, List<Expr> right)
    {
        Expr result = Binary(op, left[0], right[0]);
        for (int i = 1; i < left.Count; i++)
            result = Binary(connective, result, Binary(op, left[i], right[i]));
        return result;
    }

    private static Expr OrderedComparison(string op, List<Expr> left, List<Expr> right, int field)
    {
        if (field == left.Count - 1)
            return Binary(op, left[field], right[field]);

        Expr decided = Binary(op[..1], left[field], right[field]);
        Expr tied = Binary("=", AstCloner.Clone(left[field]), AstCloner.Clone(right[field]));
        return Binary("OR", decided, Binary("AND", tied, OrderedComparison(op, left, right, field + 1)));
    }

    private Expr RowInList(Expr row, List<Expr> candidates, bool negated, int position)
    {
        if (candidates.Count == 0)
            return new Expr { Kind = ExprKind.Lit_Int, IntVal = negated ? 1 : 0 };

        Expr? any = null;
        foreach (Expr candidate in candidates)
        {
            if (candidate.Kind != ExprKind.Row)
                throw RowValueMisused(position);
            Expr match = Comparison("=", AstCloner.Clone(row), candidate, position);
            any = any == null ? match : Binary("OR", any, match);
        }

        return negated ? Not(any!) : any!;
    }

    private Expr RowInSelect(Expr row, Select source, bool negated)
    {
        List<Expr> fields = row.Args!;
        Select query = SelectFromRowSource(source, fields.Count);
        Expr match = Combine("AND", "=", fields, Enumerable.Range(0, fields.Count).Select(RowSourceColumn).ToList());
        Expr countOfRows = Call("COUNT", new Expr { Kind = ExprKind.Star });
        Expr countOfDecided = Call("COUNT", AstCloner.Clone(match));
        query.Columns.Add(new ResultColumn
        {
            Expression = new Expr
            {
                Kind = ExprKind.Case,
                Args = new List<Expr>
                {
                    Call("MAX", match),
                    new Expr { Kind = ExprKind.Lit_Int, IntVal = 1 },
                    Binary(">", countOfRows, countOfDecided),
                    new Expr { Kind = ExprKind.Lit_Null },
                    new Expr { Kind = ExprKind.Lit_Int, IntVal = 0 },
                },
            },
        });
        var found = new Expr { Kind = ExprKind.Subquery, SubSelect = query };
        return negated ? Not(found) : found;
    }

    private Select SelectFromRowSource(Select source, int width)
    {
        var names = new List<string>(width);
        for (int i = 0; i < width; i++)
            names.Add(RowSourceColumnName(i));
        _sawCte = true;
        var query = new Select
        {
            Ctes = new List<CteDefinition> { new() { Name = RowSourceName, ColumnNames = names, Body = source } },
        };
        query.From.Add(new FromItem { TableName = RowSourceName });
        return query;
    }

    private List<(string Col, Expr Val)> ParseAssignments()
    {
        var assignments = new List<(string Col, Expr Val)>();
        do
        {
            if (_tok.TryConsume(TokenType.LParen))
            {
                ParseRowAssignment(assignments);
            }
            else
            {
                string column = ExpectName();
                _tok.Expect(TokenType.Eq);
                assignments.Add((column, ParseExpr()));
            }

            CheckColumnCount(assignments.Count);
        }
        while (_tok.TryConsume(TokenType.Comma));
        return assignments;
    }

    private void ParseRowAssignment(List<(string Col, Expr Val)> assignments)
    {
        var columns = new List<string>();
        do { columns.Add(ExpectName()); }
        while (_tok.TryConsume(TokenType.Comma));
        _tok.Expect(TokenType.RParen);
        int position = _tok.Expect(TokenType.Eq).Pos;
        Expr value = ParseBinaryExpr(0);
        if (columns.Count == 1 && value.Kind != ExprKind.Row)
        {
            assignments.Add((columns[0], value));
            return;
        }

        int supplied = value.Kind switch
        {
            ExprKind.Row => value.Args!.Count,
            ExprKind.Subquery => WrittenColumnCount(value.SubSelect!) ?? columns.Count,
            _ => 1,
        };
        if (supplied != columns.Count)
            throw new SatsaviException($"{columns.Count} columns assigned {supplied} values");
        List<Expr> fields = RowFields(value, columns.Count, position);
        for (int i = 0; i < columns.Count; i++)
            assignments.Add((columns[i], fields[i]));
    }

    private static int? WrittenColumnCount(Select source)
    {
        while (source.Prior != null)
            source = source.Prior;
        return source.Columns.Exists(
            column => column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star)
            ? null
            : source.Columns.Count;
    }

    private static string RowSourceColumnName(int index) => $"__field{index + 1}";

    private static Expr RowSourceColumn(int index)
        => new() { Kind = ExprKind.Column, TableName = RowSourceName, Name = RowSourceColumnName(index) };

    private static Expr Call(string name, Expr argument)
        => new FunctionCallExpr { Kind = ExprKind.Function, Name = name, Spelling = name, Args = new List<Expr> { argument } };

    private static Expr Not(Expr operand)
        => new() { Kind = ExprKind.Unary, Name = "NOT", Args = new List<Expr> { operand } };
}
