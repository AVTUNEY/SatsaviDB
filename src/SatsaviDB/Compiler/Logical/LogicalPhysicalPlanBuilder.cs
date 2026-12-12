using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static class LogicalPhysicalPlanBuilder
{
    public static PhysicalPlanNode Build(BoundSelect select, DatabaseSchema? schema = null, bool caseSensitiveLike = false)
        => Build(new LogicalOptimizer().Optimize(select), schema, caseSensitiveLike);

    public static LogicalPhysicalPlanningResult BuildWithTrace(BoundSelect select, DatabaseSchema? schema = null, bool caseSensitiveLike = false)
    {
        var optimization = new LogicalOptimizer().OptimizeWithTrace(select);
        var physical = Build(optimization.OptimizedPlan, schema, caseSensitiveLike);
        return new LogicalPhysicalPlanningResult(optimization, physical);
    }

    public static PhysicalPlanNode Build(LogicalPlan plan, DatabaseSchema? schema = null, bool caseSensitiveLike = false)
    {
        LogicalPlanValidator.Validate(plan);
        var physical = BuildNode(plan.Root, schema, caseSensitiveLike);
        LogicalPhysicalPlanValidator.Validate(physical);
        if (schema != null)
            PlanCostEstimator.Estimate(physical, schema);
        return physical;
    }

    public static IReadOnlyList<ExplainPlanRow> Explain(BoundSelect select, DatabaseSchema? schema = null)
        => Explain(BuildWithTrace(select, schema));

    public static IReadOnlyList<ExplainPlanRow> Explain(LogicalPhysicalPlanningResult result)
    {
        var rows = new List<ExplainPlanRow>();
        int nextId = 0;

        int logicalRoot = ++nextId;
        rows.Add(new ExplainPlanRow(logicalRoot, 0, "LOGICAL OPTIMIZATION"));
        foreach (var step in result.Optimization.Steps)
        {
            int stepId = ++nextId;
            string changed = step.Changed ? "changed" : "unchanged";
            rows.Add(new ExplainPlanRow(stepId, logicalRoot, $"RULE {step.RuleName}: {changed}"));
        }

        int logicalPlanRoot = ++nextId;
        rows.Add(new ExplainPlanRow(logicalPlanRoot, 0, "LOGICAL PLAN"));
        EmitLogicalRows(result.Optimization.OptimizedPlan.Root, logicalPlanRoot, rows, ref nextId);

        int physicalRoot = ++nextId;
        rows.Add(new ExplainPlanRow(physicalRoot, 0, "PHYSICAL PLAN"));
        EmitPhysicalRows(result.PhysicalPlan, physicalRoot, rows, ref nextId);
        return rows;
    }

    private static void EmitLogicalRows(
        LogicalPlanNode node,
        int parent,
        List<ExplainPlanRow> rows,
        ref int nextId)
    {
        int id = ++nextId;
        rows.Add(new ExplainPlanRow(id, parent, FormatLogicalExplainDetail(node)));
        foreach (var child in node.Children)
            EmitLogicalRows(child, id, rows, ref nextId);
    }

    private static string FormatLogicalExplainDetail(LogicalPlanNode node)
    {
        if (!string.IsNullOrWhiteSpace(node.Detail))
            return $"LOGICAL {node.Detail}";

        return $"LOGICAL {node.Kind.ToString().ToUpperInvariant()}";
    }

    private static PhysicalPlanNode BuildNode(LogicalPlanNode node, DatabaseSchema? schema, bool caseSensitiveLike)
    {
        return node.Kind switch
        {
            LogicalPlanKind.Scan => BuildScan(node),
            LogicalPlanKind.Filter => BuildFilter(node, schema, caseSensitiveLike),
            LogicalPlanKind.Project => BuildProject(node, schema, caseSensitiveLike),
            LogicalPlanKind.Join => BuildJoin(node, schema, caseSensitiveLike),
            LogicalPlanKind.Sort => BuildSort(node, schema, caseSensitiveLike),
            LogicalPlanKind.Limit => BuildLimit(node, schema, caseSensitiveLike),
            LogicalPlanKind.Aggregate => BuildAggregate(node, schema, caseSensitiveLike),
            LogicalPlanKind.Distinct => BuildDistinct(node, schema, caseSensitiveLike),
            _ => throw new SatsaviException($"logical physical planning failure: unsupported node kind {node.Kind}"),
        };
    }

    private static PhysicalPlanNode BuildScan(LogicalPlanNode node)
    {
        if (node.Table == null)
            throw new SatsaviException("logical physical planning failure: scan has no table");

        var physical = new PhysicalPlanNode(
            PhysicalPlanKind.TableScan,
            $"SCAN {node.Table.TableName} AS {node.Table.BindingName}")
        {
            Table = node.Table.Table,
        };
        AddRowidOrdering(physical, node.Table.Table);
        return physical;
    }

    private static PhysicalPlanNode BuildFilter(LogicalPlanNode node, DatabaseSchema? schema, bool caseSensitiveLike)
    {
        var child = node.Children[0].Kind == LogicalPlanKind.Scan &&
            TryBuildRowidAccessPath(node.Children[0], node.Predicate, out var rowidAccess)
                ? rowidAccess
                : node.Children[0].Kind == LogicalPlanKind.Scan &&
                  schema != null &&
                  TryBuildIndexAccessPath(node.Children[0], node.Predicate, schema, caseSensitiveLike, out var indexAccess)
                    ? indexAccess
                    : BuildNode(node.Children[0], schema, caseSensitiveLike);
        var physical = new PhysicalPlanNode(
            PhysicalPlanKind.Filter,
            $"FILTER {ExpressionName(node.Predicate)}")
        {
            Predicate = node.Predicate?.Source,
        }.Add(child);
        CopyPhysicalProperties(child, physical);
        return physical;
    }

    private static PhysicalPlanNode BuildProject(LogicalPlanNode node, DatabaseSchema? schema, bool caseSensitiveLike)
    {
        var child = BuildNode(node.Children[0], schema, caseSensitiveLike);
        var physical = new PhysicalPlanNode(
            PhysicalPlanKind.Project,
            $"PROJECT {node.Projections.Count} column(s)")
            .Add(child);
        CopyPhysicalProperties(child, physical);
        return physical;
    }

    private static PhysicalPlanNode BuildSort(LogicalPlanNode node, DatabaseSchema? schema, bool caseSensitiveLike)
    {
        if (schema != null &&
            TryBuildOrderingIndexScan(node, schema, out var orderedScan))
        {
            return orderedScan;
        }

        var child = BuildNode(node.Children[0], schema, caseSensitiveLike);
        if (OrderingSatisfies(
                child.Properties.ProvidedOrdering,
                child.Properties.EqualityColumns,
                node.OrderBy))
        {
            return child;
        }

        var physical = new PhysicalPlanNode(
            PhysicalPlanKind.Sort,
            $"SORT {DescribeOrderBy(node)}")
            .Add(child);
        AddOrdering(physical, node.OrderBy);
        return physical;
    }

    private static bool TryBuildOrderingIndexScan(
        LogicalPlanNode sort,
        DatabaseSchema schema,
        out PhysicalPlanNode physical)
    {
        physical = null!;
        if (sort.Children.Count != 1 || sort.Children[0].Kind != LogicalPlanKind.Scan)
            return false;

        var scan = sort.Children[0];
        if (scan.Table == null || sort.OrderBy.Count == 0)
            return false;

        var table = scan.Table.Table;
        IndexInfo? best = null;
        foreach (var index in schema.IndexesForTable(table))
        {
            if (!IndexUsability.IsFullColumnIndex(index) ||
                !IndexOrderingSatisfies(index, table, sort.OrderBy))
                continue;

            if (best == null || CompareGroupingIndexes(index, best) < 0)
                best = index;
        }

        if (best == null)
            return false;

        var plan = new QueryPlan
        {
            Type = QueryPlan.PlanType.FullScan,
            IndexName = best.Name,
        };
        physical = new PhysicalPlanNode(
            PhysicalPlanKind.IndexScan,
            $"INDEX SCAN {table.Name} USING {best.Name}")
        {
            Table = table,
            AccessPath = plan,
        };
        AddIndexProperties(physical, best, table);
        return true;
    }

    private static PhysicalPlanNode BuildLimit(LogicalPlanNode node, DatabaseSchema? schema, bool caseSensitiveLike)
    {
        var child = BuildNode(node.Children[0], schema, caseSensitiveLike);
        var physical = new PhysicalPlanNode(
            PhysicalPlanKind.Limit,
            "LIMIT/OFFSET")
            .Add(child);
        CopyPhysicalProperties(child, physical);
        return physical;
    }

    private static PhysicalPlanNode BuildAggregate(LogicalPlanNode node, DatabaseSchema? schema, bool caseSensitiveLike)
    {
        var child = schema != null &&
            TryBuildGroupingOrderedAccessPath(node.Children[0], node.GroupBy, schema, caseSensitiveLike, out var orderedChild)
                ? orderedChild
                : BuildNode(node.Children[0], schema, caseSensitiveLike);
        var strategy = ChooseAggregateStrategy(node, child);
        var detail = node.GroupBy.Count == 0
            ? $"{AggregateStrategyName(strategy)} AGGREGATE global"
            : $"{AggregateStrategyName(strategy)} AGGREGATE group by {DescribeGroupBy(node)}";
        var physical = new PhysicalPlanNode(
            PhysicalPlanKind.Aggregate,
            detail)
        {
            Predicate = node.Predicate?.Source,
            AggregateStrategy = strategy,
        }.Add(child);

        if (strategy == PhysicalAggregateStrategy.Streaming)
            AddStreamingAggregateProperties(physical, child, node.GroupBy);

        return physical;
    }

    private static PhysicalAggregateStrategy ChooseAggregateStrategy(LogicalPlanNode node, PhysicalPlanNode child)
    {
        if (node.GroupBy.Count == 0)
            return PhysicalAggregateStrategy.Scalar;

        return GroupingOrderingSatisfies(
            child.Properties.ProvidedOrdering,
            child.Properties.EqualityColumns,
            node.GroupBy)
                ? PhysicalAggregateStrategy.Streaming
                : PhysicalAggregateStrategy.Hash;
    }

    private static PhysicalPlanNode BuildDistinct(LogicalPlanNode node, DatabaseSchema? schema, bool caseSensitiveLike)
    {
        var child = BuildNode(node.Children[0], schema, caseSensitiveLike);
        return new PhysicalPlanNode(
            PhysicalPlanKind.Distinct,
            "DISTINCT")
            .Add(child);
    }

    private static PhysicalPlanNode BuildJoin(LogicalPlanNode node, DatabaseSchema? schema, bool caseSensitiveLike)
    {
        var left = BuildNode(node.Children[0], schema, caseSensitiveLike);
        var right = BuildNode(node.Children[1], schema, caseSensitiveLike);
        var kind = ChooseJoinKind(node);
        return new PhysicalPlanNode(
            kind,
            $"{PhysicalJoinName(kind)} {JoinName(node.JoinType)}")
        {
            Predicate = node.Predicate?.Source,
        }.Add(left).Add(right);
    }

    private static PhysicalPlanKind ChooseJoinKind(LogicalPlanNode node)
    {
        if (IsInnerLikeJoin(node.JoinType) &&
            node.Predicate != null &&
            ContainsEqualityBetween(node.Predicate, node.Children[0], node.Children[1]))
        {
            return PhysicalPlanKind.HashJoin;
        }

        return PhysicalPlanKind.NestedLoopJoin;
    }

    private static bool TryBuildRowidAccessPath(
        LogicalPlanNode scan,
        BoundExpression? predicate,
        out PhysicalPlanNode physical)
    {
        physical = null!;
        if (scan.Table == null || predicate == null)
            return false;

        var table = scan.Table.Table;
        if (table.WithoutRowid)
            return false;

        int pkIndex = table.PkColumnIndex;
        if (pkIndex < 0)
        {
            for (int i = 0; i < table.Columns.Count; i++)
            {
                if (QueryPlanningHelpers.IsIntegerPrimaryKey(table.Columns[i]))
                {
                    pkIndex = i;
                    break;
                }
            }
        }

        if (pkIndex < 0 ||
            pkIndex >= table.Columns.Count ||
            !QueryPlanningHelpers.IsIntegerPrimaryKey(table.Columns[pkIndex]))
        {
            return false;
        }

        var terms = new List<RowidPredicateTerm>();
        CollectRowidPredicateTerms(predicate, scan.Table, pkIndex, terms);
        if (terms.Count == 0)
            return false;

        foreach (var term in terms)
        {
            if (term.Op == "=")
            {
                var plan = new QueryPlan
                {
                    Type = QueryPlan.PlanType.RowidEquality,
                    EqualityTerm = term.WhereTerm,
                };
                plan.UsedTerms.Add(term.WhereTerm);
                PopulateRemainingTerms(plan, predicate.Source);
                physical = new PhysicalPlanNode(
                    PhysicalPlanKind.RowidSeek,
                    $"ROWID SEEK {table.Name}")
                {
                    Table = table,
                    AccessPath = plan,
                };
                AddRowidOrdering(physical, table);
                return true;
            }
        }

        RowidPredicateTerm? lower = null;
        RowidPredicateTerm? upper = null;
        foreach (var term in terms)
        {
            if (term.Op == ">" || term.Op == ">=")
                lower = term;
            else if (term.Op == "<" || term.Op == "<=")
                upper = term;
        }

        if (lower == null && upper == null)
            return false;

        var rangePlan = new QueryPlan
        {
            Type = QueryPlan.PlanType.RowidRange,
            LowerBound = lower?.WhereTerm,
            LowerOp = lower?.Op,
            UpperBound = upper?.WhereTerm,
            UpperOp = upper?.Op,
        };
        if (lower != null)
            rangePlan.UsedTerms.Add(lower.Value.WhereTerm);
        if (upper != null)
            rangePlan.UsedTerms.Add(upper.Value.WhereTerm);
        PopulateRemainingTerms(rangePlan, predicate.Source);

        physical = new PhysicalPlanNode(
            PhysicalPlanKind.RowidRangeScan,
            $"ROWID RANGE SCAN {table.Name}")
        {
            Table = table,
            AccessPath = rangePlan,
        };
        AddRowidOrdering(physical, table);
        return true;
    }

    private static bool TryBuildIndexAccessPath(
        LogicalPlanNode scan,
        BoundExpression? predicate,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        out PhysicalPlanNode physical)
    {
        physical = null!;
        if (scan.Table == null || predicate == null)
            return false;

        var table = scan.Table.Table;
        IndexAccessCandidate? best = null;
        foreach (var index in schema.IndexesForTable(table))
        {
            if (index.ColumnIndexes.Count == 0 ||
                IndexUsability.HasExpressionColumns(index) ||
                !IndexUsability.IsPartialPredicateImplied(index, predicate.Source, scan.Table.BindingName))
                continue;

            if (!TryBuildIndexPrefixPlan(predicate, scan.Table, index, caseSensitiveLike, out var plan))
                continue;

            var kind = plan.Type switch
            {
                QueryPlan.PlanType.IndexEquality => PhysicalPlanKind.IndexSeek,
                QueryPlan.PlanType.IndexIsNull => PhysicalPlanKind.IndexSeek,
                QueryPlan.PlanType.IndexRange => PhysicalPlanKind.IndexRangeScan,
                QueryPlan.PlanType.IndexMultiPoint => PhysicalPlanKind.IndexMultiPointScan,
                QueryPlan.PlanType.IndexLikePrefixRange => PhysicalPlanKind.IndexLikePrefixRangeScan,
                _ => PhysicalPlanKind.TableScan,
            };
            if (kind == PhysicalPlanKind.TableScan)
                continue;

            var candidate = new IndexAccessCandidate(index, plan, kind, EstimateIndexCandidateRows(index, plan));
            if (best == null || CompareIndexCandidates(candidate, best.Value) < 0)
                best = candidate;
        }

        if (best == null)
            return false;

        var detail = best.Value.Kind == PhysicalPlanKind.IndexSeek
            ? $"INDEX SEEK {table.Name} USING {best.Value.Index.Name}"
            : $"INDEX RANGE SCAN {table.Name} USING {best.Value.Index.Name}";
        physical = new PhysicalPlanNode(best.Value.Kind, detail)
        {
            Table = table,
            AccessPath = best.Value.Plan,
        };
        AddIndexProperties(physical, best.Value.Index, table);
        return true;
    }

    private static bool TryBuildGroupingOrderedAccessPath(
        LogicalPlanNode node,
        IReadOnlyList<BoundExpression> groupBy,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        out PhysicalPlanNode physical)
    {
        physical = null!;
        if (groupBy.Count == 0)
            return false;

        if (node.Kind == LogicalPlanKind.Filter &&
            node.Children.Count == 1 &&
            node.Children[0].Kind == LogicalPlanKind.Scan &&
            TryBuildIndexAccessPath(node.Children[0], node.Predicate, schema, caseSensitiveLike, out var indexAccess) &&
            GroupingOrderingSatisfies(
                indexAccess.Properties.ProvidedOrdering,
                indexAccess.Properties.EqualityColumns,
                groupBy))
        {
            physical = new PhysicalPlanNode(
                PhysicalPlanKind.Filter,
                $"FILTER {ExpressionName(node.Predicate)}")
            {
                Predicate = node.Predicate?.Source,
            }.Add(indexAccess);
            CopyPhysicalProperties(indexAccess, physical);
            return true;
        }

        if (node.Kind != LogicalPlanKind.Scan || node.Table == null)
            return false;

        var table = node.Table.Table;
        IndexInfo? best = null;
        foreach (var index in schema.IndexesForTable(table))
        {
            if (IndexUsability.IsFullColumnIndex(index) &&
                !index.HasCollatedKeyColumns &&
                IndexOrderingMatchesGroupBy(index, table, groupBy) &&
                (best == null || CompareGroupingIndexes(index, best) < 0))
            {
                best = index;
            }
        }

        if (best == null)
            return false;

        var plan = new QueryPlan
        {
            Type = QueryPlan.PlanType.FullScan,
            IndexName = best.Name,
        };
        physical = new PhysicalPlanNode(
            PhysicalPlanKind.IndexScan,
            $"INDEX SCAN {table.Name} USING {best.Name}")
        {
            Table = table,
            AccessPath = plan,
        };
        AddIndexProperties(physical, best, table);
        return true;
    }

    private static void CopyPhysicalProperties(PhysicalPlanNode from, PhysicalPlanNode to)
    {
        foreach (var ordering in from.Properties.ProvidedOrdering)
        {
            to.Properties.ProvidedOrdering.Add(new PhysicalOrdering
            {
                Column = ordering.Column,
                Descending = ordering.Descending,
            });
        }

        foreach (var column in from.Properties.CoveredColumns)
            AddCoveredColumn(to, column);

        foreach (var column in from.Properties.EqualityColumns)
            AddEqualityColumn(to, column);

        to.Properties.ReadsFromIndex = from.Properties.ReadsFromIndex;
    }

    private static void AddOrdering(PhysicalPlanNode node, IEnumerable<BoundOrderBy> orderBy)
    {
        foreach (var item in orderBy)
        {
            if (item.Expression.Column == null)
                continue;

            node.Properties.ProvidedOrdering.Add(new PhysicalOrdering
            {
                Column = ToPhysicalColumn(item.Expression.Column),
                Descending = item.Descending,
            });
        }
    }

    private static void AddRowidOrdering(PhysicalPlanNode node, TableInfo table)
    {
        int pkIndex = table.PkColumnIndex;
        if (pkIndex < 0)
        {
            for (int i = 0; i < table.Columns.Count; i++)
            {
                if (QueryPlanningHelpers.IsIntegerPrimaryKey(table.Columns[i]))
                {
                    pkIndex = i;
                    break;
                }
            }
        }

        if (pkIndex >= 0 && pkIndex < table.Columns.Count)
        {
            node.Properties.ProvidedOrdering.Add(new PhysicalOrdering
            {
                Column = new PhysicalColumnReference(table.Name, table.Columns[pkIndex].Name, pkIndex),
            });
        }
    }

    private static void AddIndexProperties(PhysicalPlanNode node, IndexInfo index, TableInfo table)
    {
        node.Properties.ReadsFromIndex = true;
        bool scansInIndexOrder = node.Kind switch
        {
            PhysicalPlanKind.IndexLikePrefixRangeScan => false,
            PhysicalPlanKind.IndexMultiPointScan =>
                AreSortableInValues(node.AccessPath?.InValues) && IsAscendingIndex(index) && index.KeyCollation(0) == null,
            _ => true,
        };

        for (int i = 0; i < index.Columns.Count; i++)
        {
            var columnName = index.Columns[i];
            var columnIndex = i < index.ColumnIndexes.Count ? index.ColumnIndexes[i] : table.Columns.FindIndex(c =>
                string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase));
            var column = new PhysicalColumnReference(table.Name, columnName, columnIndex);
            AddCoveredColumn(node, column);
            if (scansInIndexOrder)
            {
                node.Properties.ProvidedOrdering.Add(new PhysicalOrdering
                {
                    Column = column,
                    Descending = i < index.Descending.Count && index.Descending[i],
                });
            }
        }

        if (node.AccessPath?.IndexPrefixTerms != null)
        {
            foreach (var term in node.AccessPath.IndexPrefixTerms)
            {
                if (!string.Equals(term.Op, "=", StringComparison.OrdinalIgnoreCase))
                    continue;

                int columnIndex = table.Columns.FindIndex(c =>
                    string.Equals(c.Name, term.ColName, StringComparison.OrdinalIgnoreCase));
                if (columnIndex >= 0)
                    AddEqualityColumn(node, new PhysicalColumnReference(table.Name, term.ColName, columnIndex));
            }
        }

        AddRowidCoveredColumn(node, table);
    }

    private static void AddRowidCoveredColumn(PhysicalPlanNode node, TableInfo table)
    {
        int pkIndex = table.PkColumnIndex;
        if (pkIndex < 0)
        {
            for (int i = 0; i < table.Columns.Count; i++)
            {
                if (QueryPlanningHelpers.IsIntegerPrimaryKey(table.Columns[i]))
                {
                    pkIndex = i;
                    break;
                }
            }
        }

        if (pkIndex < 0)
            return;

        AddCoveredColumn(node, new PhysicalColumnReference(table.Name, table.Columns[pkIndex].Name, pkIndex));
    }

    private static void AddCoveredColumn(PhysicalPlanNode node, PhysicalColumnReference column)
    {
        foreach (var existing in node.Properties.CoveredColumns)
        {
            if (SamePhysicalColumn(existing, column))
                return;
        }

        node.Properties.CoveredColumns.Add(column);
    }

    private static void AddEqualityColumn(PhysicalPlanNode node, PhysicalColumnReference column)
    {
        foreach (var existing in node.Properties.EqualityColumns)
        {
            if (SamePhysicalColumn(existing, column))
                return;
        }

        node.Properties.EqualityColumns.Add(column);
    }

    private static PhysicalColumnReference ToPhysicalColumn(BoundColumn column)
        => new(column.Table.TableName, column.ColumnName, column.ColumnIndex);

    private static bool SamePhysicalColumn(PhysicalColumnReference left, PhysicalColumnReference right)
        => left.ColumnIndex == right.ColumnIndex &&
           string.Equals(left.TableName, right.TableName, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(left.ColumnName, right.ColumnName, StringComparison.OrdinalIgnoreCase);

    private static bool OrderingSatisfies(
        IReadOnlyList<PhysicalOrdering> provided,
        IReadOnlyList<PhysicalColumnReference> equalityColumns,
        IReadOnlyList<BoundOrderBy> required)
    {
        if (required.Count == 0)
            return true;

        int providedIndex = 0;
        int requiredIndex = 0;
        while (requiredIndex < required.Count)
        {
            var expression = required[requiredIndex].Expression;
            if (expression.Column == null || !IsBinaryOrderColumn(expression))
                return false;

            var requiredColumn = ToPhysicalColumn(expression.Column);
            if (ContainsPhysicalColumn(equalityColumns, requiredColumn))
            {
                requiredIndex++;
                continue;
            }

            while (providedIndex < provided.Count &&
                   ContainsPhysicalColumn(equalityColumns, provided[providedIndex].Column))
            {
                providedIndex++;
            }

            if (providedIndex >= provided.Count)
                return false;

            if (provided[providedIndex].Descending != required[requiredIndex].Descending)
                return false;

            if (!SamePhysicalColumn(provided[providedIndex].Column, requiredColumn))
                return false;

            providedIndex++;
            requiredIndex++;
        }

        return true;
    }

    private static bool GroupingOrderingSatisfies(
        IReadOnlyList<PhysicalOrdering> provided,
        IReadOnlyList<PhysicalColumnReference> equalityColumns,
        IReadOnlyList<BoundExpression> groupBy)
    {
        if (groupBy.Count == 0)
            return true;

        int providedIndex = 0;
        int groupIndex = 0;
        while (groupIndex < groupBy.Count)
        {
            var expression = groupBy[groupIndex];
            if (expression.Column == null || !IsBinaryOrderColumn(expression))
                return false;

            var groupColumn = ToPhysicalColumn(expression.Column);
            if (ContainsPhysicalColumn(equalityColumns, groupColumn))
            {
                groupIndex++;
                continue;
            }

            while (providedIndex < provided.Count &&
                   ContainsPhysicalColumn(equalityColumns, provided[providedIndex].Column))
            {
                providedIndex++;
            }

            if (providedIndex >= provided.Count)
                return false;

            if (!SamePhysicalColumn(provided[providedIndex].Column, groupColumn))
                return false;

            providedIndex++;
            groupIndex++;
        }

        return true;
    }

    private static void AddStreamingAggregateProperties(
        PhysicalPlanNode aggregate,
        PhysicalPlanNode child,
        IReadOnlyList<BoundExpression> groupBy)
    {
        int providedIndex = 0;
        foreach (var expression in groupBy)
        {
            if (expression.Column == null || !IsBinaryOrderColumn(expression))
                return;

            var groupColumn = ToPhysicalColumn(expression.Column);
            if (ContainsPhysicalColumn(child.Properties.EqualityColumns, groupColumn))
            {
                AddEqualityColumn(aggregate, groupColumn);
                continue;
            }

            while (providedIndex < child.Properties.ProvidedOrdering.Count &&
                   ContainsPhysicalColumn(child.Properties.EqualityColumns, child.Properties.ProvidedOrdering[providedIndex].Column))
            {
                providedIndex++;
            }

            if (providedIndex >= child.Properties.ProvidedOrdering.Count)
                return;

            var childOrdering = child.Properties.ProvidedOrdering[providedIndex];
            if (!SamePhysicalColumn(childOrdering.Column, groupColumn))
                return;

            aggregate.Properties.ProvidedOrdering.Add(new PhysicalOrdering
            {
                Column = groupColumn,
                Descending = childOrdering.Descending
            });
            providedIndex++;
        }
    }

    private static bool ContainsPhysicalColumn(
        IReadOnlyList<PhysicalColumnReference> columns,
        PhysicalColumnReference column)
    {
        foreach (var existing in columns)
            if (SamePhysicalColumn(existing, column))
                return true;
        return false;
    }

    private static void EmitPhysicalRows(
        PhysicalPlanNode node,
        int parent,
        List<ExplainPlanRow> rows,
        ref int nextId)
    {
        int id = ++nextId;
        rows.Add(new ExplainPlanRow(id, parent, FormatExplainDetail(node)));
        foreach (var child in node.Children)
            EmitPhysicalRows(child, id, rows, ref nextId);
    }

    private static string FormatExplainDetail(PhysicalPlanNode node)
    {
        var detail = FormatAccessPathDetail(node);
        if (node.EstimatedRows >= 0 && node.EstimatedCost >= 0)
            detail += $" (rows={node.EstimatedRows}, cost={node.EstimatedCost:0.##})";
        return detail;
    }

    private static string FormatAccessPathDetail(PhysicalPlanNode node)
    {
        if (node.AccessPath == null || node.Table == null)
            return node.Detail;

        return node.Kind switch
        {
            PhysicalPlanKind.RowidSeek =>
                $"SEARCH {node.Table.Name} USING INTEGER PRIMARY KEY ({DescribeTerms(node.AccessPath)})",
            PhysicalPlanKind.RowidRangeScan =>
                $"SEARCH {node.Table.Name} USING INTEGER PRIMARY KEY RANGE ({DescribeTerms(node.AccessPath)})",
            PhysicalPlanKind.IndexSeek =>
                $"SEARCH {node.Table.Name} USING INDEX {node.AccessPath.IndexName} ({DescribeTerms(node.AccessPath)})",
            PhysicalPlanKind.IndexScan =>
                $"SCAN {node.Table.Name} USING INDEX {node.AccessPath.IndexName}",
            PhysicalPlanKind.IndexRangeScan =>
                $"SEARCH {node.Table.Name} USING INDEX {node.AccessPath.IndexName} ({DescribeTerms(node.AccessPath)})",
            PhysicalPlanKind.IndexMultiPointScan =>
                $"SEARCH {node.Table.Name} USING INDEX {node.AccessPath.IndexName} ({DescribeTerms(node.AccessPath)})",
            PhysicalPlanKind.IndexLikePrefixRangeScan =>
                $"SEARCH {node.Table.Name} USING INDEX {node.AccessPath.IndexName} ({DescribeTerms(node.AccessPath)})",
            _ => node.Detail,
        };
    }

    private static string DescribeTerms(QueryPlan plan)
    {
        if (plan.IndexPrefixTerms is { Count: > 0 })
        {
            var terms = new List<string>();
            foreach (var term in plan.IndexPrefixTerms)
                terms.Add($"{term.ColName}{term.Op}?");
            if (plan.LowerBound != null)
                terms.Add($"{plan.LowerBound.Value.ColName}{plan.LowerOp}?");
            if (plan.UpperBound != null)
                terms.Add($"{plan.UpperBound.Value.ColName}{plan.UpperOp}?");
            return string.Join(" AND ", terms);
        }

        if (plan.EqualityTerm != null)
            return $"{plan.EqualityTerm.Value.ColName}=?";
        if (plan.LowerBound != null && plan.UpperBound != null)
            return $"{plan.LowerBound.Value.ColName}{plan.LowerOp}? AND {plan.UpperBound.Value.ColName}{plan.UpperOp}?";
        if (plan.LowerBound != null)
            return $"{plan.LowerBound.Value.ColName}{plan.LowerOp}?";
        if (plan.UpperBound != null)
            return $"{plan.UpperBound.Value.ColName}{plan.UpperOp}?";
        return "key";
    }

    private static int CompareIndexCandidates(IndexAccessCandidate left, IndexAccessCandidate right)
    {
        int estimatedRows = left.EstimatedRows.CompareTo(right.EstimatedRows);
        if (estimatedRows != 0)
            return estimatedRows;

        int leftPrefix = left.Plan.IndexPrefixTerms?.Count ?? 0;
        int rightPrefix = right.Plan.IndexPrefixTerms?.Count ?? 0;
        int prefixCompare = rightPrefix.CompareTo(leftPrefix);
        if (prefixCompare != 0)
            return prefixCompare;

        int leftHasRange = left.Plan.Type == QueryPlan.PlanType.IndexRange ? 1 : 0;
        int rightHasRange = right.Plan.Type == QueryPlan.PlanType.IndexRange ? 1 : 0;
        int rangeCompare = rightHasRange.CompareTo(leftHasRange);
        if (rangeCompare != 0)
            return rangeCompare;

        int leftColumns = left.Index.ColumnIndexes.Count;
        int rightColumns = right.Index.ColumnIndexes.Count;
        int widthCompare = leftColumns.CompareTo(rightColumns);
        if (widthCompare != 0)
            return widthCompare;

        return string.Compare(left.Index.Name, right.Index.Name, StringComparison.OrdinalIgnoreCase);
    }

    private static int CompareGroupingIndexes(IndexInfo left, IndexInfo right)
    {
        int widthCompare = left.ColumnIndexes.Count.CompareTo(right.ColumnIndexes.Count);
        if (widthCompare != 0)
            return widthCompare;

        return string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IndexOrderingMatchesGroupBy(
        IndexInfo index,
        TableInfo table,
        IReadOnlyList<BoundExpression> groupBy)
    {
        if (groupBy.Count == 0 || index.ColumnIndexes.Count < groupBy.Count)
            return false;

        for (int i = 0; i < groupBy.Count; i++)
        {
            var expression = groupBy[i];
            if (expression.Column == null || !IsBinaryOrderColumn(expression))
                return false;

            if (!string.Equals(expression.Column.Table.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
                return false;

            if (index.ColumnIndexes[i] != expression.Column.ColumnIndex)
                return false;
        }

        return true;
    }

    private static bool IndexOrderingSatisfies(
        IndexInfo index,
        TableInfo table,
        IReadOnlyList<BoundOrderBy> orderBy)
    {
        if (orderBy.Count == 0 || index.ColumnIndexes.Count < orderBy.Count)
            return false;

        for (int i = 0; i < orderBy.Count; i++)
        {
            var expression = orderBy[i].Expression;
            if (expression.Column == null || !IsBinaryOrderColumn(expression) || orderBy[i].Descending ||
                (i < index.Descending.Count && index.Descending[i]))
                return false;

            if (!string.Equals(expression.Column.Table.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
                return false;

            if (index.ColumnIndexes[i] != expression.Column.ColumnIndex)
                return false;
        }

        return true;
    }

    private static long EstimateIndexCandidateRows(IndexInfo index, QueryPlan plan)
    {
        int prefixColumns = plan.IndexPrefixTerms?.Count ?? 0;
        long baseRows;
        if (index.Statistics != null)
            baseRows = index.Statistics.AverageRowsPerPrefix(Math.Max(1, prefixColumns));
        else
            baseRows = Math.Max(1, 10_000 / (prefixColumns == 0 ? 10 : 100 * prefixColumns));

        if (plan.Type == QueryPlan.PlanType.IndexRange)
            baseRows = Math.Max(1, baseRows / 4);

        return baseRows;
    }

    private static bool TryBuildIndexPrefixPlan(
        BoundExpression predicate,
        BoundTable table,
        IndexInfo index,
        bool caseSensitiveLike,
        out QueryPlan plan)
    {
        plan = new QueryPlan();
        var prefixTerms = new List<WhereTerm>();

        int i = 0;
        for (; i < index.ColumnIndexes.Count; i++)
        {
            int columnIndex = index.ColumnIndexes[i];
            if (columnIndex < 0 || columnIndex >= table.Table.Columns.Count)
                return false;

            var terms = new List<IndexPredicateTerm>();
            CollectIndexPredicateTerms(predicate, table, columnIndex, terms, index.UsesCollatedOrder);
            var equality = FirstTerm(terms, "=");
            if (equality == null)
                break;

            prefixTerms.Add(equality.Value.WhereTerm);
        }

        if (i < index.ColumnIndexes.Count)
        {
            int rangeColumn = index.ColumnIndexes[i];
            if (rangeColumn < 0 || rangeColumn >= table.Table.Columns.Count)
                return false;

            var rangeTerms = new List<IndexPredicateTerm>();
            CollectIndexPredicateTerms(predicate, table, rangeColumn, rangeTerms, index.UsesCollatedOrder);
            var lower = FirstLowerTerm(rangeTerms);
            var upper = FirstUpperTerm(rangeTerms);
            if (lower != null || upper != null)
            {
                plan = new QueryPlan
                {
                    Type = QueryPlan.PlanType.IndexRange,
                    IndexName = index.Name,
                    IndexPrefixTerms = prefixTerms.Count == 0 ? null : prefixTerms,
                    LowerBound = lower?.WhereTerm,
                    LowerOp = lower?.Op,
                    UpperBound = upper?.WhereTerm,
                    UpperOp = upper?.Op,
                };
                foreach (var term in prefixTerms)
                    plan.UsedTerms.Add(term);
                if (lower != null && QueryPlanningHelpers.IsNonNullLiteral(lower.Value.WhereTerm.ValueExpr))
                    plan.UsedTerms.Add(lower.Value.WhereTerm);
                if (upper != null && lower != null && QueryPlanningHelpers.IsNonNullLiteral(upper.Value.WhereTerm.ValueExpr))
                    plan.UsedTerms.Add(upper.Value.WhereTerm);
                PopulateRemainingTerms(plan, predicate.Source);
                return true;
            }
        }

        if (i < index.ColumnIndexes.Count)
        {
            int nullColumn = index.ColumnIndexes[i];
            if (nullColumn < 0 || nullColumn >= table.Table.Columns.Count)
                return false;

            var nullTerms = new List<IndexPredicateTerm>();
            CollectIndexPredicateTerms(predicate, table, nullColumn, nullTerms, index.UsesCollatedOrder);
            if (prefixTerms.Count == 0)
            {
                var likePrefixTerm = FirstTerm(nullTerms, "LIKE_PREFIX");
                if (likePrefixTerm != null &&
                    index.KeyCollation(i) == null &&
                    QueryPlanningHelpers.HasTextAffinity(table.Table.Columns[nullColumn]) &&
                    TryBuildLikePrefixPlan(likePrefixTerm.Value.WhereTerm, index, caseSensitiveLike, out plan))
                {
                    PopulateRemainingTerms(plan, predicate.Source);
                    return true;
                }

                var inTerm = FirstTerm(nullTerms, "IN");
                if (inTerm != null && TryExtractInValues(
                        inTerm.Value.WhereTerm.ValueExpr, out var inValues, index.KeyCollation(i), index.UsesCollatedOrder))
                {
                    plan = new QueryPlan
                    {
                        Type = QueryPlan.PlanType.IndexMultiPoint,
                        IndexName = index.Name,
                        EqualityTerm = inTerm.Value.WhereTerm,
                        InValues = inValues,
                    };
                    plan.UsedTerms.Add(inTerm.Value.WhereTerm);
                    PopulateRemainingTerms(plan, predicate.Source);
                    return true;
                }
            }

            var nullTerm = FirstTerm(nullTerms, "IS NULL");
            if (nullTerm != null)
            {
                plan = new QueryPlan
                {
                    Type = QueryPlan.PlanType.IndexIsNull,
                    IndexName = index.Name,
                    IndexPrefixTerms = prefixTerms.Count == 0 ? null : prefixTerms,
                    EqualityTerm = nullTerm.Value.WhereTerm,
                };
                foreach (var term in prefixTerms)
                    plan.UsedTerms.Add(term);
                plan.UsedTerms.Add(nullTerm.Value.WhereTerm);
                PopulateRemainingTerms(plan, predicate.Source);
                return true;
            }
        }

        if (prefixTerms.Count == 0)
            return false;

        plan = new QueryPlan
        {
            Type = QueryPlan.PlanType.IndexEquality,
            IndexName = index.Name,
            IndexPrefixTerms = prefixTerms,
        };
        foreach (var term in prefixTerms)
            plan.UsedTerms.Add(term);
        PopulateRemainingTerms(plan, predicate.Source);
        return true;
    }

    private static void PopulateRemainingTerms(QueryPlan plan, Expr? predicate)
    {
        plan.RemainingTerms.Clear();
        plan.RemainingTerms.AddRange(QueryPlanningHelpers.CollectWhereTerms(predicate));
        foreach (var term in plan.UsedTerms)
            RemoveMatchingTerm(plan.RemainingTerms, term);
    }

    private static void RemoveMatchingTerm(List<WhereTerm> terms, WhereTerm usedTerm)
    {
        for (int i = 0; i < terms.Count; i++)
        {
            if (WhereTermsMatch(terms[i], usedTerm))
            {
                terms.RemoveAt(i);
                return;
            }
        }
    }

    private static bool WhereTermsMatch(WhereTerm left, WhereTerm right)
    {
        if (!string.Equals(left.Op, right.Op, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.Equals(left.ColName, right.ColName, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(left.TableAlias) &&
            !string.IsNullOrEmpty(right.TableAlias) &&
            !string.Equals(left.TableAlias, right.TableAlias, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.Equals(left.ExprSql ?? "", right.ExprSql ?? "", StringComparison.OrdinalIgnoreCase))
            return false;

        return string.Equals(
            StatementSerializer.ExprToSql(left.ValueExpr),
            StatementSerializer.ExprToSql(right.ValueExpr),
            StringComparison.OrdinalIgnoreCase);
    }

    private static void CollectRowidPredicateTerms(
        BoundExpression expression,
        BoundTable table,
        int pkIndex,
        List<RowidPredicateTerm> terms)
    {
        if (expression.Kind == BoundExpressionKind.Binary &&
            string.Equals(expression.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expression.Args.Count == 2)
        {
            CollectRowidPredicateTerms(expression.Args[0], table, pkIndex, terms);
            CollectRowidPredicateTerms(expression.Args[1], table, pkIndex, terms);
            return;
        }

        if (TryGetRowidPredicateTerm(expression, table, pkIndex, out var term))
            terms.Add(term);
    }

    private static bool TryGetRowidPredicateTerm(
        BoundExpression expression,
        BoundTable table,
        int pkIndex,
        out RowidPredicateTerm term)
    {
        term = default;
        if (expression.Kind != BoundExpressionKind.Binary ||
            expression.Args.Count != 2 ||
            expression.Name is not ("=" or "<" or "<=" or ">" or ">="))
        {
            return false;
        }

        var left = expression.Args[0];
        var right = expression.Args[1];
        if (IsColumn(left, table, pkIndex) && IsComparableLiteral(right))
        {
            term = MakeRowidPredicateTerm(table, left.Column!, expression.Name!, right.Source, reversed: false);
            return true;
        }

        if (IsColumn(right, table, pkIndex) && IsComparableLiteral(left))
        {
            term = MakeRowidPredicateTerm(table, right.Column!, FlipComparison(expression.Name!), left.Source, reversed: true);
            return true;
        }

        return false;
    }

    private static RowidPredicateTerm MakeRowidPredicateTerm(
        BoundTable table,
        BoundColumn column,
        string op,
        Expr value,
        bool reversed)
    {
        var whereTerm = new WhereTerm
        {
            ColName = column.ColumnName,
            TableAlias = table.BindingName,
            Op = op,
            ValueExpr = value,
            Reversed = reversed,
        };
        return new RowidPredicateTerm(op, whereTerm);
    }

    private static void CollectIndexPredicateTerms(
        BoundExpression expression,
        BoundTable table,
        int columnIndex,
        List<IndexPredicateTerm> terms,
        bool exactKeys)
    {
        if (expression.Kind == BoundExpressionKind.Binary &&
            string.Equals(expression.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expression.Args.Count == 2)
        {
            CollectIndexPredicateTerms(expression.Args[0], table, columnIndex, terms, exactKeys);
            CollectIndexPredicateTerms(expression.Args[1], table, columnIndex, terms, exactKeys);
            return;
        }

        if (expression.SourceKind == ExprKind.Between &&
            !expression.Source.Negated &&
            expression.Args.Count == 3 &&
            IsColumn(expression.Args[0], table, columnIndex) &&
            IsComparableLiteral(expression.Args[1], exactKeys) &&
            IsComparableLiteral(expression.Args[2], exactKeys))
        {
            terms.Add(MakeIndexPredicateTerm(table, expression.Args[0].Column!, ">=", expression.Args[1].Source, reversed: false));
            terms.Add(MakeIndexPredicateTerm(table, expression.Args[0].Column!, "<=", expression.Args[2].Source, reversed: false));
            return;
        }

        if (TryGetIndexPredicateTerm(expression, table, columnIndex, exactKeys, out var term))
            terms.Add(term);
    }

    private static bool TryGetIndexPredicateTerm(
        BoundExpression expression,
        BoundTable table,
        int columnIndex,
        bool exactKeys,
        out IndexPredicateTerm term)
    {
        term = default;
        if (expression.SourceKind == ExprKind.IsNull &&
            expression.Args.Count == 1 &&
            IsColumn(expression.Args[0], table, columnIndex))
        {
            term = MakeIndexPredicateTerm(table, expression.Args[0].Column!, "IS NULL", new Expr { Kind = ExprKind.Lit_Null }, reversed: false);
            return true;
        }

        if (expression.SourceKind == ExprKind.In_List &&
            !expression.Source.Negated &&
            expression.Args.Count > 1 &&
            IsColumn(expression.Args[0], table, columnIndex))
        {
            for (int i = 1; i < expression.Args.Count; i++)
                if (!IsLiteralLike(expression.Args[i]))
                    return false;

            term = MakeIndexPredicateTerm(table, expression.Args[0].Column!, "IN", expression.Source, reversed: false);
            return true;
        }

        if (expression.SourceKind == ExprKind.Like &&
            !expression.Source.Negated &&
            expression.Args.Count == 2 &&
            IsColumn(expression.Args[0], table, columnIndex) &&
            expression.Args[1].Source.Kind == ExprKind.Lit_String &&
            ClauseOptimizer.DetectLikePrefix(expression.Args[1].Source.StrVal) is { } prefix)
        {
            var whereTerm = new WhereTerm
            {
                ColName = expression.Args[0].Column!.ColumnName,
                TableAlias = table.BindingName,
                Op = "LIKE_PREFIX",
                ValueExpr = new Expr { Kind = ExprKind.Lit_String, StrVal = prefix.prefix },
            };
            term = new IndexPredicateTerm("LIKE_PREFIX", whereTerm);
            return true;
        }

        if (expression.Kind != BoundExpressionKind.Binary ||
            expression.Args.Count != 2 ||
            expression.Name is not ("=" or "<" or "<=" or ">" or ">="))
        {
            return false;
        }

        var left = expression.Args[0];
        var right = expression.Args[1];
        if (IsColumn(left, table, columnIndex) && IsComparableLiteral(right, exactKeys))
        {
            term = MakeIndexPredicateTerm(table, left.Column!, expression.Name!, right.Source, reversed: false);
            return true;
        }

        if (IsColumn(right, table, columnIndex) && IsComparableLiteral(left, exactKeys))
        {
            term = MakeIndexPredicateTerm(table, right.Column!, FlipComparison(expression.Name!), left.Source, reversed: true);
            return true;
        }

        return false;
    }

    private static IndexPredicateTerm? FirstTerm(List<IndexPredicateTerm> terms, string op)
    {
        foreach (var term in terms)
            if (term.Op == op)
                return term;
        return null;
    }

    private static IndexPredicateTerm? FirstLowerTerm(List<IndexPredicateTerm> terms)
    {
        foreach (var term in terms)
            if (term.Op == ">=")
                return term;
        foreach (var term in terms)
            if (term.Op == ">")
                return term;
        return null;
    }

    private static IndexPredicateTerm? FirstUpperTerm(List<IndexPredicateTerm> terms)
    {
        foreach (var term in terms)
            if (term.Op == "<")
                return term;
        foreach (var term in terms)
            if (term.Op == "<=")
                return term;
        return null;
    }

    private static bool TryExtractInValues(Expr inExpr, out List<Expr> values, string? keyCollation, bool exactKeys)
    {
        values = new List<Expr>();
        if (inExpr.Kind != ExprKind.In_List || inExpr.Args == null || inExpr.Args.Count <= 1)
            return false;

        var listedValues = new List<Expr>(inExpr.Args.Count - 1);
        for (int i = 1; i < inExpr.Args.Count; i++)
            listedValues.Add(inExpr.Args[i]);

        if (!QueryPlanningHelpers.TryBuildDistinctInValues(listedValues, out values, keyCollation, exactKeys))
            return false;

        if (keyCollation == null && AreSortableInValues(values))
            values.Sort(PhysicalSelectCompiler.LiteralExprComparer.Instance);
        return true;
    }

    private static bool AreSortableInValues(List<Expr>? values)
    {
        if (values == null)
            return false;

        foreach (var value in values)
        {
            if (value.Kind is not (ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String))
                return false;
        }

        return true;
    }

    private static bool IsAscendingIndex(IndexInfo index)
    {
        foreach (bool descending in index.Descending)
        {
            if (descending)
                return false;
        }

        return true;
    }

    private static bool TryBuildLikePrefixPlan(WhereTerm likePrefixTerm, IndexInfo index, bool caseSensitiveLike, out QueryPlan plan)
    {
        plan = new QueryPlan();
        string prefix = likePrefixTerm.ValueExpr.StrVal ?? "";
        if (string.IsNullOrEmpty(prefix))
            return false;

        if (caseSensitiveLike)
        {
            string? nextPrefix = IncrementString(prefix);
            plan = new QueryPlan
            {
                Type = QueryPlan.PlanType.IndexRange,
                IndexName = index.Name,
                LowerBound = new WhereTerm
                {
                    ColName = likePrefixTerm.ColName,
                    TableAlias = likePrefixTerm.TableAlias,
                    Op = ">=",
                    ValueExpr = new Expr { Kind = ExprKind.Lit_String, StrVal = prefix },
                },
                LowerOp = ">=",
            };
            if (nextPrefix != null)
            {
                plan.UpperBound = new WhereTerm
                {
                    ColName = likePrefixTerm.ColName,
                    TableAlias = likePrefixTerm.TableAlias,
                    Op = "<",
                    ValueExpr = new Expr { Kind = ExprKind.Lit_String, StrVal = nextPrefix },
                };
                plan.UpperOp = "<";
            }
            plan.UsedTerms.Add(likePrefixTerm);
            return true;
        }

        if (!TryBuildAsciiCaseLikePrefixes(prefix, out var prefixes))
            return false;

        plan = new QueryPlan
        {
            Type = QueryPlan.PlanType.IndexLikePrefixRange,
            IndexName = index.Name,
            EqualityTerm = likePrefixTerm,
            LikePrefixes = prefixes,
        };
        plan.UsedTerms.Add(likePrefixTerm);
        return true;
    }

    private static string? IncrementString(string s)
    {
        if (s.Length == 0)
            return null;

        var chars = s.ToCharArray();
        for (int i = chars.Length - 1; i >= 0; i--)
        {
            if (chars[i] < char.MaxValue)
            {
                chars[i]++;
                return new string(chars, 0, i + 1);
            }
        }

        return null;
    }

    private static bool TryBuildAsciiCaseLikePrefixes(string prefix, out List<string> prefixes)
    {
        prefixes = new List<string>(1);
        if (prefix.Length == 0)
            return false;

        int alphaCount = 0;
        for (int i = 0; i < prefix.Length; i++)
        {
            char c = prefix[i];
            if (c > 0x7f)
                return false;
            if (IsAsciiLetter(c))
                alphaCount++;
        }

        const int MaxCaseVariants = 64;
        if (alphaCount >= 31 || (1 << alphaCount) > MaxCaseVariants)
            return false;

        int variantCount = 1 << alphaCount;
        var chars = prefix.ToCharArray();
        for (int mask = 0; mask < variantCount; mask++)
        {
            int bit = 0;
            for (int i = 0; i < chars.Length; i++)
            {
                char c = prefix[i];
                if (!IsAsciiLetter(c))
                {
                    chars[i] = c;
                    continue;
                }

                bool upper = ((mask >> bit) & 1) != 0;
                chars[i] = upper ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c);
                bit++;
            }

            prefixes.Add(new string(chars));
        }

        return prefixes.Count > 0;
    }

    private static bool IsAsciiLetter(char c)
        => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    private static IndexPredicateTerm MakeIndexPredicateTerm(
        BoundTable table,
        BoundColumn column,
        string op,
        Expr value,
        bool reversed)
    {
        var whereTerm = new WhereTerm
        {
            ColName = column.ColumnName,
            TableAlias = table.BindingName,
            Op = op,
            ValueExpr = value,
            Reversed = reversed,
        };
        return new IndexPredicateTerm(op, whereTerm);
    }

    private static bool IsColumn(BoundExpression expression, BoundTable table, int columnIndex)
        => expression.Column != null &&
           expression.Source.Collation == null &&
           expression.Column.Table.SourceIndex == table.SourceIndex &&
           expression.Column.ColumnIndex == columnIndex &&
           string.Equals(expression.Column.Table.BindingName, table.BindingName, StringComparison.OrdinalIgnoreCase);

    private static bool IsLiteralLike(BoundExpression expression)
        => expression.Kind == BoundExpressionKind.Literal;

    private static bool IsComparableLiteral(BoundExpression expression, bool exactKeys = false)
        => expression.Kind == BoundExpressionKind.Literal &&
           expression.SourceKind != ExprKind.Lit_Null &&
           expression.Source.Collation == null &&
           (exactKeys || !QueryPlanningHelpers.IsInexactIndexKey(expression.Source));

    private static bool IsBinaryOrderColumn(BoundExpression expression)
        => expression.Source.Collation == null;

    private static string FlipComparison(string op)
        => op switch
        {
            "<" => ">",
            "<=" => ">=",
            ">" => "<",
            ">=" => "<=",
            _ => op,
        };

    private static bool ContainsEqualityBetween(
        BoundExpression expression,
        LogicalPlanNode left,
        LogicalPlanNode right)
    {
        if (expression.Kind == BoundExpressionKind.Binary &&
            string.Equals(expression.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expression.Args.Count == 2)
        {
            return ContainsEqualityBetween(expression.Args[0], left, right) ||
                   ContainsEqualityBetween(expression.Args[1], left, right);
        }

        if (expression.Kind != BoundExpressionKind.Binary ||
            !string.Equals(expression.Name, "=", StringComparison.OrdinalIgnoreCase) ||
            expression.Args.Count != 2)
        {
            return false;
        }

        var leftArg = expression.Args[0];
        var rightArg = expression.Args[1];
        return (ReferencesOnly(leftArg, left) && ReferencesOnly(rightArg, right)) ||
               (ReferencesOnly(leftArg, right) && ReferencesOnly(rightArg, left));
    }

    private static bool ReferencesOnly(BoundExpression expression, LogicalPlanNode node)
    {
        var columns = new List<BoundColumn>();
        CollectColumns(expression, columns);
        if (columns.Count == 0)
            return false;

        foreach (var column in columns)
        {
            if (!ContainsColumn(node.OutputColumns, column))
                return false;
        }

        return true;
    }

    private static void CollectColumns(BoundExpression expression, List<BoundColumn> columns)
    {
        if (expression.Column != null && !ContainsColumn(columns, expression.Column))
            columns.Add(expression.Column);

        foreach (var arg in expression.Args)
            CollectColumns(arg, columns);
    }

    private static bool ContainsColumn(IEnumerable<BoundColumn> columns, BoundColumn column)
    {
        foreach (var existing in columns)
        {
            if (existing.Table.SourceIndex == column.Table.SourceIndex &&
                existing.ColumnIndex == column.ColumnIndex &&
                string.Equals(existing.Table.BindingName, column.Table.BindingName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInnerLikeJoin(JoinType joinType)
        => joinType == JoinType.None ||
           joinType == JoinType.Inner ||
           joinType == JoinType.Cross;

    private static string JoinName(JoinType joinType)
    {
        if ((joinType & JoinType.Left) != 0)
            return "LEFT JOIN";
        if ((joinType & JoinType.Right) != 0)
            return "RIGHT JOIN";
        if ((joinType & JoinType.Full) != 0)
            return "FULL JOIN";
        if ((joinType & JoinType.Cross) != 0)
            return "CROSS JOIN";
        return "INNER JOIN";
    }

    private static string PhysicalJoinName(PhysicalPlanKind kind)
        => kind switch
        {
            PhysicalPlanKind.HashJoin => "HASH",
            PhysicalPlanKind.IndexedJoin => "INDEXED",
            PhysicalPlanKind.RowidLookupJoin => "ROWID LOOKUP",
            _ => "NESTED LOOP",
        };

    private static string AggregateStrategyName(PhysicalAggregateStrategy strategy)
        => strategy switch
        {
            PhysicalAggregateStrategy.Scalar => "SCALAR",
            PhysicalAggregateStrategy.Streaming => "STREAMING",
            PhysicalAggregateStrategy.Hash => "HASH",
            _ => "UNKNOWN",
        };

    private static string ExpressionName(BoundExpression? expression)
        => string.IsNullOrWhiteSpace(expression?.Name) ? "predicate" : expression!.Name!;

    private static string DescribeOrderBy(LogicalPlanNode node)
    {
        if (node.OrderBy.Count == 0)
            return "key";

        var parts = new List<string>();
        foreach (var item in node.OrderBy)
            parts.Add($"{ExpressionName(item.Expression)}{(item.Descending ? " DESC" : "")}");
        return string.Join(", ", parts);
    }

    private static string DescribeGroupBy(LogicalPlanNode node)
    {
        if (node.GroupBy.Count == 0)
            return "global";

        var parts = new List<string>();
        foreach (var expression in node.GroupBy)
            parts.Add(ExpressionName(expression));
        return string.Join(", ", parts);
    }

    private readonly record struct RowidPredicateTerm(string Op, WhereTerm WhereTerm);
    private readonly record struct IndexPredicateTerm(string Op, WhereTerm WhereTerm);
    private readonly record struct IndexAccessCandidate(
        IndexInfo Index,
        QueryPlan Plan,
        PhysicalPlanKind Kind,
        long EstimatedRows);
}

internal sealed class LogicalPhysicalPlanningResult
{
    public LogicalOptimizationResult Optimization { get; }
    public PhysicalPlanNode PhysicalPlan { get; }

    public LogicalPhysicalPlanningResult(LogicalOptimizationResult optimization, PhysicalPlanNode physicalPlan)
    {
        Optimization = optimization;
        PhysicalPlan = physicalPlan;
    }
}

internal static class LogicalPhysicalPlanValidator
{
    public static void Validate(PhysicalPlanNode root)
    {
        if (root == null)
            throw new SatsaviException("logical physical plan invariant failure: root is null");

        ValidateNode(root, isRoot: true);
    }

    private static void ValidateNode(PhysicalPlanNode node, bool isRoot)
    {
        int expectedChildren = node.Kind switch
        {
            PhysicalPlanKind.TableScan => 0,
            PhysicalPlanKind.IndexScan => 0,
            PhysicalPlanKind.IndexSeek => 0,
            PhysicalPlanKind.IndexRangeScan => 0,
            PhysicalPlanKind.IndexMultiPointScan => 0,
            PhysicalPlanKind.IndexLikePrefixRangeScan => 0,
            PhysicalPlanKind.RowidSeek => 0,
            PhysicalPlanKind.RowidRangeScan => 0,
            PhysicalPlanKind.Filter => 1,
            PhysicalPlanKind.Project => 1,
            PhysicalPlanKind.Sort => 1,
            PhysicalPlanKind.Limit => 1,
            PhysicalPlanKind.Aggregate => 1,
            PhysicalPlanKind.Distinct => 1,
            PhysicalPlanKind.NestedLoopJoin or PhysicalPlanKind.HashJoin => 2,
            _ => -1,
        };

        if (expectedChildren >= 0 && node.Children.Count != expectedChildren)
            throw new SatsaviException(
                $"logical physical plan invariant failure: {node.Kind} has {node.Children.Count} child(ren), expected {expectedChildren}");

        if (isRoot && node.Kind != PhysicalPlanKind.Project)
            throw new SatsaviException("logical physical plan invariant failure: root must be project");

        if (node.Kind == PhysicalPlanKind.TableScan && node.Table == null)
            throw new SatsaviException("logical physical plan invariant failure: table scan has no table");

        if (node.Kind == PhysicalPlanKind.Filter && node.Predicate == null)
            throw new SatsaviException("logical physical plan invariant failure: filter has no predicate");

        if (node.Kind == PhysicalPlanKind.Aggregate &&
            node.AggregateStrategy == PhysicalAggregateStrategy.None)
        {
            throw new SatsaviException("logical physical plan invariant failure: aggregate has no strategy");
        }

        if (node.Kind != PhysicalPlanKind.Aggregate &&
            node.AggregateStrategy != PhysicalAggregateStrategy.None)
        {
            throw new SatsaviException(
                $"logical physical plan invariant failure: non-aggregate node {node.Kind} has aggregate strategy {node.AggregateStrategy}");
        }

        foreach (var child in node.Children)
            ValidateNode(child, isRoot: false);
    }
}
