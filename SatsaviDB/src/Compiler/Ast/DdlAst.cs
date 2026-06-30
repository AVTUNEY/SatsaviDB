using System.Collections.Generic;

namespace SatsaviDB.Compiler;

public enum FkAction { NoAction, Cascade, SetNull, SetDefault, Restrict }

public class ColumnDef
{
    public string Name = "";
    public string? TypeName;
    public bool NotNull;
    public bool PrimaryKey;
    public bool Autoincrement;
    public bool Unique;
    public Expr? DefaultExpr;
    public string? Collation;
    public ConflictClause PkConflict;
    public Expr? CheckExpr;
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

public class TableConstraint
{
    public enum Kind { PrimaryKey, Unique, Check, ForeignKey }
    public Kind Type;
    public List<string> Columns = new();
    public Expr? CheckExpr;
    public string? FkTable;
    public List<string>? FkColumns;
    public FkAction FkOnDelete;
    public FkAction FkOnUpdate;
    public bool FkDeferrable;
    public bool FkInitiallyDeferred;
}

public class CreateTableStmt : Statement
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

public class DropTableStmt : Statement
{
    public string Table = "";
    public string? Schema;
    public bool IfExists;
    public bool IsView;
}

public class CreateIndexStmt : Statement
{
    public string Index = "";
    public string Table = "";
    public string? Schema;
    public bool IfNotExists;
    public bool Unique;
    public List<IndexedColumn> Columns = new();
    public Expr? Where;
}

public class IndexedColumn
{
    public Expr Expr = null!;
    public string? Collation;
    public bool Desc;
}

public class DropIndexStmt : Statement
{
    public string Index = "";
    public string? Schema;
    public bool IfExists;
}

public enum AlterAction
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

public class AlterTableStmt : Statement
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

public class CreateVirtualTableStmt : Statement
{
    public string Name = "";
    public string? Schema;
    public bool IfNotExists;
    public string ModuleName = "";
    public List<string> ModuleArgs = new();
}
