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

    public List<UpsertClause> Upserts = new();

    public List<ResultColumn>? Returning;
    public List<CteDefinition>? Ctes;
}

internal sealed class UpsertClause
{
    public List<Expr>? Target;
    public Expr? TargetWhere;
    public List<(string Col, Expr Val)>? Sets;
    public Expr? Where;

    public bool DoNothing => Sets == null;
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
