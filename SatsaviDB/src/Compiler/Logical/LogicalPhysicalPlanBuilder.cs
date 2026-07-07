using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

public static class LogicalPhysicalPlanBuilder
{
    public static PhysicalPlanNode Build(BoundSelect select, DatabaseSchema? schema = null)
        => Build(new LogicalOptimizer().Optimize(select), schema);

    public static PhysicalPlanNode Build(LogicalPlan plan, DatabaseSchema? schema = null)
    {
        LogicalPlanValidator.Validate(plan);
        var physical = BuildNode(plan.Root, schema);
        LogicalPhysicalPlanValidator.Validate(physical);
        if (schema != null)
            PlanCostEstimator.Estimate(physical, schema);
        return physical;
    }

    private static PhysicalPlanNode BuildNode(LogicalPlanNode node, DatabaseSchema? schema)
    {
        return node.Kind switch
        {
            LogicalPlanKind.Scan => BuildScan(node),
            LogicalPlanKind.Filter => BuildFilter(node, schema),
            LogicalPlanKind.Project => BuildProject(node, schema),
            LogicalPlanKind.Join => BuildJoin(node, schema),
            _ => throw new SatsaviException($"logical physical planning failure: unsupported node kind {node.Kind}"),
        };
    }

    private static PhysicalPlanNode BuildScan(LogicalPlanNode node)
    {
        if (node.Table == null)
            throw new SatsaviException("logical physical planning failure: scan has no table");

        return new PhysicalPlanNode(
            PhysicalPlanKind.TableScan,
            $"SCAN {node.Table.TableName} AS {node.Table.BindingName}")
        {
            Table = node.Table.Table,
        };
    }

    private static PhysicalPlanNode BuildFilter(LogicalPlanNode node, DatabaseSchema? schema)
    {
        var child = node.Children[0].Kind == LogicalPlanKind.Scan &&
            TryBuildRowidAccessPath(node.Children[0], node.Predicate, out var rowidAccess)
                ? rowidAccess
                : node.Children[0].Kind == LogicalPlanKind.Scan &&
                  schema != null &&
                  TryBuildIndexAccessPath(node.Children[0], node.Predicate, schema, out var indexAccess)
                    ? indexAccess
                    : BuildNode(node.Children[0], schema);
        return new PhysicalPlanNode(
            PhysicalPlanKind.Filter,
            $"FILTER {ExpressionName(node.Predicate)}")
        {
            Predicate = node.Predicate?.Source,
        }.Add(child);
    }

    private static PhysicalPlanNode BuildProject(LogicalPlanNode node, DatabaseSchema? schema)
    {
        var child = BuildNode(node.Children[0], schema);
        return new PhysicalPlanNode(
            PhysicalPlanKind.Project,
            $"PROJECT {node.Projections.Count} column(s)")
            .Add(child);
    }

    private static PhysicalPlanNode BuildJoin(LogicalPlanNode node, DatabaseSchema? schema)
    {
        var left = BuildNode(node.Children[0], schema);
        var right = BuildNode(node.Children[1], schema);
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
                physical = new PhysicalPlanNode(
                    PhysicalPlanKind.RowidSeek,
                    $"ROWID SEEK {table.Name}")
                {
                    Table = table,
                    AccessPath = plan,
                };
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

        physical = new PhysicalPlanNode(
            PhysicalPlanKind.RowidRangeScan,
            $"ROWID RANGE SCAN {table.Name}")
        {
            Table = table,
            AccessPath = rangePlan,
        };
        return true;
    }

