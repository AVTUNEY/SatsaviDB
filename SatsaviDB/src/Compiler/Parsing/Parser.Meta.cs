using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Caching;

namespace SatsaviDB.Compiler;

internal sealed partial class Parser
{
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
}
