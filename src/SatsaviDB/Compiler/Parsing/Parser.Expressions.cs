using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed partial class Parser
{
    private const int NotPrecedence = 3;
    private const int EqualityPrecedence = 4;
    private const int RelationalPrecedence = 5;

    public Expr ParseExpr()
    {
        int start = _tok.Peek().Pos;
        return RequireScalar(ParseBinaryExpr(0), start);
    }

    private Expr ParseBinaryExpr(int minPrec)
    {
        EnterParseDepth(_tok.Peek().Pos);
        try
        {
            Expr left = ParseUnary();
            while (GetBinaryOp(_tok.Peek()) is (string op, int precedence) && precedence >= minPrec)
            {
                int position = _tok.Next().Pos;
                left = op switch
                {
                    "NOT" => ParseNegatedPredicate(left),
                    "IN" => ParseIn(left, negated: false),
                    "BETWEEN" => ParseBetween(left, negated: false),
                    "LIKE" or "GLOB" or "REGEXP" => ParseLikeGlob(left, op, negated: false),
                    "IS" => ParseIs(left, precedence),
                    "ISNULL" => NullTest(left, isNull: true, position),
                    "NOTNULL" => NullTest(left, isNull: false, position),
                    _ => Comparison(op, left, ParseBinaryExpr(precedence + 1), position),
                };
            }

            return left;
        }
        finally
        {
            ExitParseDepth();
        }
    }

    private Expr ParseNegatedPredicate(Expr left)
    {
        Token predicate = _tok.Next();
        return predicate.Type switch
        {
            TokenType.Null => NullTest(left, isNull: false, predicate.Pos),
            TokenType.In => ParseIn(left, negated: true),
            TokenType.Between => ParseBetween(left, negated: true),
            TokenType.Like => ParseLikeGlob(left, "LIKE", negated: true),
            TokenType.Glob => ParseLikeGlob(left, "GLOB", negated: true),
            TokenType.Regexp => ParseLikeGlob(left, "REGEXP", negated: true),
            TokenType.Eof => throw new SatsaviParseException("incomplete input", predicate.Pos),
            _ => throw new SatsaviParseException($"near \"{predicate.Value}\": syntax error", predicate.Pos),
        };
    }

    private Expr ParseIs(Expr left, int precedence)
    {
        int position = _tok.Peek().Pos;
        bool negated = _tok.TryConsume(TokenType.Not);
        if (_tok.TryConsume(TokenType.Null))
            return NullTest(left, isNull: !negated, position);

        if (_tok.TryConsume(TokenType.Distinct))
        {
            _tok.Expect(TokenType.From);
            negated = !negated;
        }

        var truthValue = _tok.Peek().Type;
        var right = ParseBinaryExpr(precedence + 1);
        return truthValue is TokenType.True2 or TokenType.False2 && right.Kind == ExprKind.Lit_Int
            ? TruthTest(RequireScalar(left, position), truthValue == TokenType.True2, negated)
            : Comparison(negated ? "IS NOT" : "IS", left, right, position);
    }

    private static Expr TruthTest(Expr operand, bool truthValue, bool negated)
    {
        var condition = truthValue
            ? operand
            : new Expr { Kind = ExprKind.Unary, Name = "NOT", Args = new List<Expr> { operand } };
        return new Expr
        {
            Kind = ExprKind.Case,
            Args = new List<Expr>
            {
                condition,
                new() { Kind = ExprKind.Lit_Int, IntVal = negated ? 0 : 1 },
                new() { Kind = ExprKind.Lit_Int, IntVal = negated ? 1 : 0 },
            },
        };
    }

    private static Expr Binary(string op, Expr left, Expr right)
        => new() { Kind = ExprKind.Binary, Name = op, Args = new List<Expr> { left, right } };

    private static Expr NullTest(Expr operand, bool isNull, int position)
        => new()
        {
            Kind = isNull ? ExprKind.IsNull : ExprKind.IsNotNull,
            Args = new List<Expr> { RequireScalar(operand, position) },
        };

    private static (string Op, int Precedence)? GetBinaryOp(Token t)
    {
        return t.Type switch
        {
            TokenType.Or => ("OR", 1),
            TokenType.And => ("AND", 2),
            TokenType.Not => ("NOT", NotPrecedence),
            TokenType.In => ("IN", EqualityPrecedence),
            TokenType.Like => ("LIKE", EqualityPrecedence),
            TokenType.Glob => ("GLOB", EqualityPrecedence),
            TokenType.Regexp => ("REGEXP", EqualityPrecedence),
            TokenType.Match => ("MATCH", EqualityPrecedence),
            TokenType.Between => ("BETWEEN", EqualityPrecedence),
            TokenType.Is => ("IS", EqualityPrecedence),
            TokenType.Isnull => ("ISNULL", EqualityPrecedence),
            TokenType.Notnull => ("NOTNULL", EqualityPrecedence),
            TokenType.Eq or TokenType.EqEq => ("=", EqualityPrecedence),
            TokenType.Ne or TokenType.LtGt => ("!=", EqualityPrecedence),
            TokenType.Lt => ("<", RelationalPrecedence),
            TokenType.Le => ("<=", RelationalPrecedence),
            TokenType.Gt => (">", RelationalPrecedence),
            TokenType.Ge => (">=", RelationalPrecedence),
            TokenType.Ampersand => ("&", 6),
            TokenType.Pipe => ("|", 6),
            TokenType.LShift => ("<<", 6),
            TokenType.RShift => (">>", 6),
            TokenType.Plus => ("+", 7),
            TokenType.Minus => ("-", 7),
            TokenType.Star => ("*", 8),
            TokenType.Slash => ("/", 8),
            TokenType.Percent => ("%", 8),
            TokenType.PipePipe => ("||", 9),
            TokenType.Arrow => ("->", 9),
            TokenType.ArrowArrow => ("->>", 9),
            _ => null,
        };
    }

    private Expr ParseUnary()
    {
        var pk = _tok.Peek();
        if (pk.Type == TokenType.Not)
        {
            _tok.Next();
            var operand = RequireScalar(ParseBinaryExpr(NotPrecedence), pk.Pos);
            return new Expr { Kind = ExprKind.Unary, Name = "NOT", Args = new List<Expr> { operand } };
        }
        if (pk.Type == TokenType.Minus)
        {
            _tok.Next();
            var magnitude = _tok.Peek();
            if (magnitude.Type == TokenType.Integer && magnitude.Value.Replace("_", "") == "9223372036854775808")
            {
                _tok.Next();
                return WithCollations(new Expr { Kind = ExprKind.Lit_Int, IntVal = long.MinValue });
            }
            var operand = RequireScalar(ParseUnary(), pk.Pos);
            return new Expr { Kind = ExprKind.Unary, Name = "-", Args = new List<Expr> { operand } };
        }
        if (pk.Type == TokenType.Plus)
        {
            _tok.Next();
            var operand = RequireScalar(ParseUnary(), pk.Pos);
            if (operand.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String or ExprKind.Lit_Blob or ExprKind.Lit_Null)
                return operand;
            return new Expr { Kind = ExprKind.Unary, Name = "+", Args = new List<Expr> { operand } };
        }
        if (pk.Type == TokenType.Tilde)
        {
            _tok.Next();
            var operand = RequireScalar(ParseUnary(), pk.Pos);
            return new Expr { Kind = ExprKind.Unary, Name = "~", Args = new List<Expr> { operand } };
        }
        return ParsePostfix();
    }

    private Expr ParsePostfix() => WithCollations(ParsePrimary());

    private Expr WithCollations(Expr e)
    {
        while (_tok.Check(TokenType.Collate))
            RequireScalar(e, _tok.Next().Pos).Collation = ExpectName();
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
            return ParseIntegerLiteral(t);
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
                int num;
                string number = OuterColumnMarker.WithoutMarker(t.Value)[1..];
                if (number.Length > 0 && int.TryParse(number, out int explicitNumber))
                    num = explicitNumber;
                else
                    num = ++_varCounter;
                if (num < 1 || num > _limits.MaxVariableNumber)
                    throw LimitExceeded($"SQL variable number exceeds the maximum of {_limits.MaxVariableNumber}.", t.Pos);
                _varCounter = Math.Max(_varCounter, num);
                var variable = new Expr { Kind = ExprKind.Variable, VarNumber = num };
                OuterColumnMarker.Apply(variable, t.Value);
                return variable;
            }
            _namedVariables ??= new Dictionary<string, int>(StringComparer.Ordinal);
            if (!_namedVariables.TryGetValue(t.Value, out int namedNumber))
            {
                namedNumber = ++_varCounter;
                if (namedNumber > _limits.MaxVariableNumber)
                    throw LimitExceeded($"SQL variable count exceeds the maximum of {_limits.MaxVariableNumber}.", t.Pos);
                _namedVariables.Add(t.Value, namedNumber);
            }
            return new Expr { Kind = ExprKind.Variable, VarName = t.Value, VarNumber = namedNumber };
        }

        if (t.Type == TokenType.Cast)
        {
            _tok.Next();
            _tok.Expect(TokenType.LParen);
            var inner = ParseExpr();
            _tok.Expect(TokenType.As);
            string typeName = ExpectName();
            while (!_tok.Check(TokenType.LParen) && !_tok.Check(TokenType.RParen))
                typeName += " " + ExpectName();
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

        if (t.Type == TokenType.LParen)
            return ParseParenthesized();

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
            if (raiseT.Type == TokenType.Abort || (raiseT.Type == TokenType.Id && SqlIdentifier.Equals(raiseT.Value, "ABORT"))) { _tok.Next(); raiseHow = RaiseType.Abort; }
            else if (raiseT.Type == TokenType.Fail || (raiseT.Type == TokenType.Id && SqlIdentifier.Equals(raiseT.Value, "FAIL"))) { _tok.Next(); raiseHow = RaiseType.Fail; }
            else if (raiseT.Type == TokenType.Ignore || (raiseT.Type == TokenType.Id && SqlIdentifier.Equals(raiseT.Value, "IGNORE"))) { _tok.Next(); raiseHow = RaiseType.Ignore; }
            else if (raiseT.Type is TokenType.Rollback or TokenType.Rollback2 || (raiseT.Type == TokenType.Id && SqlIdentifier.Equals(raiseT.Value, "ROLLBACK"))) { _tok.Next(); raiseHow = RaiseType.Rollback; }
            string? raiseMsg = null;
            if (_tok.TryConsume(TokenType.Comma))
            {
                Expr message = ParseExpr();
                if (message.Kind != ExprKind.Lit_String)
                {
                    _tok.Expect(TokenType.RParen);
                    return new Expr { Kind = ExprKind.Raise, RaiseHow = raiseHow, Args = new List<Expr> { message } };
                }
                raiseMsg = message.StrVal;
            }
            _tok.Expect(TokenType.RParen);
            return new Expr { Kind = ExprKind.Raise, RaiseHow = raiseHow, StrVal = raiseMsg };
        }

        if (t.Type == TokenType.Id || IsKeywordUsedAsId(t.Type) || IsPatternFunctionCall(t))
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
                int position = _tok.Peek().Pos;
                string colName = ExpectName();
                if (_tok.TryConsume(TokenType.Dot))
                {
                    position = _tok.Peek().Pos;
                    string actualCol = ExpectName();
                    _sawSchemaQualifiedColumn = true;
                    return new Expr { Kind = ExprKind.Column, SchemaName = name, TableName = colName, Name = actualCol, Position = position };
                }
                return new Expr { Kind = ExprKind.Column, TableName = name, Name = colName, Position = position };
            }

            if (_tok.TryConsume(TokenType.LParen))
            {
                bool distinct = _tok.TryConsume(TokenType.Distinct);
                var args = new List<Expr>();
                if (!_tok.Check(TokenType.RParen))
                {
                    if (_tok.Check(TokenType.Star))
                    {
                        if (distinct)
                            throw new SatsaviParseException("near \"*\": syntax error", _tok.Peek().Pos);
                        _tok.Next();
                        args.Add(new Expr { Kind = ExprKind.Star });
                    }
                    else
                    {
                        args = ParseExprList();
                    }
                }
                CheckFunctionArgCount(args.Count, t.Pos);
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
                        over = new WindowSpec { WindowName = wrefName, IsReference = true };
                    }
                }
                return new FunctionCallExpr { Kind = ExprKind.Function, Name = name.ToUpperInvariant(), Spelling = name, Args = args, Distinct = distinct, Over = over, Filter = filterExpr };
            }

            if (SqlIdentifier.Equals(name, "rowid"))
                return new Expr { Kind = ExprKind.Rowid };

            return new Expr { Kind = ExprKind.Column, Name = name, DoubleQuoted = _tok.IsDoubleQuoted(t), Position = t.Pos };
        }

        throw new SatsaviParseException($"Unexpected token {t.Type} ('{t.Value}') in expression", t.Pos);
    }

    private bool IsPatternFunctionCall(Token t)
        => t.Type is TokenType.Like or TokenType.Glob or TokenType.Regexp &&
           _tok.LookAhead(1)?.Type == TokenType.LParen;

    private static Expr ParseIntegerLiteral(Token t)
    {
        string raw = t.Value.Replace("_", "");
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            string digits = raw[2..].TrimStart('0');
            if (digits.Length > 16)
                throw new SatsaviParseException($"hex literal too big: {t.Value}", t.Pos);
            ulong bits = digits.Length == 0 ? 0 : ulong.Parse(digits, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture);
            return new Expr { Kind = ExprKind.Lit_Int, IntVal = unchecked((long)bits) };
        }

        if (long.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long value))
            return new Expr { Kind = ExprKind.Lit_Int, IntVal = value };

        double real = double.Parse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
        return new Expr { Kind = ExprKind.Lit_Float, FloatVal = real };
    }

    private Expr ParseCase()
    {
        _tok.Expect(TokenType.Case);
        var args = new List<Expr>();
        Expr? caseVal = null;

        int position = _tok.Peek().Pos;
        if (!_tok.Check(TokenType.When))
            caseVal = ParseBinaryExpr(0);

        bool comparesRows = caseVal?.Kind == ExprKind.Row;
        while (_tok.TryConsume(TokenType.When))
        {
            args.Add(comparesRows
                ? Comparison("=", AstCloner.Clone(caseVal!), ParseBinaryExpr(0), position)
                : ParseExpr());
            _tok.Expect(TokenType.Then);
            args.Add(ParseExpr());
        }

        Expr? elseExpr = null;
        if (_tok.TryConsume(TokenType.Else))
            elseExpr = ParseExpr();

        _tok.Expect(TokenType.End);

        if (elseExpr != null) args.Add(elseExpr);

        return new Expr { Kind = ExprKind.Case, Args = args, LeftExpr = comparesRows ? null : caseVal };
    }

    private Expr ParseIn(Expr lhs, bool negated)
    {
        if (!_tok.Check(TokenType.LParen))
            return InSelect(lhs, ParseInTable(), negated);

        int position = _tok.Expect(TokenType.LParen).Pos;
        bool isRow = lhs.Kind == ExprKind.Row;
        if (AtSelectStart())
        {
            var sub = ParseSelect();
            _tok.Expect(TokenType.RParen);
            return InSelect(lhs, sub, negated);
        }

        var list = new List<Expr>();
        if (!_tok.Check(TokenType.RParen))
        {
            do { list.Add(isRow ? ParseBinaryExpr(0) : ParseExpr()); }
            while (_tok.TryConsume(TokenType.Comma));
        }

        _tok.Expect(TokenType.RParen);
        if (isRow)
            return RowInList(lhs, list, negated, position);
        list.Insert(0, lhs);
        return new Expr { Kind = ExprKind.In_List, Args = list, Negated = negated };
    }

    private Expr InSelect(Expr lhs, Select rows, bool negated)
        => lhs.Kind == ExprKind.Row
            ? RowInSelect(lhs, rows, negated)
            : new Expr { Kind = ExprKind.In_Select, Args = new List<Expr> { lhs }, SubSelect = rows, Negated = negated };

    private Select ParseInTable()
    {
        string name = ExpectName();
        string? schema = null;
        if (_tok.TryConsume(TokenType.Dot))
        {
            schema = name;
            name = ExpectName();
        }

        return new Select
        {
            Columns = [new ResultColumn { IsStar = true }],
            From = [new FromItem { TableName = name, SchemaName = schema }],
        };
    }

    private Expr ParseBetween(Expr lhs, bool negated)
    {
        int position = _tok.Peek().Pos;
        var lo = ParseBinaryExpr(NotPrecedence);
        _tok.Expect(TokenType.And);
        var hi = ParseBinaryExpr(RelationalPrecedence);
        if (lhs.Kind != ExprKind.Row && lo.Kind != ExprKind.Row && hi.Kind != ExprKind.Row)
            return new Expr { Kind = ExprKind.Between, Args = new List<Expr> { lhs, lo, hi }, Negated = negated };

        Expr within = Binary("AND",
            Comparison(">=", lhs, lo, position),
            Comparison("<=", AstCloner.Clone(lhs), hi, position));
        return negated ? Not(within) : within;
    }

    private Expr ParseLikeGlob(Expr lhs, string kind, bool negated)
    {
        int position = _tok.Peek().Pos;
        RequireScalar(lhs, position);
        var rhs = RequireScalar(ParseBinaryExpr(RelationalPrecedence), position);
        Expr? escape = null;
        if (_tok.Check(TokenType.Escape) ||
            (_tok.Check(TokenType.Id) && SqlIdentifier.Equals(_tok.Peek().Value, "ESCAPE")))
        {
            _tok.Next();
            escape = RequireScalar(ParsePrimary(), position);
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
}