    private static bool TryBuildIndexAccessPath(
        LogicalPlanNode scan,
        BoundExpression? predicate,
        DatabaseSchema schema,
        out PhysicalPlanNode physical)
    {
        physical = null!;
        if (scan.Table == null || predicate == null)
            return false;

        var table = scan.Table.Table;
        foreach (var index in schema.IndexesForTable(table.Name))
        {
            if (index.ColumnIndexes.Count == 0)
                continue;

            int leadingColumn = index.ColumnIndexes[0];
            if (leadingColumn < 0 || leadingColumn >= table.Columns.Count)
                continue;

            var terms = new List<IndexPredicateTerm>();
            CollectIndexPredicateTerms(predicate, scan.Table, leadingColumn, terms);
            if (terms.Count == 0)
                continue;

            foreach (var term in terms)
            {
                if (term.Op != "=")
                    continue;

                var plan = new QueryPlan
                {
                    Type = QueryPlan.PlanType.IndexEquality,
                    IndexName = index.Name,
                    IndexPrefixTerms = new List<WhereTerm> { term.WhereTerm },
                };
                plan.UsedTerms.Add(term.WhereTerm);
                physical = new PhysicalPlanNode(
                    PhysicalPlanKind.IndexSeek,
                    $"INDEX SEEK {table.Name} USING {index.Name}")
                {
                    Table = table,
                    AccessPath = plan,
                };
                return true;
            }

            IndexPredicateTerm? lower = null;
            IndexPredicateTerm? upper = null;
            foreach (var term in terms)
            {
                if (term.Op == ">" || term.Op == ">=")
                    lower = term;
                else if (term.Op == "<" || term.Op == "<=")
                    upper = term;
            }

            if (lower == null && upper == null)
                continue;

            var rangePlan = new QueryPlan
            {
                Type = QueryPlan.PlanType.IndexRange,
                IndexName = index.Name,
                LowerBound = lower?.WhereTerm,
                LowerOp = lower?.Op,
                UpperBound = upper?.WhereTerm,
                UpperOp = upper?.Op,
            };
            if (lower != null)
                rangePlan.UsedTerms.Add(lower.Value.WhereTerm);
            if (upper != null)
                rangePlan.UsedTerms.Add(upper.Value.WhereTerm);

            physical = new PhysicalPlanNode(
                PhysicalPlanKind.IndexRangeScan,
                $"INDEX RANGE SCAN {table.Name} USING {index.Name}")
            {
                Table = table,
                AccessPath = rangePlan,
            };
            return true;
        }

        return false;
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
        if (IsColumn(left, table, pkIndex) && IsLiteralLike(right))
        {
            term = MakeRowidPredicateTerm(table, left.Column!, expression.Name!, right.Source, reversed: false);
            return true;
        }

        if (IsColumn(right, table, pkIndex) && IsLiteralLike(left))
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
        List<IndexPredicateTerm> terms)
    {
        if (expression.Kind == BoundExpressionKind.Binary &&
            string.Equals(expression.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expression.Args.Count == 2)
        {
            CollectIndexPredicateTerms(expression.Args[0], table, columnIndex, terms);
            CollectIndexPredicateTerms(expression.Args[1], table, columnIndex, terms);
            return;
        }

        if (TryGetIndexPredicateTerm(expression, table, columnIndex, out var term))
            terms.Add(term);
    }

    private static bool TryGetIndexPredicateTerm(
        BoundExpression expression,
        BoundTable table,
        int columnIndex,
        out IndexPredicateTerm term)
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
        if (IsColumn(left, table, columnIndex) && IsLiteralLike(right))
        {
            term = MakeIndexPredicateTerm(table, left.Column!, expression.Name!, right.Source, reversed: false);
            return true;
        }

        if (IsColumn(right, table, columnIndex) && IsLiteralLike(left))
        {
            term = MakeIndexPredicateTerm(table, right.Column!, FlipComparison(expression.Name!), left.Source, reversed: true);
            return true;
        }

        return false;
    }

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
           expression.Column.Table.SourceIndex == table.SourceIndex &&
           expression.Column.ColumnIndex == columnIndex &&
           string.Equals(expression.Column.Table.BindingName, table.BindingName, StringComparison.OrdinalIgnoreCase);

    private static bool IsLiteralLike(BoundExpression expression)
        => expression.Kind == BoundExpressionKind.Literal;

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

    private static string ExpressionName(BoundExpression? expression)
        => string.IsNullOrWhiteSpace(expression?.Name) ? "predicate" : expression!.Name!;

    private readonly record struct RowidPredicateTerm(string Op, WhereTerm WhereTerm);
    private readonly record struct IndexPredicateTerm(string Op, WhereTerm WhereTerm);
}

public static class LogicalPhysicalPlanValidator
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
            PhysicalPlanKind.Filter => 1,
            PhysicalPlanKind.Project => 1,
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

        foreach (var child in node.Children)
            ValidateNode(child, isRoot: false);
    }
}
