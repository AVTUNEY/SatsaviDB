using System;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed class PhysicalCompileSession
{
    public PhysicalCompileSession(VdbeBuilder builder)
        : this(builder, null!)
    {
    }

    public PhysicalCompileSession(VdbeBuilder builder, DatabaseSchema schema)
    {
        Builder = builder;
        Schema = schema;
    }

    public VdbeBuilder Builder { get; }
    public DatabaseSchema Schema { get; }

    public CompileContext CreateSingleTableContext(Select select, TableInfo table, int cursor)
    {
        var ctx = new CompileContext
        {
            Builder = Builder,
            Schema = Schema
        };
        ctx.Tables.Add((select.From[0].Alias ?? select.From[0].TableName, table, cursor));
        return ctx;
    }

    public CompileContext CreateTableContext(IReadOnlyList<(FromItem From, TableInfo Table, int Cursor)> sources)
    {
        var ctx = new CompileContext
        {
            Builder = Builder,
            Schema = Schema
        };

        foreach (var (from, table, cursor) in sources)
            ctx.Tables.Add((from.Alias ?? from.TableName, table, cursor));

        return ctx;
    }

    public void OpenReadTable(TableInfo table, int cursor)
    {
        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        Builder.AllocCursor(cursor + 1);
        if (table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
        {
            Builder.AddOp4Str(Opcode.OpenRead, cursor, 0, 0, SchemaRouting.TableTag(table));
            return;
        }
        bool isAttached = !SqlIdentifier.Equals(table.Schema, "main");
        if (isAttached)
            Builder.AddOp4Str(Opcode.OpenRead, cursor, rootPage, 0, $"{table.Schema}.{table.Name}");
        else
            Builder.AddOp3(Opcode.OpenRead, cursor, rootPage, 0);
    }

    public void OpenReadIndex(string indexName, int cursor)
    {
        Builder.AllocCursor(cursor + 1);
        Builder.AddOp4Str(Opcode.OpenIndex, cursor, 0, 0, indexName);
    }

    public void OpenReadTableAndIndex(
        TableInfo table,
        string indexName,
        int tableCursor,
        int indexCursor)
    {
        OpenReadTable(table, tableCursor);
        OpenReadIndex(indexName, indexCursor);
    }
}
