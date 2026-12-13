using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed partial class Parser
{
    private Statement ParseCreate()
    {
        _tok.Expect(TokenType.Create);

        bool unique = _tok.TryConsume(TokenType.Unique);
        bool temp = _tok.TryConsume(TokenType.Temp) || _tok.TryConsume(TokenType.Temporary);
        if (temp && (_tok.Check(TokenType.Virtual2) || _tok.Check(TokenType.Index)))
            throw new SatsaviParseException($"near \"{_tok.Peek().Value}\": syntax error", _tok.Peek().Pos);

        if (_tok.TryConsume(TokenType.Virtual2))
        {
            return ParseCreateVirtualTable();
        }

        var pk = _tok.Peek();
        if (pk.Type == TokenType.Table) return ParseCreateTable(temp);
        if (pk.Type == TokenType.View) return ParseCreateView(temp);
        if (pk.Type == TokenType.Index) return ParseCreateIndex(unique);
        if (pk.Type == TokenType.Trigger)
        {
            var trigger = ParseCreateTrigger();
            trigger.Temp = temp;
            return trigger;
        }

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
                int start = _tok.Peek().Pos;
                int end = start;
                var depth = 0;
                while (_tok.Peek().Type != TokenType.Eof)
                {
                    var t2 = _tok.Peek();
                    end = t2.Pos;
                    if (t2.Type == TokenType.RParen && depth == 0) break;
                    if (t2.Type == TokenType.Comma && depth == 0) { _tok.Next(); break; }
                    if (t2.Type == TokenType.LParen) depth++;
                    if (t2.Type == TokenType.RParen) depth--;
                    _tok.Next();
                }
                string argStr = _sql[start..end].Trim();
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
            if (StartsTableConstraint(pk))
            {
                do { stmt.Constraints.Add(ParseTableConstraint()); }
                while (StartsTableConstraint(_tok.Peek()));
            }
            else
            {
                stmt.Columns.Add(ParseColumnDef());
                CheckColumnCount(stmt.Columns.Count, pk.Pos);
            }
        } while (_tok.TryConsume(TokenType.Comma) && !_tok.Check(TokenType.RParen));

        _tok.Expect(TokenType.RParen);
        MarkAutoincrementKey(stmt);

        while (_tok.Check(TokenType.Without) || _tok.Check(TokenType.Strict) ||
               (_tok.Check(TokenType.Id) &&
                (SqlIdentifier.Equals(_tok.Peek().Value, "WITHOUT") ||
                 SqlIdentifier.Equals(_tok.Peek().Value, "STRICT") ||
                 SqlIdentifier.Equals(_tok.Peek().Value, "ROWID"))))
        {
            if (_tok.Check(TokenType.Without) ||
                (_tok.Check(TokenType.Id) && SqlIdentifier.Equals(_tok.Peek().Value, "WITHOUT")))
            {
                _tok.Next(); _tok.Next();
                stmt.WithoutRowId = true;
            }
            else if (_tok.Check(TokenType.Strict) ||
                     (_tok.Check(TokenType.Id) && SqlIdentifier.Equals(_tok.Peek().Value, "STRICT")))
            {
                _tok.Next();
                stmt.Strict = true;
            }
            else break;
            if (!_tok.TryConsume(TokenType.Comma)) break;
        }

        return stmt;
    }

    private static void MarkAutoincrementKey(CreateTableStmt statement)
    {
        foreach (TableConstraint constraint in statement.Constraints)
        {
            if (!constraint.Autoincrement)
                continue;
            ColumnDef? key = constraint.Columns.Count == 1
                ? statement.Columns.Find(column => SqlIdentifier.Equals(column.Name, constraint.Columns[0]))
                : null;
            if (key == null)
                throw new SatsaviException("AUTOINCREMENT is only allowed on an INTEGER PRIMARY KEY");
            key.Autoincrement = true;
        }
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
        string? schemaName = null;
        if (_tok.TryConsume(TokenType.Dot))
        {
            schemaName = name;
            name = ExpectName();
        }
        List<string>? columnNames = null;
        if (_tok.TryConsume(TokenType.LParen))
        {
            columnNames = new List<string>();
            do { columnNames.Add(ExpectName()); }
            while (_tok.TryConsume(TokenType.Comma));
            CheckColumnCount(columnNames.Count);
            _tok.Expect(TokenType.RParen);
        }

        _tok.Expect(TokenType.As);
        var sel = ParseSelect();
        if (columnNames != null)
            sel = WithColumnNames(name + ViewColumnsSuffix, columnNames, sel);

        return new CreateTableStmt
        {
            Table = name, Schema = schemaName, Temp = temp, IfNotExists = ifNotExists, AsSelect = sel, IsView = true,
        };
    }

    internal const string ViewColumnsSuffix = " columns";

    private static Select WithColumnNames(string sourceName, List<string> columnNames, Select select) => new()
    {
        Ctes = new List<CteDefinition> { new() { Name = sourceName, ColumnNames = columnNames, Body = select } },
        Columns = new List<ResultColumn> { new() { IsStar = true } },
        From = new List<FromItem> { new() { TableName = sourceName } },
    };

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
            CheckColumnCount(stmt.Columns.Count);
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
                CheckColumnCount(stmt.UpdateCols.Count);
            }
        }
        else throw new SatsaviParseException("Expected INSERT/DELETE/UPDATE in trigger", _tok.Peek().Pos);

        if (!_tok.Check(TokenType.On))
            throw new SatsaviParseException("Expected ON in trigger", _tok.Peek().Pos);
        _tok.Next();
        stmt.Table = ExpectName();
        if (_tok.TryConsume(TokenType.Dot))
        {
            stmt.TableSchema = stmt.Table;
            stmt.Table = ExpectName();
        }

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

    private AlterTableStmt ParseAlterTable()
    {
        _tok.Expect(TokenType.Alter);
        if (!_tok.TryConsume(TokenType.Table))
        {
            var t = _tok.Peek();
            if (t.Type == TokenType.Id && SqlIdentifier.Equals(t.Value, "TABLE"))
                _tok.Next();
            else
                throw new SatsaviParseException($"Expected TABLE after ALTER", t.Pos);
        }
        var stmt = new AlterTableStmt();
        stmt.Table = ExpectName();
        if (_tok.TryConsume(TokenType.Dot)) { stmt.Schema = stmt.Table; stmt.Table = ExpectName(); }
        var pk = _tok.Peek();
        if (pk.Type == TokenType.Rename || (pk.Type == TokenType.Id && SqlIdentifier.Equals(pk.Value, "RENAME")))
        {
            _tok.Next();
            var pk2 = _tok.Peek();
            if (pk2.Type == TokenType.Column || (pk2.Type == TokenType.Id && SqlIdentifier.Equals(pk2.Value, "COLUMN")))
            {
                _tok.Next();
                stmt.OldColumnName = ExpectName();
                var toT = _tok.Peek();
                if (toT.Type == TokenType.To || (toT.Type == TokenType.Id && SqlIdentifier.Equals(toT.Value, "TO")))
                    _tok.Next();
                stmt.NewColumnName = ExpectName();
                stmt.Action = AlterAction.RenameColumn;
            }
            else
            {
                var toT = _tok.Peek();
                if (toT.Type == TokenType.To || (toT.Type == TokenType.Id && SqlIdentifier.Equals(toT.Value, "TO")))
                    _tok.Next();
                stmt.NewTableName = ExpectName();
                stmt.Action = AlterAction.Rename;
            }
        }
        else if (pk.Type == TokenType.Add || (pk.Type == TokenType.Id && SqlIdentifier.Equals(pk.Value, "ADD")))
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
                if (pk2.Type == TokenType.Column || (pk2.Type == TokenType.Id && SqlIdentifier.Equals(pk2.Value, "COLUMN")))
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
            if (pk2.Type == TokenType.Column || (pk2.Type == TokenType.Id && SqlIdentifier.Equals(pk2.Value, "COLUMN")))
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
        if (pk.Type == TokenType.On || (pk.Type == TokenType.Id && SqlIdentifier.Equals(pk.Value, "ON")))
        {
            _tok.Next();
            var pk2 = _tok.Peek();
            if (pk2.Type == TokenType.Id && SqlIdentifier.Equals(pk2.Value, "CONFLICT"))
            {
                _tok.Next();
                _tok.Next();
            }
        }
    }

    private static bool IsKeyword(Token token, TokenType type, string word)
        => token.Type == type ||
           (token.Type == TokenType.Id && SqlIdentifier.Equals(token.Value, word));

    private FkAction ParseFkActionKind()
    {
        var pk = _tok.Peek();
        if (IsKeyword(pk, TokenType.Cascade, "CASCADE")) { _tok.Next(); return FkAction.Cascade; }
        if (IsKeyword(pk, TokenType.Restrict, "RESTRICT")) { _tok.Next(); return FkAction.Restrict; }
        if (IsKeyword(pk, TokenType.Set, "SET"))
        {
            _tok.Next();
            var target = _tok.Peek();
            if (target.Type == TokenType.Null) { _tok.Next(); return FkAction.SetNull; }
            if (IsKeyword(target, TokenType.Default, "DEFAULT") || target.Type == TokenType.Default2)
            {
                _tok.Next();
                return FkAction.SetDefault;
            }
            throw new SatsaviParseException($"Expected NULL or DEFAULT after SET, got {target.Type}", target.Pos);
        }
        if (IsKeyword(pk, TokenType.No, "NO"))
        {
            _tok.Next();
            var action = _tok.Peek();
            if (!IsKeyword(action, TokenType.Action, "ACTION"))
                throw new SatsaviParseException($"Expected ACTION after NO, got {action.Type}", action.Pos);
            _tok.Next();
            return FkAction.NoAction;
        }
        throw new SatsaviParseException($"Expected a foreign key action, got {pk.Type}", pk.Pos);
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
            int typeStart = _tok.Peek().Pos;
            var typeParts = new System.Text.StringBuilder(ExpectName());

            while (_tok.Check(TokenType.Id) && !IsConstraintKeyword(_tok.Peek()))
                typeParts.Append(' ').Append(ExpectName());
            col.TypeName = typeParts.ToString();

            if (_tok.TryConsume(TokenType.LParen))
            {
                col.TypeHasArguments = true;
                while (!_tok.Check(TokenType.RParen) && !_tok.Check(TokenType.Eof))
                    _tok.Next();
                col.TypeName = _sql[typeStart..(_tok.Expect(TokenType.RParen).Pos + 1)];
            }
        }

        while (IsConstraintKeyword(_tok.Peek()) || IsGeneratedColumnStart(_tok.Peek()))
        {
            ParseInlineConstraint(col);
        }

        return col;
    }

    private static bool IsGeneratedColumnStart(Token t) => t.Type is TokenType.Generated or TokenType.As;

    private void ParseGeneratedColumn(ColumnDef col)
    {
        if (_tok.TryConsume(TokenType.Generated))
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

    private bool IsConstraintKeyword(Token t) =>
        t.Type == TokenType.Primary || t.Type == TokenType.Not ||
        t.Type == TokenType.Unique || t.Type == TokenType.Check ||
        t.Type == TokenType.Default || t.Type == TokenType.Collate ||
        t.Type == TokenType.Constraint || t.Type == TokenType.References ||
        t.Type == TokenType.Autoincrement || t.Type == TokenType.Null;

    private void ParseInlineConstraint(ColumnDef col)
    {
        var pk = _tok.Peek();

        string? constraintName = null;
        if (_tok.TryConsume(TokenType.Constraint))
        {
            constraintName = ExpectName();
            pk = _tok.Peek();
        }

        if (pk.Type == TokenType.Primary)
        {
            _tok.Next();
            _tok.Expect(TokenType.Key);
            col.PrimaryKey = true;
            if (!_tok.TryConsume(TokenType.Asc))
                col.PrimaryKeyDescending = _tok.TryConsume(TokenType.Desc);
            col.PkConflict = TryConflictClause();
            if (_tok.TryConsume(TokenType.Autoincrement))
                col.Autoincrement = true;
        }
        else if (pk.Type == TokenType.Not)
        {
            _tok.Next();
            _tok.Expect(TokenType.Null);
            col.NotNull = true;
            col.NotNullConflict = TryConflictClause();
        }
        else if (pk.Type == TokenType.Unique)
        {
            _tok.Next();
            col.Unique = true;
            col.UniqueConflict = TryConflictClause();
        }
        else if (pk.Type == TokenType.Null)
        {
            _tok.Next();
            TryConflictClause();
        }
        else if (pk.Type == TokenType.Check)
        {
            _tok.Next();
            _tok.Expect(TokenType.LParen);
            int checkStart = _tok.Peek().Pos;
            col.CheckExpr = ParseExpr();
            col.CheckText = SourceTextUntilCurrentToken(checkStart);
            if (constraintName != null)
                col.CheckExpr.Alias = constraintName;
            _tok.Expect(TokenType.RParen);
        }
        else if (pk.Type == TokenType.Default)
        {
            _tok.Next();
            int defaultStart = _tok.Peek().Pos;
            col.DefaultExpr = ParseDefaultExpr();
            col.DefaultText = DefaultSourceText(_sql[defaultStart..Math.Max(defaultStart, _tok.Peek().Pos)]);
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
                bool isDelete = IsKeyword(actionPk, TokenType.Delete, "DELETE");
                bool isUpdate = IsKeyword(actionPk, TokenType.Update, "UPDATE");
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
        else if (IsGeneratedColumnStart(pk))
        {
            ParseGeneratedColumn(col);
        }
        else if (pk.Type == TokenType.Autoincrement)
        {
            throw new SatsaviParseException($"near \"{pk.Value}\": syntax error", pk.Pos);
        }
    }

    private static string DefaultSourceText(string raw)
    {
        var tokens = SchemaSqlRewriter.Tokenize(raw);
        if (tokens.Count == 0)
            return raw.Trim();
        if (tokens[0].Type == TokenType.LParen && tokens[^1].Type == TokenType.RParen && tokens.Count > 1)
            return raw[tokens[0].End..tokens[^1].Start].Trim();
        return raw[tokens[0].Start..tokens[^1].End];
    }

    private Expr ParseDefaultExpr()
    {
        if (_tok.TryConsume(TokenType.LParen))
        {
            var e = ParseExpr();
            _tok.Expect(TokenType.RParen);
            return e;
        }
        if (_tok.TryConsume(TokenType.Plus))
            return ParsePrimary();
        if (_tok.TryConsume(TokenType.Minus))
        {
            var magnitude = _tok.Peek();
            if (magnitude.Type == TokenType.Integer && magnitude.Value.Replace("_", "") == "9223372036854775808")
            {
                _tok.Next();
                return new Expr { Kind = ExprKind.Lit_Int, IntVal = long.MinValue };
            }
            return new Expr { Kind = ExprKind.Unary, Name = "-", Args = new List<Expr> { ParsePrimary() } };
        }

        Expr value = ParsePrimary();
        return value is { Kind: ExprKind.Column, TableName: null }
            ? new Expr { Kind = ExprKind.Lit_String, StrVal = value.Name }
            : value;
    }

    private ConflictClause TryConflictClause()
    {
        if (_tok.Check(TokenType.On))
        {
            var pk = _tok.Peek();

            _tok.Next();
            if (_tok.Check(TokenType.Id) &&
                SqlIdentifier.Equals(_tok.Peek().Value, "CONFLICT"))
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

    private void ParseKeyColumn(TableConstraint key)
    {
        key.Columns.Add(ExpectName());
        key.Collations.Add(_tok.TryConsume(TokenType.Collate) ? ExpectName() : null);
        if (!_tok.TryConsume(TokenType.Asc))
            _tok.TryConsume(TokenType.Desc);
        if (key.Type == TableConstraint.Kind.PrimaryKey && _tok.TryConsume(TokenType.Autoincrement))
            key.Autoincrement = true;
    }

    private static bool StartsTableConstraint(Token token)
        => token.Type is TokenType.Primary or TokenType.Unique or TokenType.Check or TokenType.Foreign or TokenType.Constraint;

    private TableConstraint ParseTableConstraint()
    {
        var tc = new TableConstraint();

        string? constraintName = null;
        if (_tok.TryConsume(TokenType.Constraint))
            constraintName = ExpectName();

        var pk = _tok.Peek();
        if (pk.Type == TokenType.Primary)
        {
            _tok.Next(); _tok.Expect(TokenType.Key);
            tc.Type = TableConstraint.Kind.PrimaryKey;
            _tok.Expect(TokenType.LParen);
            do { ParseKeyColumn(tc); }
            while (_tok.TryConsume(TokenType.Comma));
            CheckColumnCount(tc.Columns.Count);
            _tok.Expect(TokenType.RParen);
            tc.Conflict = TryConflictClause();
        }
        else if (pk.Type == TokenType.Unique)
        {
            _tok.Next();
            tc.Type = TableConstraint.Kind.Unique;
            _tok.Expect(TokenType.LParen);
            do { ParseKeyColumn(tc); }
            while (_tok.TryConsume(TokenType.Comma));
            CheckColumnCount(tc.Columns.Count);
            _tok.Expect(TokenType.RParen);
            tc.Conflict = TryConflictClause();
        }
        else if (pk.Type == TokenType.Check)
        {
            _tok.Next();
            tc.Type = TableConstraint.Kind.Check;
            _tok.Expect(TokenType.LParen);
            int checkStart = _tok.Peek().Pos;
            tc.CheckExpr = ParseExpr();
            tc.CheckText = SourceTextUntilCurrentToken(checkStart);
            if (constraintName != null)
                tc.CheckExpr.Alias = constraintName;
            _tok.Expect(TokenType.RParen);
            TryConflictClause();
        }
        else if (pk.Type == TokenType.Foreign)
        {
            _tok.Next(); _tok.Expect(TokenType.Key);
            tc.Type = TableConstraint.Kind.ForeignKey;
            _tok.Expect(TokenType.LParen);
            do { tc.Columns.Add(ExpectName()); } while (_tok.TryConsume(TokenType.Comma));
            CheckColumnCount(tc.Columns.Count);
            _tok.Expect(TokenType.RParen);
            _tok.Expect(TokenType.References);
            tc.FkTable = ExpectName();
            if (_tok.TryConsume(TokenType.LParen))
            {
                tc.FkColumns = new List<string>();
                do { tc.FkColumns.Add(ExpectName()); } while (_tok.TryConsume(TokenType.Comma));
                CheckColumnCount(tc.FkColumns.Count);
                _tok.Expect(TokenType.RParen);
            }
            while (_tok.Check(TokenType.On))
            {
                _tok.Next();
                var actionPk = _tok.Peek();
                bool isDelete = IsKeyword(actionPk, TokenType.Delete, "DELETE");
                bool isUpdate = IsKeyword(actionPk, TokenType.Update, "UPDATE");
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
}
