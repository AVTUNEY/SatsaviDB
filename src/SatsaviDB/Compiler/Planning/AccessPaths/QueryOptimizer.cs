using System;
using System.Collections.Generic;
using System.Linq;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class QueryOptimizer
{
    public static Select Optimize(Select select, bool caseSensitiveLike = false, DatabaseSchema? schema = null)
    {
        var optimized = select;

        optimized = InlineSingleUseCtes(optimized, caseSensitiveLike);

        optimized = ExpandViewReferences(optimized, schema);

        optimized = FlattenSimpleDerivedTables(optimized, schema, caseSensitiveLike);

        optimized = PushPredicatesIntoDerivedSubqueries(optimized, caseSensitiveLike);

        optimized = CollapseSingleDerivedWrappers(optimized, schema);

        optimized = FlattenNonCorrelatedSubqueries(optimized, caseSensitiveLike);

        optimized = HoistScalarSubqueries(optimized);

        optimized = OptimizeInSubqueries(optimized, schema, caseSensitiveLike);

        optimized = PushGroupKeyHavingToWhere(optimized);

        optimized = NormalizeGroupByWithoutAggregates(optimized);

        optimized = ReorderPredicates(optimized);

        return optimized;
    }

    private static Select PushGroupKeyHavingToWhere(Select select)
    {
        if (select.GroupBy == null || select.GroupBy.Count == 0 || select.Having == null)
            return select;
        if (select.From == null || select.From.Count != 1)
            return select;
        var from = select.From[0];
        if (from.TableName == null ||
            from.SubSelect != null ||
            from.ValuesList != null ||
            from.FuncName != null ||
            from.Join != JoinType.None ||
            from.JoinOn != null ||
            from.JoinUsing != null)
        {
            return select;
        }
        if (SqlCompilerUtilities.ContainsAggCall(select.Having) || ContainsWindowCall(select.Having))
            return select;
        if (!IsSafeGroupKeyHavingPredicate(select.Having, select.GroupBy))
            return select;

        select.Where = select.Where == null
            ? CloneExpr(select.Having)
            : And(select.Where, CloneExpr(select.Having));
        select.Having = null;
        return select;
    }

    private static bool IsSafeGroupKeyHavingPredicate(Expr expr, List<Expr> groupBy)
    {
        switch (expr.Kind)
        {
            case ExprKind.Lit_Int:
            case ExprKind.Lit_Float:
            case ExprKind.Lit_String:
            case ExprKind.Lit_Blob:
            case ExprKind.Lit_Null:
            case ExprKind.Variable:
                return true;
            case ExprKind.Column:
            case ExprKind.Rowid:
                return groupBy.Any(groupExpr => IsSameGroupKeyExpression(expr, groupExpr));
            case ExprKind.Unary:
            case ExprKind.Binary:
            case ExprKind.IsNull:
            case ExprKind.IsNotNull:
            case ExprKind.Between:
            case ExprKind.In_List:
                return expr.Args != null && expr.Args.All(arg => IsSafeGroupKeyHavingPredicate(arg, groupBy));
            default:
                return false;
        }
    }

    private static bool IsSameGroupKeyExpression(Expr expr, Expr groupExpr)
    {
        if (expr.Kind == ExprKind.Column && groupExpr.Kind == ExprKind.Column)
        {
            if (!SqlIdentifier.Equals(expr.Name, groupExpr.Name))
                return false;
            return string.IsNullOrEmpty(expr.TableName) ||
                string.IsNullOrEmpty(groupExpr.TableName) ||
                SqlIdentifier.Equals(expr.TableName, groupExpr.TableName);
        }

        return ExpressionText.Same(ExprKey(expr), ExprKey(groupExpr));
    }

    private static Select NormalizeGroupByWithoutAggregates(Select select)
    {
        if (select.GroupBy == null || select.GroupBy.Count == 0)
            return select;
        if (select.Having != null)
            return select;
        if (select.Columns == null || select.Columns.Count == 0)
            return select;
        if (select.Prior != null || select.CompoundOp != CompoundOp.None)
            return select;
        if (select.WindowDefs != null && select.WindowDefs.Count > 0)
            return select;
        if (select.GroupBy.Any(SqlCompilerUtilities.ContainsAggCall))
            return select;
        if (select.OrderBy != null && select.OrderBy.Any(o => SqlCompilerUtilities.ContainsAggCall(o.Expr)))
            return select;

        var groupedExprs = new HashSet<string>(
            select.GroupBy.Select(ExprKey),
            ExpressionText.Comparer);
        var outputExprs = new HashSet<string>(ExpressionText.Comparer);

        foreach (var column in select.Columns)
        {
            if (column.IsStar || column.TableStar != null || column.Expression == null)
                return select;
            if (SqlCompilerUtilities.ContainsAggCall(column.Expression))
                return select;
            if (ContainsWindowCall(column.Expression))
                return select;
            string key = ExprKey(column.Expression);
            if (!groupedExprs.Contains(key))
                return select;
            outputExprs.Add(key);
        }

        if (!outputExprs.SetEquals(groupedExprs))
            return select;

        select.Distinct = true;
        select.GroupBy = null;
        return select;
    }

    private static string ExprKey(Expr expr) => StatementSerializer.ExprToSql(expr);

    private static Select ExpandViewReferences(Select select, DatabaseSchema? schema)
    {
        if (schema == null || select.From == null || select.From.Count == 0)
            return select;

        for (int i = 0; i < select.From.Count; i++)
        {
            var from = select.From[i];
            if (from.TableName == null ||
                from.SubSelect != null ||
                from.ValuesList != null ||
                from.FuncName != null)
            {
                continue;
            }

            var table = schema.FindTable(from.TableName, from.SchemaName ?? "main");
            if (table is not { IsView: true } || string.IsNullOrEmpty(table.ViewSql))
                continue;

            var viewSelect = new Parser(table.ViewSql).ParseSelect();
            NameResolver.Resolve(viewSelect, schema);
            SchemaQualifier.PrepareCommonTables(viewSelect, schema);
            select.From[i] = new FromItem
            {
                Alias = from.Alias ?? from.TableName,
                SubSelect = viewSelect,
                Join = from.Join,
                JoinOn = from.JoinOn,
                JoinUsing = from.JoinUsing == null ? null : new List<string>(from.JoinUsing),
            };
        }

        return select;
    }

    private static Select InlineSingleUseCtes(Select select, bool caseSensitiveLike)
    {
        if (select.Ctes == null || select.Ctes.Count == 0 || select.From == null || select.From.Count == 0)
            return select;

        var remaining = new List<CteDefinition>(select.Ctes.Count);
        bool changed = false;

        foreach (var cte in select.Ctes)
        {
            if (IsRecursiveCte(cte) || CteReferencedByOtherCtes(cte.Name, select.Ctes))
            {
                remaining.Add(cte);
                continue;
            }

            if (select.Ctes.Count > 1 && !ReferencesRecursiveCte(cte.Body, select.Ctes))
            {
                remaining.Add(cte);
                continue;
            }

            int fromRef = -1;
            int refCount = 0;
            for (int i = 0; i < select.From.Count; i++)
            {
                if (SqlIdentifier.Equals(select.From[i].TableName, cte.Name))
                {
                    refCount++;
                    fromRef = i;
                }
            }

            if (refCount != 1 || !CanInlineCteBody(cte.Body) || RenamesStarColumns(cte) ||
                ReferencedOutsideTopLevelFrom(select, cte.Name))
            {
                remaining.Add(cte);
                continue;
            }

            var original = select.From[fromRef];
            var body = CloneSelect(cte.Body, caseSensitiveLike);
            ApplyCteColumnAliases(body, cte.ColumnNames);
            select.From[fromRef] = new FromItem
            {
                Alias = original.Alias ?? cte.Name,
                SubSelect = body,
                Join = original.Join,
                JoinOn = original.JoinOn == null ? null : CloneExpr(original.JoinOn),
                JoinUsing = original.JoinUsing == null ? null : new List<string>(original.JoinUsing),
            };
            changed = true;
        }

        if (!changed)
            return select;

        select.Ctes = remaining.Count == 0 ? null : remaining;
        return select;
    }

    private static bool ReferencedOutsideTopLevelFrom(Select select, string tableName)
    {
        foreach (var item in select.From)
        {
            if (item.SubSelect != null && SelectMentionsTable(item.SubSelect, tableName))
                return true;
            if (ExprMentionsTable(item.JoinOn, tableName))
                return true;
        }

        return ClausesMentionTable(select, tableName) ||
               (select.Prior != null && SelectMentionsTable(select.Prior, tableName));
    }

    private static bool SelectMentionsTable(Select select, string tableName)
    {
        for (var current = select; current != null; current = current.Prior)
        {
            foreach (var item in current.From)
            {
                if (SqlIdentifier.Equals(item.TableName, tableName))
                    return true;
                if (item.SubSelect != null && SelectMentionsTable(item.SubSelect, tableName))
                    return true;
                if (ExprMentionsTable(item.JoinOn, tableName))
                    return true;
            }

            if (ClausesMentionTable(current, tableName))
                return true;
        }

        return false;
    }

    private static bool ClausesMentionTable(Select select, string tableName)
    {
        foreach (var column in select.Columns)
        {
            if (ExprMentionsTable(column.Expression, tableName))
                return true;
        }

        if (ExprMentionsTable(select.Where, tableName) || ExprMentionsTable(select.Having, tableName))
            return true;

        if (select.GroupBy != null)
        {
            foreach (var expr in select.GroupBy)
            {
                if (ExprMentionsTable(expr, tableName))
                    return true;
            }
        }

        if (select.OrderBy != null)
        {
            foreach (var item in select.OrderBy)
            {
                if (ExprMentionsTable(item.Expr, tableName))
                    return true;
            }
        }

        return false;
    }

    private static bool ExprMentionsTable(Expr? expr, string tableName)
    {
        if (expr == null)
            return false;
        if (expr.SubSelect != null && SelectMentionsTable(expr.SubSelect, tableName))
            return true;
        if (ExprMentionsTable(expr.LeftExpr, tableName) || ExprMentionsTable(expr.Filter, tableName))
            return true;
        if (expr.Args != null)
        {
            foreach (var arg in expr.Args)
            {
                if (ExprMentionsTable(arg, tableName))
                    return true;
            }
        }

        return false;
    }

    private static bool CanInlineCteBody(Select body)
    {
        if (body.Prior != null || body.CompoundOp != CompoundOp.None)
            return false;
        if (body.Ctes != null || body.WindowDefs != null)
            return false;
        if (body.Distinct || body.GroupBy != null || body.Having != null)
            return false;
        if (body.OrderBy != null || body.Limit != null || body.Offset != null)
            return false;
        foreach (var column in body.Columns)
        {
            if (column.Expression != null && SqlCompilerUtilities.ContainsAggCall(column.Expression))
                return false;
            if (column.Expression != null && ContainsWindowCall(column.Expression))
                return false;
        }
        if (body.Where != null && ContainsWindowCall(body.Where))
            return false;
        if (body.GroupBy != null && body.GroupBy.Any(ContainsWindowCall))
            return false;
        if (body.Having != null && ContainsWindowCall(body.Having))
            return false;
        if (body.OrderBy != null && body.OrderBy.Any(o => ContainsWindowCall(o.Expr)))
            return false;
        return true;
    }

    private static bool ContainsWindowCall(Expr expr)
    {
        if (expr.Over != null)
            return true;
        if (expr.Args != null && expr.Args.Any(ContainsWindowCall))
            return true;
        if (expr.Filter != null && ContainsWindowCall(expr.Filter))
            return true;
        if (expr.LeftExpr != null && ContainsWindowCall(expr.LeftExpr))
            return true;
        if (expr.SubSelect != null)
            return SelectContainsWindowCall(expr.SubSelect);
        return false;
    }

    private static bool SelectContainsWindowCall(Select select)
    {
        if (select.WindowDefs != null && select.WindowDefs.Count > 0)
            return true;
        if (select.Columns.Any(c => c.Expression != null && ContainsWindowCall(c.Expression)))
            return true;
        if (select.Where != null && ContainsWindowCall(select.Where))
            return true;
        if (select.GroupBy != null && select.GroupBy.Any(ContainsWindowCall))
            return true;
        if (select.Having != null && ContainsWindowCall(select.Having))
            return true;
        if (select.OrderBy != null && select.OrderBy.Any(o => ContainsWindowCall(o.Expr)))
            return true;
        return select.Prior != null && SelectContainsWindowCall(select.Prior);
    }

    private static bool IsRecursiveCte(CteDefinition cte) =>
        cte.Body.CompoundOp is CompoundOp.UnionAll or CompoundOp.Union &&
        cte.Body.Prior != null &&
        SelectReferencesTable(cte.Body, cte.Name);

    private static bool CteReferencedByOtherCtes(string cteName, List<CteDefinition> ctes)
    {
        foreach (var cte in ctes)
        {
            if (SqlIdentifier.Equals(cte.Name, cteName))
                continue;
            if (SelectReferencesTable(cte.Body, cteName))
                return true;
        }
        return false;
    }

    private static bool ReferencesRecursiveCte(Select body, List<CteDefinition> ctes)
    {
        foreach (var candidate in ctes)
        {
            if (IsRecursiveCte(candidate) && SelectReferencesTable(body, candidate.Name))
                return true;
        }

        return false;
    }

    private static bool SelectReferencesTable(Select select, string tableName)
    {
        if (select.From != null)
        {
            foreach (var from in select.From)
            {
                if (SqlIdentifier.Equals(from.TableName, tableName))
                    return true;
                if (from.SubSelect != null && SelectReferencesTable(from.SubSelect, tableName))
                    return true;
            }
        }
        if (select.Prior != null && SelectReferencesTable(select.Prior, tableName))
            return true;
        return false;
    }

    private static bool RenamesStarColumns(CteDefinition cte)
        => cte.ColumnNames is { Count: > 0 } &&
           cte.Body.Columns.Exists(static column => column.IsStar || column.Expression?.Kind == ExprKind.Star);

    private static void ApplyCteColumnAliases(Select body, List<string>? columnNames)
    {
        if (columnNames == null || columnNames.Count == 0)
            return;

        int n = Math.Min(columnNames.Count, body.Columns.Count);
        for (int i = 0; i < n; i++)
            body.Columns[i].Alias = columnNames[i];
    }

    private static Select CollapseSingleDerivedWrappers(Select select, DatabaseSchema? schema)
    {
        if (select.From == null || select.From.Count != 1)
            return select;
        if (select.Distinct || select.CompoundOp != CompoundOp.None || select.Prior != null)
            return select;
        if (select.GroupBy != null || select.Having != null || select.Where != null)
            return select;
        if (select.Ctes != null || select.WindowDefs != null)
            return select;

        var from = select.From[0];
        var sub = from.SubSelect;
        if (sub == null || from.Join != JoinType.None)
            return select;
        if (sub.CompoundOp != CompoundOp.None || sub.Prior != null)
            return select;
        if (sub.Distinct || (AggregatesOrWindows(select) && (ReshapesRows(sub) || sub.OrderBy != null)))
            return select;
        if ((select.Limit != null || select.Offset != null) && AggregatesOrWindows(sub) && sub.GroupBy == null)
            return select;
        if (sub.From.Count > 1 && select.Columns.Exists(static column => PhysicalSelectCompiler.HasWindowFunc(column.Expression)))
            return select;
        if (SubqueryComputesWindows(sub) && (select.OrderBy != null || !ProjectsPlainColumns(select.Columns)))
            return select;

        var outputMap = BuildDerivedOutputMap(sub);
        if (outputMap.Count == 0)
            return select;
        if (!CanCollapseWrapperColumns(select.Columns, from.Alias, outputMap) ||
            DerivedTableMerge.TurnsKeysIntoOrdinals(select, from.Alias, outputMap))
            return select;
        if (select.OrderBy != null && !CanRewriteOrderBy(select.OrderBy, from.Alias, outputMap))
            return select;
        if ((select.Limit != null || select.Offset != null) && (sub.Limit != null || sub.Offset != null))
            return select;
        if (select.OrderBy != null && sub.OrderBy != null)
            return select;

        var collapsed = CloneSelect(sub);
        collapsed.Columns = RewriteResultColumns(select.Columns, from.Alias, outputMap, true);
        if (select.OrderBy != null)
            collapsed.OrderBy = RewriteOrderBy(select.OrderBy, from.Alias, outputMap, true);
        collapsed.Limit = select.Limit != null ? CloneExpr(select.Limit) : collapsed.Limit;
        collapsed.Offset = select.Offset != null ? CloneExpr(select.Offset) : collapsed.Offset;
        collapsed.WithTies = select.WithTies;
        if (AggregateSourceIsolation.IsNeeded(collapsed, schema))
            return select;
        if (!string.IsNullOrEmpty(select.OriginalSql))
            collapsed.OriginalSql = select.OriginalSql;
        return collapsed;
    }

    private static bool AggregatesOrWindows(Select select)
    {
        foreach (var column in select.Columns)
            if (column.Expression != null &&
                (SqlCompilerUtilities.ContainsAggCall(column.Expression) || ContainsWindowCall(column.Expression)))
                return true;
        if (select.OrderBy != null)
            foreach (var item in select.OrderBy)
                if (SqlCompilerUtilities.ContainsAggCall(item.Expr) || ContainsWindowCall(item.Expr))
                    return true;
        return false;
    }

    private static bool SubqueryComputesWindows(Select sub)
    {
        foreach (var column in sub.Columns)
        {
            if (column.Expression != null && ContainsWindowCall(column.Expression))
                return true;
        }

        return false;
    }

    private static bool ProjectsPlainColumns(List<ResultColumn> columns)
    {
        foreach (var column in columns)
        {
            if (column.Expression is not { Kind: ExprKind.Column })
                return false;
        }

        return true;
    }

    private static bool ReshapesRows(Select sub)
        => sub.Distinct || sub.GroupBy != null || sub.Having != null || sub.Limit != null || sub.Offset != null ||
           sub.WindowDefs != null || AggregatesOrWindows(sub);

    private static Select FlattenSimpleDerivedTables(Select select, DatabaseSchema? schema, bool caseSensitiveLike)
    {
        if (select.From == null || select.From.Count == 0)
            return select;

        bool allowUnqualified = select.From.Count == 1;

        for (int i = 0; i < select.From.Count; i++)
        {
            var from = select.From[i];
            if (from.SubSelect == null)
                continue;

            from.SubSelect = Optimize(from.SubSelect, caseSensitiveLike);

            bool expandStar = SelectsAllColumnsOf(select.Columns, from.Alias);
            if (!CanFlattenSimpleDerivedTable(from.SubSelect, out var outputMap))
                continue;
            if (from.SubSelect.Where != null && i > 0 && !DerivedTableMerge.IsJoinedByEquality(select, from.Alias))
                continue;
            TableInfo? exposed = allowUnqualified ? null : ExposedTable(from.SubSelect.From[0], schema);
            if (ReadsUnmappedColumns(select, outputMap, exposed) ||
                DerivedTableMerge.TurnsKeysIntoOrdinals(select, from.Alias, outputMap))
                continue;
            if (expandStar && (select.From.Count != 1 || outputMap.Count != from.SubSelect.Columns.Count))
                continue;
            string? mergedAlias = from.SubSelect.From[0].Alias;
            bool renamesSource = allowUnqualified && string.IsNullOrEmpty(mergedAlias) && !string.IsNullOrEmpty(from.Alias) &&
                !SqlIdentifier.Equals(from.SubSelect.From[0].TableName, from.Alias);
            bool keepsSourceName = renamesSource && DerivedTableMerge.ReadsFromSubqueries(from.SubSelect);
            bool losesAlias = keepsSourceName ||
                (allowUnqualified && !string.IsNullOrEmpty(mergedAlias) && !SqlIdentifier.Equals(mergedAlias, from.Alias));
            if ((losesAlias || !DerivedTableMerge.KeepsNames(outputMap)) && DerivedTableMerge.ReadsFromSubqueries(select))
                continue;

            Expr? derivedWhere = from.SubSelect.Where == null ? null : CloneExpr(from.SubSelect.Where);
            if (!allowUnqualified &&
                !DerivedTableMerge.TryQualify(select, i, exposed, ref outputMap, ref derivedWhere))
                continue;

            if (renamesSource && !keepsSourceName)
                DerivedTableMerge.RenameSource(from.SubSelect.From[0].TableName, from.Alias!, outputMap, derivedWhere);

            var replacement = CloneFromItem(from.SubSelect.From[0], caseSensitiveLike);
            replacement.Join = from.Join;
            replacement.JoinUsing = from.JoinUsing != null ? new List<string>(from.JoinUsing) : null;
            replacement.JoinOn = RewriteExprWithDerivedMap(from.JoinOn, from.Alias, outputMap, false);
            if (!string.IsNullOrEmpty(from.Alias) && (!allowUnqualified || (string.IsNullOrEmpty(replacement.Alias) && !keepsSourceName)))
                replacement.Alias = from.Alias;

            select.Columns = RewriteResultColumns(select.Columns, from.Alias, outputMap, allowUnqualified);
            if (expandStar)
                select.Columns = ExpandStarToDerivedColumns(select.Columns, from.SubSelect.Columns);
            select.Where = RewriteExprWithDerivedMap(select.Where, from.Alias, outputMap, allowUnqualified);
            if (derivedWhere != null)
                select.Where = select.Where == null ? derivedWhere : And(derivedWhere, select.Where);
            select.GroupBy = RewriteExprList(select.GroupBy, from.Alias, outputMap, allowUnqualified);
            select.Having = RewriteExprWithDerivedMap(select.Having, from.Alias, outputMap, allowUnqualified);
            select.OrderBy = RewriteOrderBy(select.OrderBy, from.Alias, outputMap, allowUnqualified);

            for (int j = 0; j < select.From.Count; j++)
            {
                if (j == i)
                    continue;
                select.From[j].JoinOn = RewriteExprWithDerivedMap(select.From[j].JoinOn, from.Alias, outputMap, false);
            }

            select.From[i] = replacement;
        }

        return select;
    }

    private static TableInfo? ExposedTable(FromItem source, DatabaseSchema? schema)
        => source.TableName == null ? null : schema?.FindTable(source.TableName, source.SchemaName ?? "main");

    private static bool ReadsUnmappedColumns(Select select, Dictionary<string, Expr> outputMap, TableInfo? exposed)
    {
        bool Reads(Expr? expr) => HasUnmappedColumn(expr, outputMap, exposed);

        return select.Columns.Exists(column => Reads(column.Expression)) ||
               select.From.Exists(item => Reads(item.JoinOn)) ||
               Reads(select.Where) ||
               Reads(select.Having) ||
               select.GroupBy?.Exists(expr => Reads(expr) && !IsResultAlias(expr, select)) == true ||
               select.OrderBy?.Exists(item => Reads(item.Expr) && !IsResultAlias(item.Expr, select)) == true;
    }

    private static bool IsResultAlias(Expr expr, Select select)
        => expr.Kind == ExprKind.Column && expr.TableName == null &&
           select.Columns.Exists(column => SqlIdentifier.Equals(column.Alias, expr.Name));

    private static bool HasUnmappedColumn(Expr? expr, Dictionary<string, Expr> outputMap, TableInfo? exposed)
    {
        if (expr == null)
            return false;
        if (expr.Kind == ExprKind.Column)
            return string.IsNullOrEmpty(expr.TableName) &&
                   (exposed == null ? !outputMap.ContainsKey(expr.Name ?? "") : exposed.ColumnIndex(expr.Name ?? "") >= 0);
        return Operands(expr).Exists(operand => HasUnmappedColumn(operand, outputMap, exposed));
    }

    private static Select PushPredicatesIntoDerivedSubqueries(Select select, bool caseSensitiveLike)
    {
        if (select.From != null)
        {
            foreach (var from in select.From)
            {
                if (from.SubSelect != null)
                    from.SubSelect = Optimize(from.SubSelect, caseSensitiveLike);
            }
        }

        if (select.Where == null || select.From == null || select.From.Count == 0)
            return select;

        var conjuncts = SplitConjuncts(select.Where);
        if (conjuncts.Count == 0)
            return select;

        var remaining = new List<Expr>(conjuncts.Count);
        foreach (var predicate in conjuncts)
        {
            bool pushed = false;
            for (int i = 0; i < select.From.Count; i++)
            {
                var from = select.From[i];
                if (from.SubSelect == null)
                    continue;

                if (!CanPushIntoDerived(from, select, predicate, out var pushedExpr, out var targetHaving))
                    continue;

                if (targetHaving)
                {
                    from.SubSelect.Having = from.SubSelect.Having == null
                        ? pushedExpr
                        : And(from.SubSelect.Having, pushedExpr);
                }
                else
                {
                    from.SubSelect.Where = from.SubSelect.Where == null
                        ? pushedExpr
                        : And(from.SubSelect.Where, pushedExpr);
                }

                pushed = true;
                break;
            }

            if (!pushed)
                remaining.Add(predicate);
        }

        select.Where = CombineConjuncts(remaining);
        return select;
    }

    private static bool CanPushIntoDerived(
        FromItem from,
        Select outerSelect,
        Expr predicate,
        out Expr pushedExpr,
        out bool targetHaving)
    {
        pushedExpr = null!;
        targetHaving = false;

        var sub = from.SubSelect;
        if (sub == null || DerivedTableMerge.MayBeNullExtended(outerSelect, from))
            return false;

        if (sub.CompoundOp != CompoundOp.None || sub.Prior != null || sub.Distinct || sub.Limit != null || sub.Offset != null ||
            SubqueryComputesWindows(sub) || DerivedTableMerge.HasRightOrFullJoin(sub))
            return false;

        var alias = from.Alias;
        var outputMap = BuildDerivedOutputMap(sub);
        if (outputMap.Count == 0)
            return false;

        bool allowUnqualified = outerSelect.From.Count == 1;
        if (!ReferencesOnlyDerivedOutputs(predicate, alias, outputMap, allowUnqualified))
            return false;

        var substituted = SubstituteDerivedOutputs(predicate, alias, outputMap, allowUnqualified);
        if (substituted == null)
            return false;

        targetHaving = sub.GroupBy != null && sub.GroupBy.Count > 0;
        if (!targetHaving && SqlCompilerUtilities.ContainsAggCall(substituted))
            targetHaving = true;
        if (!targetHaving && AggregatesOrWindows(sub))
            return false;
        if (targetHaving && ReadsRowsAfterGrouping(sub, substituted))
            return false;

        pushedExpr = substituted;
        return true;
    }

    private static bool ReadsRowsAfterGrouping(Select grouped, Expr having)
    {
        Select filtered = grouped.ShallowCopy();
        filtered.Having = grouped.Having == null ? having : And(grouped.Having, having);
        return AggregateSourceIsolation.IsNeeded(filtered, null);
    }

    private static Dictionary<string, Expr> BuildDerivedOutputMap(Select sub)
    {
        var names = new List<string>(sub.Columns.Count);
        for (int i = 0; i < sub.Columns.Count; i++)
        {
            names.Add(sub.Columns[i].Alias ?? ExprToName(sub.Columns[i].Expression) ?? $"col{i}");
        }

        names = DerivedTableColumns.UniqueNames(names);
        var map = new Dictionary<string, Expr>(SqlIdentifier.Comparer);
        for (int i = 0; i < sub.Columns.Count; i++)
        {
            if (sub.Columns[i].Expression is { } expression)
                map.TryAdd(names[i], expression);
        }
        return map;
    }

    private static bool ReferencesOnlyDerivedOutputs(
        Expr expr,
        string? derivedAlias,
        Dictionary<string, Expr> outputMap,
        bool allowUnqualified)
    {
        if (expr.Kind == ExprKind.Column)
        {
            if (!string.IsNullOrEmpty(expr.TableName))
            {
                if (!SqlIdentifier.Equals(expr.TableName, derivedAlias))
                    return false;
            }
            else if (!allowUnqualified)
            {
                return false;
            }

            return outputMap.ContainsKey(expr.Name ?? "");
        }

        if (expr.Kind == ExprKind.Rowid || expr.SubSelect != null)
            return false;

        return Operands(expr).TrueForAll(
            operand => ReferencesOnlyDerivedOutputs(operand, derivedAlias, outputMap, allowUnqualified));
    }

    private static List<Expr> Operands(Expr expr)
    {
        var operands = new List<Expr>();
        void Add(Expr? operand)
        {
            if (operand != null)
                operands.Add(operand);
        }

        expr.Args?.ForEach(Add);
        Add(expr.LeftExpr);
        Add(expr.Filter);
        expr.Over?.PartitionBy?.ForEach(Add);
        expr.Over?.OrderBy?.ForEach(item => Add(item.Expr));
        Add(expr.Over?.FrameStartOffset);
        Add(expr.Over?.FrameEndOffset);
        return operands;
    }

    private static Expr? SubstituteDerivedOutputs(
        Expr expr,
        string? derivedAlias,
        Dictionary<string, Expr> outputMap,
        bool allowUnqualified)
    {
        if (expr.Kind == ExprKind.Column)
        {
            bool matches = !string.IsNullOrEmpty(expr.TableName)
                ? SqlIdentifier.Equals(expr.TableName, derivedAlias)
                : allowUnqualified;
            if (!matches)
                return null;
            if (!outputMap.TryGetValue(expr.Name ?? "", out var replacement))
                return null;
            return CloneExpr(replacement);
        }

        if (expr.Over != null || expr.Filter != null || expr.LeftExpr != null)
            return null;

        var clone = CloneExpr(expr);
        if (clone.Args != null)
        {
            for (int i = 0; i < clone.Args.Count; i++)
            {
                var rewritten = SubstituteDerivedOutputs(clone.Args[i], derivedAlias, outputMap, allowUnqualified);
                if (rewritten == null)
                    return null;
                clone.Args[i] = rewritten;
            }
            DerivedTableMerge.KeepComparisonCollation(expr, clone);
        }
        return clone;
    }

    private static List<Expr> SplitConjuncts(Expr expr)
    {
        var result = new List<Expr>();
        CollectConjuncts(expr, result);
        return result;
    }

    private static void CollectConjuncts(Expr expr, List<Expr> result)
    {
        if (expr.Kind == ExprKind.Binary &&
            SqlIdentifier.Equals(expr.Name, "AND") &&
            expr.Args?.Count == 2)
        {
            CollectConjuncts(expr.Args[0], result);
            CollectConjuncts(expr.Args[1], result);
            return;
        }

        result.Add(expr);
    }

    private static Expr? CombineConjuncts(List<Expr> conjuncts)
    {
        if (conjuncts.Count == 0)
            return null;
        Expr acc = conjuncts[0];
        for (int i = 1; i < conjuncts.Count; i++)
            acc = And(acc, conjuncts[i]);
        return acc;
    }

    private static Expr And(Expr left, Expr right) =>
        new()
        {
            Kind = ExprKind.Binary,
            Name = "AND",
            Args = new List<Expr> { left, right }
        };

    private static string? ExprToName(Expr? e)
    {
        if (e == null) return null;
        return e.Kind switch
        {
            ExprKind.Column => e.Name,
            ExprKind.Function => e.Name,
            ExprKind.Rowid => "rowid",
            ExprKind.Variable => e.VarName ?? $"?{e.VarNumber}",
            _ => null,
        };
    }

    private static Expr CloneExpr(Expr expr)
    {
        var copy = expr.ShallowCopy();
        copy.Args = expr.Args?.Select(CloneExpr).ToList();
        copy.Filter = expr.Filter != null ? CloneExpr(expr.Filter) : null;
        copy.LeftExpr = expr.LeftExpr != null ? CloneExpr(expr.LeftExpr) : null;
        return copy;
    }

    private static Select CloneSelect(Select select, bool caseSensitiveLike = false)
    {
        return new Select
        {
            OriginalSql = select.OriginalSql,
            Distinct = select.Distinct,
            All = select.All,
            Columns = select.Columns.Select(c => new ResultColumn
            {
                Expression = c.Expression == null ? null : CloneExpr(c.Expression),
                Alias = c.Alias,
                IsStar = c.IsStar,
                TableStar = c.TableStar
            }).ToList(),
            From = select.From.Select(f => CloneFromItem(f, caseSensitiveLike)).ToList(),
            Where = select.Where == null ? null : CloneExpr(select.Where),
            GroupBy = select.GroupBy == null ? null : select.GroupBy.Select(CloneExpr).ToList(),
            Having = select.Having == null ? null : CloneExpr(select.Having),
            OrderBy = select.OrderBy == null ? null : select.OrderBy.Select(o => new OrderByItem
            {
                Expr = CloneExpr(o.Expr),
                Desc = o.Desc,
                NullsFirst = o.NullsFirst,
                NullsLast = o.NullsLast
            }).ToList(),
            Limit = select.Limit == null ? null : CloneExpr(select.Limit),
            Offset = select.Offset == null ? null : CloneExpr(select.Offset),
            WithTies = select.WithTies,
            CompoundOp = select.CompoundOp,
            Prior = select.Prior == null ? null : CloneSelect(select.Prior, caseSensitiveLike),
            Ctes = select.Ctes,
            WindowDefs = select.WindowDefs
        };
    }

    private static FromItem CloneFromItem(FromItem from, bool caseSensitiveLike = false)
    {
        return new FromItem
        {
            TableName = from.TableName,
            SchemaName = from.SchemaName,
            Alias = from.Alias,
            SubSelect = from.SubSelect == null ? null : Optimize(from.SubSelect, caseSensitiveLike),
            ValuesList = from.ValuesList == null ? null : from.ValuesList.Select(r => r.Select(CloneExpr).ToList()).ToList(),
            ValuesColumns = from.ValuesColumns == null ? null : new List<string>(from.ValuesColumns),
            Join = from.Join,
            JoinOn = from.JoinOn == null ? null : CloneExpr(from.JoinOn),
            JoinUsing = from.JoinUsing == null ? null : new List<string>(from.JoinUsing),
            FuncName = from.FuncName,
            FuncArgs = from.FuncArgs == null ? null : from.FuncArgs.Select(CloneExpr).ToList(),
        };
    }

    private static Select FlattenNonCorrelatedSubqueries(Select select, bool caseSensitiveLike)
    {
        if (select.Where == null)
            return select;

        var where = OptimizeWhereExpr(select.Where, select, caseSensitiveLike);

        if (where != select.Where)
        {
            select.Where = where;
        }
        return select;
    }

    private static List<ResultColumn> ExpandStarToDerivedColumns(List<ResultColumn> columns, List<ResultColumn> derivedColumns)
    {
        var expanded = new List<ResultColumn>(columns.Count + derivedColumns.Count);
        foreach (var col in columns)
        {
            if (!col.IsStar && col.TableStar == null && col.Expression?.Kind != ExprKind.Star)
            {
                expanded.Add(col);
                continue;
            }

            foreach (var derived in derivedColumns)
                expanded.Add(new ResultColumn { Alias = derived.Alias, Expression = CloneExpr(derived.Expression!) });
        }
        return expanded;
    }

    private static bool SelectsAllColumnsOf(List<ResultColumn> columns, string? alias)
    {
        foreach (var col in columns)
        {
            if (col.IsStar)
                return true;
            string? starTable = col.TableStar ?? (col.Expression?.Kind == ExprKind.Star ? col.Expression.TableName ?? "" : null);
            if (starTable == null)
                continue;
            if (starTable.Length == 0 || SqlIdentifier.Equals(starTable, alias))
                return true;
        }
        return false;
    }

    private static bool CanFlattenSimpleDerivedTable(Select sub, out Dictionary<string, Expr> outputMap)
    {
        outputMap = new Dictionary<string, Expr>(SqlIdentifier.Comparer);

        if (sub.From == null || sub.From.Count != 1)
            return false;
        if (sub.CompoundOp != CompoundOp.None || sub.Prior != null)
            return false;
        if (sub.Distinct || sub.GroupBy != null || sub.Having != null)
            return false;
        if (sub.OrderBy != null || sub.Limit != null || sub.Offset != null)
            return false;
        if (sub.Ctes != null || sub.WindowDefs != null || AggregatesOrWindows(sub))
            return false;

        outputMap = BuildDerivedOutputMap(sub);
        return outputMap.Count > 0;
    }


    private static Expr OptimizeWhereExpr(Expr expr, Select select, bool caseSensitiveLike)
    {
        switch (expr.Kind)
        {
            case ExprKind.In_Select:
                return OptimizeInSelectExpr(expr, select);

            case ExprKind.Binary when SqlIdentifier.Equals(expr.Name, "AND"):
                if (expr.Args?.Count >= 2)
                {
                    var left = OptimizeWhereExpr(expr.Args[0], select, caseSensitiveLike);
                    var right = OptimizeWhereExpr(expr.Args[1], select, caseSensitiveLike);

                    if (left != expr.Args[0] || right != expr.Args[1])
                    {
                        return new Expr
                        {
                            Kind = ExprKind.Binary,
                            Name = "AND",
                            Args = new List<Expr> { left, right }
                        };
                    }
                }
                break;

            case ExprKind.Subquery:
                if (expr.SubSelect != null)
                {
                    expr.SubSelect = Optimize(expr.SubSelect, caseSensitiveLike);
                }
                break;
        }

        return expr;
    }

    private static Expr OptimizeInSelectExpr(Expr expr, Select outerSelect)
    {
        if (expr.SubSelect == null)
            return expr;

        bool isCorrelated = IsSubqueryCorrelated(expr.SubSelect, outerSelect);

        if (!isCorrelated)
        {
            expr.Name = expr.Name ?? "IN";
        }

        if (expr.SubSelect.Distinct &&
            expr.SubSelect.Limit == null &&
            expr.SubSelect.Offset == null)
        {
            expr.SubSelect.Distinct = false;
        }

        return expr;
    }

    private static Select HoistScalarSubqueries(Select select)
    {
        if (select.Where == null)
            return select;

        var where = HoistScalarSubqueriesInExpr(select.Where, select, out var hoistedSubqueries);

        if (hoistedSubqueries is null || hoistedSubqueries.Count == 0)
            return select;

        if (where != select.Where)
        {
            select.Where = where;
        }
        return select;
    }

    private static Expr HoistScalarSubqueriesInExpr(
        Expr expr,
        Select outerSelect,
        out List<(string Name, Select SubSelect)>? hoisted)
    {
        hoisted = null;

        if (expr.Kind == ExprKind.Subquery && expr.SubSelect != null)
        {
            bool isCorrelated = IsSubqueryCorrelated(expr.SubSelect, outerSelect);
            bool isScalar = IsScalarSubquery(expr.SubSelect);

            if (!isCorrelated && isScalar)
            {
                hoisted ??= new List<(string Name, Select SubSelect)>();
                expr.Name = $"_hoisted_scalar_{hoisted.Count}";
                hoisted.Add((expr.Name, expr.SubSelect));
            }
        }

        if (expr.Kind == ExprKind.Binary)
        {
            if (expr.Args?.Count >= 2)
            {
                var left = HoistScalarSubqueriesInExpr(expr.Args[0], outerSelect, out var leftHoisted);
                var right = HoistScalarSubqueriesInExpr(expr.Args[1], outerSelect, out var rightHoisted);

                if (leftHoisted != null)
                    (hoisted ??= new List<(string Name, Select SubSelect)>(leftHoisted.Count + (rightHoisted?.Count ?? 0))).AddRange(leftHoisted);
                if (rightHoisted != null)
                    (hoisted ??= new List<(string Name, Select SubSelect)>(rightHoisted.Count)).AddRange(rightHoisted);

                if (left != expr.Args[0] || right != expr.Args[1])
                {
                    return new Expr
                    {
                        Kind = ExprKind.Binary,
                        Name = expr.Name,
                        Args = new List<Expr> { left, right }
                    };
                }
            }
        }

        return expr;
    }

    private static Select OptimizeInSubqueries(Select select, DatabaseSchema? schema, bool caseSensitiveLike)
    {
        if (schema == null || select.Where == null || select.From == null || select.From.Count == 0)
            return select;
        if (select.From.Count != 1)
            return select;
        if (select.Distinct || select.GroupBy != null || select.Having != null || select.Prior != null ||
            select.CompoundOp != CompoundOp.None)
            return select;

        var conjuncts = new List<Expr>();
        CollectConjuncts(select.Where, conjuncts);
        if (!conjuncts.Exists(static conjunct => conjunct is { Kind: ExprKind.In_Select or ExprKind.Exists, Negated: false }) ||
            !ColumnReferenceQualifier.TryQualify(select, schema))
            return select;

        for (int i = 0; i < conjuncts.Count; i++)
        {
            if (!TryRewriteUniqueInSubqueryToJoin(select, conjuncts[i], schema, caseSensitiveLike, out var joinItem, out var replacementWhere) &&
                !TryRewriteUniqueExistsSubqueryToJoin(select, conjuncts[i], schema, caseSensitiveLike, out joinItem, out replacementWhere))
                continue;

            KeepStarsOnOuterTable(select);
            select.From.Add(joinItem);
            if (replacementWhere != null)
                conjuncts[i] = replacementWhere;
            else
                conjuncts.RemoveAt(i);
            select.Where = CombineConjuncts(conjuncts);
            return select;
        }

        return select;
    }

    private static void KeepStarsOnOuterTable(Select select)
    {
        string? outerName = select.From[0].Alias ?? select.From[0].TableName;
        foreach (var column in select.Columns)
        {
            if (!column.IsStar && column.Expression?.Kind != ExprKind.Star)
                continue;
            column.IsStar = false;
            column.Expression = null;
            column.TableStar = outerName;
        }
    }

    private static bool TryRewriteUniqueInSubqueryToJoin(
        Select outer,
        Expr expr,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        out FromItem joinItem,
        out Expr? replacementWhere)
    {
        joinItem = null!;
        replacementWhere = null;

        if (expr.Kind != ExprKind.In_Select || expr.Negated || expr.Args == null || expr.Args.Count != 1 ||
            expr.SubSelect == null)
            return false;

        var sub = expr.SubSelect;
        if (IsSubqueryCorrelated(sub, outer))
            return false;
        if (sub.From == null || sub.From.Count != 1 || sub.Columns == null || sub.Columns.Count != 1)
            return false;
        if (sub.Distinct || sub.GroupBy != null || sub.Having != null || sub.OrderBy != null ||
            sub.Limit != null || sub.Offset != null || sub.Prior != null || sub.CompoundOp != CompoundOp.None ||
            sub.Ctes != null || sub.WindowDefs != null || DerivedTableMerge.ContainsSubquery(sub.Where))
            return false;

        var subFrom = sub.From[0];
        if (subFrom.TableName == null || subFrom.SubSelect != null || subFrom.ValuesList != null ||
            subFrom.FuncName != null || subFrom.Join != JoinType.None || subFrom.JoinOn != null || subFrom.JoinUsing != null)
            return false;

        var subExpr = sub.Columns[0].Expression;
        if (subExpr == null || subExpr.Kind != ExprKind.Column || subExpr.Name == null)
            return false;
        if (BuildOuterTableNameSet(outer).Contains(subFrom.Alias ?? subFrom.TableName))
            return false;

        var subTable = schema.FindTable(subFrom.TableName, subFrom.SchemaName ?? "main");
        if (subTable == null || NamesCommonTable(outer, subFrom) ||
            !MatchesAtMostOneRow(expr.Args[0], outer, subTable, subExpr.Name, schema))
            return false;

        string alias = MakeUniqueAlias(subFrom.Alias ?? subFrom.TableName, outer);
        string outerAlias = outer.From[0].Alias ?? outer.From[0].TableName ?? "";
        if (string.IsNullOrEmpty(outerAlias))
            return false;

        var lhs = CloneExpr(expr.Args[0]);
        QualifyUnqualifiedColumns(lhs, outerAlias);

        var rhs = CloneExpr(subExpr);
        rhs.TableName = alias;

        var joinOn = new Expr
        {
            Kind = ExprKind.Binary,
            Name = "=",
            Args = new List<Expr> { lhs, rhs }
        };

        joinItem = CloneFromItem(subFrom, caseSensitiveLike);
        joinItem.Alias = alias;
        joinItem.Join = JoinType.Inner;
        joinItem.JoinOn = joinOn;
        joinItem.JoinUsing = null;

        if (sub.Where != null)
        {
            replacementWhere = QualifyUnqualifiedColumns(CloneExpr(sub.Where), alias);
            RequalifyTableColumns(replacementWhere, subFrom.Alias ?? subFrom.TableName, subFrom.TableName, alias);
        }
        return true;
    }

    private static bool TryRewriteUniqueExistsSubqueryToJoin(
        Select outer,
        Expr expr,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        out FromItem joinItem,
        out Expr? replacementWhere)
    {
        joinItem = null!;
        replacementWhere = null;

        if (expr.Kind != ExprKind.Exists || expr.Negated || expr.SubSelect == null)
            return false;

        var sub = expr.SubSelect;
        if (sub.From == null || sub.From.Count != 1 || sub.Where == null || AggregatesOrWindows(sub))
            return false;
        if (sub.Distinct || sub.GroupBy != null || sub.Having != null || sub.OrderBy != null ||
            sub.Limit != null || sub.Offset != null || sub.Prior != null || sub.CompoundOp != CompoundOp.None ||
            sub.Ctes != null || sub.WindowDefs != null || DerivedTableMerge.ContainsSubquery(sub.Where))
            return false;

        var subFrom = sub.From[0];
        if (subFrom.TableName == null || subFrom.SubSelect != null || subFrom.ValuesList != null ||
            subFrom.FuncName != null || subFrom.Join != JoinType.None || subFrom.JoinOn != null || subFrom.JoinUsing != null)
            return false;

        var subTable = schema.FindTable(subFrom.TableName, subFrom.SchemaName ?? "main");
        if (subTable == null || NamesCommonTable(outer, subFrom))
            return false;

        string outerAlias = outer.From[0].Alias ?? outer.From[0].TableName ?? "";
        if (string.IsNullOrEmpty(outerAlias))
            return false;

        string subAlias = subFrom.Alias ?? subFrom.TableName;
        var outerTables = BuildOuterTableNameSet(outer);
        if (outerTables.Contains(subAlias))
            return false;
        var subConjuncts = SplitConjuncts(sub.Where);
        for (int i = 0; i < subConjuncts.Count; i++)
        {
            var conjunct = subConjuncts[i];
            if (!TryExtractUniqueExistsJoinPredicate(conjunct, subAlias, subTable, outerTables,
                    out var innerColumnName, out var outerExpr) ||
                !MatchesAtMostOneRow(outerExpr, outer, subTable, innerColumnName, schema))
                continue;

            string alias = MakeUniqueAlias(subAlias, outer, "__exists_");
            var lhs = CloneExpr(outerExpr);
            QualifyUnqualifiedColumns(lhs, outerAlias);

            var rhs = new Expr
            {
                Kind = ExprKind.Column,
                TableName = alias,
                Name = innerColumnName
            };

            var joinOn = new Expr
            {
                Kind = ExprKind.Binary,
                Name = "=",
                Args = new List<Expr> { lhs, rhs }
            };

            var residuals = new List<Expr>(subConjuncts.Count - 1);
            for (int r = 0; r < subConjuncts.Count; r++)
            {
                if (r == i)
                    continue;
                var residual = CloneExpr(subConjuncts[r]);
                RequalifyTableColumns(residual, subAlias, subTable.Name, alias);
                residuals.Add(QualifyUnqualifiedColumns(residual, alias));
            }

            joinItem = CloneFromItem(subFrom, caseSensitiveLike);
            joinItem.Alias = alias;
            joinItem.Join = JoinType.Inner;
            joinItem.JoinOn = joinOn;
            joinItem.JoinUsing = null;
            replacementWhere = CombineConjuncts(residuals);
            return true;
        }

        return false;
    }

    private static bool TryExtractUniqueExistsJoinPredicate(
        Expr conjunct,
        string subAlias,
        TableInfo subTable,
        HashSet<string> outerTables,
        out string innerColumnName,
        out Expr outerExpr)
    {
        innerColumnName = "";
        outerExpr = null!;

        if (conjunct.Kind != ExprKind.Binary ||
            !SqlIdentifier.Equals(conjunct.Name, "=") ||
            conjunct.Args == null || conjunct.Args.Count != 2)
            return false;

        var lhs = conjunct.Args[0];
        var rhs = conjunct.Args[1];
        if (TryExtractUniqueExistsJoinSide(lhs, rhs, subAlias, subTable, outerTables,
                out innerColumnName, out outerExpr))
            return true;

        return TryExtractUniqueExistsJoinSide(rhs, lhs, subAlias, subTable, outerTables,
            out innerColumnName, out outerExpr);
    }

    private static bool TryExtractUniqueExistsJoinSide(
        Expr innerCandidate,
        Expr outerCandidate,
        string subAlias,
        TableInfo subTable,
        HashSet<string> outerTables,
        out string innerColumnName,
        out Expr outerExpr)
    {
        innerColumnName = "";
        outerExpr = null!;

        if (!TryGetSubqueryColumnName(innerCandidate, subAlias, subTable, out innerColumnName))
            return false;
        if (ExprReferencesTable(outerCandidate, subAlias) ||
            ExprReferencesTable(outerCandidate, subTable.Name))
            return false;
        if (!ExprReferencesAnyTable(outerCandidate, outerTables))
            return false;

        outerExpr = outerCandidate;
        return true;
    }

    private static bool TryGetSubqueryColumnName(Expr expr, string subAlias, TableInfo subTable, out string columnName)
    {
        columnName = "";
        if (expr.Kind != ExprKind.Column || string.IsNullOrEmpty(expr.Name))
            return false;
        if (!string.IsNullOrEmpty(expr.TableName) &&
            !SqlIdentifier.Equals(expr.TableName, subAlias) &&
            !SqlIdentifier.Equals(expr.TableName, subTable.Name))
            return false;
        if (subTable.ColumnIndex(expr.Name) < 0)
            return false;

        columnName = expr.Name;
        return true;
    }

    internal static void RequalifyTableColumns(Expr expr, string oldAlias, string? oldTableName, string newAlias)
    {
        if (expr.Kind == ExprKind.Column &&
            (SqlIdentifier.Equals(expr.TableName, oldAlias) ||
             SqlIdentifier.Equals(expr.TableName, oldTableName)))
        {
            expr.TableName = newAlias;
        }

        if (expr.Args != null)
        {
            foreach (var arg in expr.Args)
                RequalifyTableColumns(arg, oldAlias, oldTableName, newAlias);
        }

        if (expr.Filter != null)
            RequalifyTableColumns(expr.Filter, oldAlias, oldTableName, newAlias);
        if (expr.LeftExpr != null)
            RequalifyTableColumns(expr.LeftExpr, oldAlias, oldTableName, newAlias);
    }

    private static bool NamesCommonTable(Select select, FromItem item)
        => item.SchemaName == null && select.Ctes != null &&
           select.Ctes.Exists(cte => SqlIdentifier.Equals(cte.Name, item.TableName));

    private static bool MatchesAtMostOneRow(Expr compared, Select outer, TableInfo table, string columnName, DatabaseSchema schema)
    {
        var column = table.FindColumn(columnName);
        if (column == null)
            return false;
        if (column.IsRowidAlias)
            return true;
        if (!IndexInfo.IsBinaryCollation(column.Collation) || !IsUniqueSingleColumn(table, columnName, schema))
            return false;

        var source = outer.From[0];
        if (compared is not { Kind: ExprKind.Column, Name: { } comparedName, Collation: null } || source.TableName == null ||
            NamesCommonTable(outer, source) || schema.FindTable(source.TableName, source.SchemaName ?? "main") is not { IsView: false } outerTable ||
            outerTable.FindColumn(comparedName) is not { } outerColumn)
        {
            return false;
        }

        return IndexInfo.IsBinaryCollation(outerColumn.Collation) &&
               ExprCompiler.ColumnComparisonAffinity(outerColumn) == ExprCompiler.ColumnComparisonAffinity(column);
    }

    private static bool IsUniqueSingleColumn(TableInfo table, string columnName, DatabaseSchema schema)
    {
        var column = table.FindColumn(columnName);
        if (column == null)
            return false;
        if (column.PrimaryKey)
            return true;

        var indexes = schema.IndexesForTable(table);
        for (int i = 0; i < indexes.Count; i++)
        {
            var index = indexes[i];
            if (index.Unique && index.Columns.Count == 1 &&
                IndexUsability.IsFullColumnIndex(index) &&
                !index.HasCollatedKeyColumns &&
                SqlIdentifier.Equals(index.Columns[0], column.Name))
                return true;
        }

        return false;
    }

    private static string MakeUniqueAlias(string baseAlias, Select select, string prefix = "__in_")
    {
        var aliases = new HashSet<string>(SqlIdentifier.Comparer);
        foreach (var from in select.From)
        {
            if (!string.IsNullOrEmpty(from.Alias))
                aliases.Add(from.Alias);
            if (!string.IsNullOrEmpty(from.TableName))
                aliases.Add(from.TableName);
        }

        string alias = prefix + baseAlias;
        int suffix = 1;
        while (aliases.Contains(alias))
            alias = prefix + baseAlias + "_" + suffix++;
        return alias;
    }

    private static Expr QualifyUnqualifiedColumns(Expr expr, string alias)
    {
        if (expr.Kind == ExprKind.Column && string.IsNullOrEmpty(expr.TableName))
            expr.TableName = alias;

        if (expr.Args != null)
        {
            for (int i = 0; i < expr.Args.Count; i++)
                expr.Args[i] = QualifyUnqualifiedColumns(expr.Args[i], alias);
        }

        if (expr.Filter != null)
            expr.Filter = QualifyUnqualifiedColumns(expr.Filter, alias);
        if (expr.LeftExpr != null)
            expr.LeftExpr = QualifyUnqualifiedColumns(expr.LeftExpr, alias);
        return expr;
    }

    private static bool IsSubqueryCorrelated(Select subQuery, Select outerSelect)
    {
        if (outerSelect?.From == null || outerSelect.From.Count == 0)
            return false;

        var outerTables = BuildOuterTableNameSet(outerSelect);
        return ContainsOuterTableReferences(subQuery, outerTables);
    }

    private static HashSet<string> BuildOuterTableNameSet(Select outerSelect)
    {
        var outerTables = new HashSet<string>(SqlIdentifier.Comparer);
        foreach (var from in outerSelect.From)
        {
            if (!string.IsNullOrEmpty(from.Alias))
                outerTables.Add(from.Alias);
            else if (!string.IsNullOrEmpty(from.TableName))
                outerTables.Add(from.TableName);
        }

        return outerTables;
    }

    private static bool ContainsOuterTableReferences(Select select, HashSet<string> outerTables)
    {
        if (select.Where != null && ExprReferencesOuterTable(select.Where, outerTables))
            return true;

        if (select.Columns != null)
        {
            foreach (var resCol in select.Columns)
            {
                if (resCol.Expression != null && ExprReferencesOuterTable(resCol.Expression, outerTables))
                    return true;
            }
        }

        if (select.GroupBy != null)
        {
            foreach (var groupExpr in select.GroupBy)
            {
                if (ExprReferencesOuterTable(groupExpr, outerTables))
                    return true;
            }
        }

        if (select.Having != null && ExprReferencesOuterTable(select.Having, outerTables))
            return true;

        return false;
    }

    private static bool ExprReferencesAnyTable(Expr expr, HashSet<string> tableNames)
    {
        if (expr.Kind == ExprKind.Column && !string.IsNullOrEmpty(expr.TableName) && tableNames.Contains(expr.TableName))
            return true;

        if (expr.Args != null)
        {
            foreach (var arg in expr.Args)
            {
                if (ExprReferencesAnyTable(arg, tableNames))
                    return true;
            }
        }

        if (expr.Filter != null && ExprReferencesAnyTable(expr.Filter, tableNames))
            return true;
        if (expr.LeftExpr != null && ExprReferencesAnyTable(expr.LeftExpr, tableNames))
            return true;
        if (expr.SubSelect != null && ContainsOuterTableReferences(expr.SubSelect, tableNames))
            return true;

        return false;
    }

    private static bool ExprReferencesTable(Expr expr, string? tableName)
    {
        if (string.IsNullOrEmpty(tableName))
            return false;
        if (expr.Kind == ExprKind.Column && SqlIdentifier.Equals(expr.TableName, tableName))
            return true;

        if (expr.Args != null)
        {
            foreach (var arg in expr.Args)
            {
                if (ExprReferencesTable(arg, tableName))
                    return true;
            }
        }

        if (expr.Filter != null && ExprReferencesTable(expr.Filter, tableName))
            return true;
        if (expr.LeftExpr != null && ExprReferencesTable(expr.LeftExpr, tableName))
            return true;
        return expr.SubSelect != null && ContainsOuterTableReferences(expr.SubSelect,
            new HashSet<string>(SqlIdentifier.Comparer) { tableName });
    }

    private static bool ExprReferencesOuterTable(Expr expr, HashSet<string> outerTables)
    {
        if (expr == null)
            return false;

        if (expr.Kind == ExprKind.Column && !string.IsNullOrEmpty(expr.TableName))
        {
            if (outerTables.Contains(expr.TableName))
                return true;
        }

        if (expr.Args != null)
        {
            foreach (var arg in expr.Args)
            {
                if (ExprReferencesOuterTable(arg, outerTables))
                    return true;
            }
        }

        if (expr.SubSelect != null)
        {
            if (ContainsOuterTableReferences(expr.SubSelect, outerTables))
                return true;
        }

        return false;
    }

    private static bool IsScalarSubquery(Select select)
    {
        if (select?.Columns == null || select.Columns.Count != 1)
            return false;

        var resultCol = select.Columns[0];

        if (resultCol.Expression?.Kind == ExprKind.Function)
        {
            string funcName = resultCol.Expression.Name ?? "";
            return SqlIdentifier.Equals(funcName, "COUNT") ||
                   SqlIdentifier.Equals(funcName, "SUM") ||
                   SqlIdentifier.Equals(funcName, "AVG") ||
                   SqlIdentifier.Equals(funcName, "MAX") ||
                   SqlIdentifier.Equals(funcName, "MIN");
        }

        return false;
    }

    private static bool CanCollapseWrapperColumns(
        List<ResultColumn> columns,
        string? derivedAlias,
        Dictionary<string, Expr> outputMap)
    {
        foreach (var col in columns)
        {
            if (col.IsStar || col.Expression == null || col.Expression.Kind == ExprKind.Star)
                return false;
            if (!ReferencesOnlyDerivedOutputs(col.Expression, derivedAlias, outputMap, true))
                return false;
        }
        return true;
    }

    private static bool CanRewriteOrderBy(
        List<OrderByItem> orderBy,
        string? derivedAlias,
        Dictionary<string, Expr> outputMap)
    {
        foreach (var item in orderBy)
        {
            if (!ReferencesOnlyDerivedOutputs(item.Expr, derivedAlias, outputMap, true))
                return false;
        }
        return true;
    }

    private static List<ResultColumn> RewriteResultColumns(
        List<ResultColumn> columns,
        string? derivedAlias,
        Dictionary<string, Expr> outputMap,
        bool allowUnqualified)
    {
        var rewritten = new List<ResultColumn>(columns.Count);
        foreach (var col in columns)
        {
            Expr? expression = RewriteExprWithDerivedMap(col.Expression, derivedAlias, outputMap, allowUnqualified);
            rewritten.Add(new ResultColumn
            {
                Alias = col.Alias ?? NameLostByRewrite(col.Expression, expression),
                IsStar = col.IsStar,
                TableStar = col.TableStar,
                SourceName = col.SourceName,
                Expression = expression,
            });
        }
        return rewritten;
    }

    private static string? NameLostByRewrite(Expr? original, Expr? rewritten)
        => original?.Kind == ExprKind.Column &&
           !(rewritten?.Kind == ExprKind.Column && SqlIdentifier.Equals(original.Name, rewritten.Name))
            ? original.Name
            : null;

    private static List<Expr>? RewriteExprList(
        List<Expr>? expressions,
        string? derivedAlias,
        Dictionary<string, Expr> outputMap,
        bool allowUnqualified)
    {
        if (expressions == null)
            return null;

        var rewritten = new List<Expr>(expressions.Count);
        foreach (var expr in expressions)
            rewritten.Add(RewriteExprWithDerivedMap(expr, derivedAlias, outputMap, allowUnqualified)!);
        return rewritten;
    }

    private static List<OrderByItem>? RewriteOrderBy(
        List<OrderByItem>? orderBy,
        string? derivedAlias,
        Dictionary<string, Expr> outputMap,
        bool allowUnqualified)
    {
        if (orderBy == null)
            return null;

        var rewritten = new List<OrderByItem>(orderBy.Count);
        foreach (var item in orderBy)
        {
            rewritten.Add(new OrderByItem
            {
                Expr = RewriteExprWithDerivedMap(item.Expr, derivedAlias, outputMap, allowUnqualified)!,
                Desc = item.Desc,
                NullsFirst = item.NullsFirst,
                NullsLast = item.NullsLast
            });
        }
        return rewritten;
    }

    private static Expr? RewriteExprWithDerivedMap(
        Expr? expr,
        string? derivedAlias,
        Dictionary<string, Expr> outputMap,
        bool allowUnqualified)
    {
        if (expr == null)
            return null;

        var substituted = SubstituteDerivedOutputs(expr, derivedAlias, outputMap, allowUnqualified);
        if (substituted != null)
            return substituted;

        var clone = CloneExpr(expr);
        if (clone.Args != null)
        {
            for (int i = 0; i < clone.Args.Count; i++)
                clone.Args[i] = RewriteExprWithDerivedMap(clone.Args[i], derivedAlias, outputMap, allowUnqualified)!;
            DerivedTableMerge.KeepComparisonCollation(expr, clone);
        }

        if (clone.Filter != null)
            clone.Filter = RewriteExprWithDerivedMap(clone.Filter, derivedAlias, outputMap, allowUnqualified);
        if (clone.LeftExpr != null)
            clone.LeftExpr = RewriteExprWithDerivedMap(clone.LeftExpr, derivedAlias, outputMap, allowUnqualified);
        if (clone.Over != null)
        {
            WindowSpec window = clone.Over.ShallowCopy();
            window.PartitionBy = RewriteExprList(window.PartitionBy, derivedAlias, outputMap, allowUnqualified);
            window.OrderBy = RewriteOrderBy(window.OrderBy, derivedAlias, outputMap, allowUnqualified);
            window.FrameStartOffset = RewriteExprWithDerivedMap(window.FrameStartOffset, derivedAlias, outputMap, allowUnqualified);
            window.FrameEndOffset = RewriteExprWithDerivedMap(window.FrameEndOffset, derivedAlias, outputMap, allowUnqualified);
            clone.Over = window;
        }

        return clone;
    }

    private static Select ReorderPredicates(Select select)
    {
        if (select.Where == null)
            return select;

        var reordered = ClauseOptimizer.ReorderAndPredicates(select.Where);
        if (reordered != select.Where)
        {
            select.Where = reordered;
        }

        return select;
    }
}
