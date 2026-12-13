using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal enum FkAction { NoAction, Cascade, SetNull, SetDefault, Restrict }

internal class ColumnDef
{
    public string Name = "";
    public string? TypeName;
    public bool TypeHasArguments;
    public bool NotNull;
    public bool PrimaryKey;
    public bool PrimaryKeyDescending;
    public bool Autoincrement;
    public bool Unique;
    public Expr? DefaultExpr;
    public string? DefaultText;
    public string? Collation;
    public ConflictClause PkConflict;
    public ConflictClause UniqueConflict;
    public ConflictClause NotNullConflict;
    public Expr? CheckExpr;
    public string? CheckText;
    public string? FkTable;
    public string? FkColumn;
    public FkAction FkOnDelete;
    public FkAction FkOnUpdate;
    public bool FkDeferrable;
    public bool FkInitiallyDeferred;
    public Expr? GeneratedExpr;
    public bool IsStored;
    public bool IsGenerated;
}

internal class TableConstraint
{
    public enum Kind { PrimaryKey, Unique, Check, ForeignKey }
    public Kind Type;
    public ConflictClause Conflict;
    public bool Autoincrement;
    public List<string?> Collations = new();
    public List<string> Columns = new();
    public Expr? CheckExpr;
    public string? CheckText;
    public string? FkTable;
    public List<string>? FkColumns;
    public FkAction FkOnDelete;
    public FkAction FkOnUpdate;
    public bool FkDeferrable;
    public bool FkInitiallyDeferred;
}

internal class CreateTableStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public bool IfNotExists;
    public bool Temp;
    public bool IsView;
    public bool WithoutRowId;
    public bool Strict;
    public List<ColumnDef> Columns = new();
    public List<TableConstraint> Constraints = new();
    public Select? AsSelect;
}

internal class DropTableStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public bool IfExists;
    public bool IsView;
}

internal class CreateIndexStmt : Statement
{
    public string Index = "";
    public string Table = "";
    public string? Schema;
    public bool IfNotExists;
    public bool Unique;
    public List<IndexedColumn> Columns = new();
    public Expr? Where;
}

internal class IndexedColumn
{
    public Expr Expr = null!;
    public string? Collation;
    public bool Desc;
}

internal class DropIndexStmt : Statement
{
    public string Index = "";
    public string? Schema;
    public bool IfExists;
}

internal enum AlterAction
{
    Rename,
    RenameColumn,
    AddColumn,
    DropColumn,
    DropConstraint,
    AlterColumnDropNotNull,
    AlterColumnSetNotNull,
    AddConstraintCheck,
}

internal class AlterTableStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public AlterAction Action;
    public string? NewTableName;
    public string? OldColumnName;
    public string? NewColumnName;
    public ColumnDef? NewColumn;
    public string? DropColumnName;
    public string? ConstraintName;
    public string? AlterColumnName;
    public Expr? AddCheckExpr;
}

internal class CreateVirtualTableStmt : Statement
{
    public string Name = "";
    public string? Schema;
    public bool IfNotExists;
    public string ModuleName = "";
    public List<string> ModuleArgs = new();
}
