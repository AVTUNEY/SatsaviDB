using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static class AstCloner
{
    internal static Expr Clone(Expr source)
    {
        Expr copy = source.ShallowCopy();
        copy.Args = CloneList(source.Args, Clone);
        copy.LeftExpr = CloneOptional(source.LeftExpr);
        copy.Filter = CloneOptional(source.Filter);
        copy.Over = source.Over == null ? null : Clone(source.Over);
        copy.SubSelect = source.SubSelect == null ? null : Clone(source.SubSelect);
        return copy;
    }

    internal static WindowSpec Clone(WindowSpec source)
    {
        WindowSpec copy = source.ShallowCopy();
        copy.PartitionBy = CloneList(source.PartitionBy, Clone);
        copy.OrderBy = CloneList(source.OrderBy, Clone);
        copy.FrameStartOffset = CloneOptional(source.FrameStartOffset);
        copy.FrameEndOffset = CloneOptional(source.FrameEndOffset);
        return copy;
    }

    internal static Select Clone(Select source)
    {
        Select copy = source.ShallowCopy();
        copy.Columns = source.Columns.ConvertAll(Clone);
        copy.From = source.From.ConvertAll(Clone);
        copy.Where = CloneOptional(source.Where);
        copy.GroupBy = CloneList(source.GroupBy, Clone);
        copy.Having = CloneOptional(source.Having);
        copy.OrderBy = CloneList(source.OrderBy, Clone);
        copy.Limit = CloneOptional(source.Limit);
        copy.Offset = CloneOptional(source.Offset);
        copy.Prior = source.Prior == null ? null : Clone(source.Prior);
        copy.Ctes = CloneList(source.Ctes, Clone);
        copy.WindowDefs = CloneList(source.WindowDefs, static window => (window.Name, Clone(window.Spec)));
        return copy;
    }

    private static OrderByItem Clone(OrderByItem source)
    {
        OrderByItem copy = source.ShallowCopy();
        copy.Expr = Clone(source.Expr);
        return copy;
    }

    private static ResultColumn Clone(ResultColumn source)
    {
        ResultColumn copy = source.ShallowCopy();
        copy.Expression = CloneOptional(source.Expression);
        return copy;
    }

    private static FromItem Clone(FromItem source)
    {
        FromItem copy = source.ShallowCopy();
        copy.SubSelect = source.SubSelect == null ? null : Clone(source.SubSelect);
        copy.ValuesList = CloneList(source.ValuesList, static row => row.ConvertAll(Clone));
        copy.ValuesColumns = CloneList(source.ValuesColumns, static name => name);
        copy.JoinOn = CloneOptional(source.JoinOn);
        copy.JoinUsing = CloneList(source.JoinUsing, static name => name);
        copy.FuncArgs = CloneList(source.FuncArgs, Clone);
        return copy;
    }

    private static CteDefinition Clone(CteDefinition source)
    {
        CteDefinition copy = source.ShallowCopy();
        copy.ColumnNames = CloneList(source.ColumnNames, static name => name);
        copy.Body = Clone(source.Body);
        return copy;
    }

    private static Expr? CloneOptional(Expr? source) => source == null ? null : Clone(source);

    private static List<T>? CloneList<T>(List<T>? source, Converter<T, T> clone) => source?.ConvertAll(clone);
}
