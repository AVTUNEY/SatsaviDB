using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Caching;

namespace SatsaviDB.Compiler;

internal sealed partial class Parser
{
    public Expr ParseExpr() => ParseBinaryExpr(0);

    private Expr ParseBinaryExpr(int minPrec)
    {
        EnterParseDepth(_tok.Peek().Pos);
        try
        {
        var lhs = ParseUnary();

        while (true)
        {
            var (op, prec, rightAssoc) = GetBinaryOp(_tok.Peek());
            if (op == null || prec < minPrec) break;

            _tok.Next();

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
        finally
        {
            ExitParseDepth();
        }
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
            var magnitude = _tok.Peek();
            if (magnitude.Type == TokenType.Integer && magnitude.Value.Replace("_", "") == "9223372036854775808")
            {
                _tok.Next();
                return new Expr { Kind = ExprKind.Lit_Int, IntVal = long.MinValue };
            }
            var operand = ParseUnary();
            return new Expr { Kind = ExprKind.Unary, Name = "-", Args = new List<Expr> { operand } };
        }
        if (pk.Type == TokenType.Plus)
        {
            _tok.Next();
            var operand = ParseUnary();
            if (operand.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String or ExprKind.Lit_Blob or ExprKind.Lit_Null)
                return operand;
            return new Expr { Kind = ExprKind.Unary, Name = "+", Args = new List<Expr> { operand } };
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
                if (t.Value.Length > 1 && int.TryParse(t.Value[1..], out int explicitNumber))
                    num = explicitNumber;
                else
                    num = ++_varCounter;
                if (num < 1 || num > _limits.MaxVariableNumber)
                    throw LimitExceeded($"SQL variable number exceeds the maximum of {_limits.MaxVariableNumber}.", t.Pos);
                _varCounter = Math.Max(_varCounter, num);
                return new Expr { Kind = ExprKind.Variable, VarNumber = num };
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
            if (_tok.Check(TokenType.Select) || _tok.Check(TokenType.With))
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
                string colName = ExpectName();
                if (_tok.TryConsume(TokenType.Dot))
                {
                    string actualCol = ExpectName();
                    _sawSchemaQualifiedColumn = true;
                    return new Expr { Kind = ExprKind.Column, SchemaName = name, TableName = colName, Name = actualCol };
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
                        over = new WindowSpec { WindowName = wrefName };
                    }
                }
                return new Expr { Kind = ExprKind.Function, Name = name.ToUpperInvariant(), Args = args, Distinct = distinct, Over = over, Filter = filterExpr };
            }

            if (string.Equals(name, "rowid", StringComparison.OrdinalIgnoreCase))
                return new Expr { Kind = ExprKind.Rowid };

            return new Expr { Kind = ExprKind.Column, Name = name, DoubleQuoted = _tok.IsDoubleQuoted(t) };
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
        if (_tok.Check(TokenType.Select) || _tok.Check(TokenType.With))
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
        var lo = ParseBinaryExpr(4);
        _tok.Expect(TokenType.And);
        var hi = ParseBinaryExpr(6);
        while (_tok.Peek().Type is TokenType.Lt or TokenType.Le or TokenType.Gt or TokenType.Ge)
        {
            var (op, _, _) = GetBinaryOp(_tok.Next());
            hi = new Expr { Kind = ExprKind.Binary, Name = op, Args = new List<Expr> { hi, ParseBinaryExpr(6) } };
        }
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
}
