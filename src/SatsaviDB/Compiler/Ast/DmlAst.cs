using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal class InsertStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public string? Alias;
    public List<string>? Columns;
    public Select? SelectSource;
    public List<List<Expr>>? Values;
    public bool DefaultValues;
    public ConflictClause OnConflict;

    public List<string>? UpsertConflictCols;
    public Expr? UpsertConflictWhere;
    public List<(string Col, Expr Val)>? UpsertSetClauses;
    public Expr? UpsertDoUpdateWhere;
    public bool UpsertDoNothing;

    public List<ResultColumn>? Returning;
    public List<CteDefinition>? Ctes;
}

internal class UpdateStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public string? Alias;
    public List<(string Col, Expr Val)> Sets = new();
    public List<FromItem>? From;
    public Expr? Where;
    public List<OrderByItem>? OrderBy;
    public Expr? Limit;
    public Expr? Offset;
    public ConflictClause OnConflict;
    public List<ResultColumn>? Returning;
    public List<CteDefinition>? Ctes;
}

internal class DeleteStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public string? Alias;
    public Expr? Where;
    public List<OrderByItem>? OrderBy;
    public Expr? Limit;
    public Expr? Offset;
    public List<ResultColumn>? Returning;
    public List<CteDefinition>? Ctes;
}
