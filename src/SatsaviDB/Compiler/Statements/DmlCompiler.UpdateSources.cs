using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private const int UpdateSourceCursorBase = 50;
    private const JoinType OuterJoins = JoinType.Left | JoinType.Right | JoinType.Full;

    private static void PrepareUpdateSources(UpdateStmt update, DatabaseSchema schema)
    {
        if (update.From is not { Count: > 0 } from)
            return;
        if (from.Exists(static item => (item.Join & OuterJoins) != 0))
        {
            JoinUpdateSourcesInSubquery(update, schema);
            return;
        }

        foreach (FromItem item in from)
        {
            if (item.JoinOn == null)
                continue;
            update.Where = update.Where == null
                ? item.JoinOn
                : new Expr { Kind = ExprKind.Binary, Name = "AND", Args = new List<Expr> { item.JoinOn, update.Where } };
            item.JoinOn = null;
        }
    }

    private static void JoinUpdateSourcesInSubquery(UpdateStmt update, DatabaseSchema schema)
    {
        var reader = new Select { From = update.From!, Where = update.Where, Ctes = update.Ctes };
        foreach (var (_, value) in update.Sets)
            reader.Columns.Add(new ResultColumn { Expression = value });
        OuterJoinNormalization.MoveIntoDerivedTable(reader, reader.From.Count, schema);
        for (int i = 0; i < update.Sets.Count; i++)
            update.Sets[i] = (update.Sets[i].Col, reader.Columns[i].Expression!);
        update.Where = reader.Where;
        update.From = reader.From;
    }

    private static List<int> OpenUpdateSources(UpdateStmt update, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
    {
        var cursors = new List<int>();
        for (int i = 0; i < (update.From?.Count ?? 0); i++)
        {
            FromItem item = update.From![i];
            string? alias = item.Alias ?? item.TableName;
            int cursor = UpdateSourceCursorBase + i;
            if (item.TableName != null && item.SchemaName == null && ctx.CteDefs.TryGetValue(item.TableName, out var common))
            {
                b.AllocCursor(cursor + 1);
                b.AddOp2(Opcode.OpenDup, cursor, common.cursor);
                ctx.Tables.Add((alias!, common.ti, cursor));
            }
            else if (item.TableName != null && item.SubSelect == null &&
                     schema.FindTable(item.TableName, item.SchemaName ?? "main") is { IsView: false } table)
            {
                SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, cursor, table.RootPage > 0 ? table.RootPage : 1, table);
                ctx.Tables.Add((alias!, table, cursor));
            }
            else
            {
                TableInfo rows = PhysicalSelectCompiler.EmitSourceRows(item, cursor, update.Ctes, b, schema);
                ctx.Tables.Add((alias ?? rows.Name, rows, cursor));
            }

            cursors.Add(cursor);
        }

        return cursors;
    }
}
