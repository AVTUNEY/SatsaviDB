using System;
using System.Linq;
using Xunit;
using SatsaviDB;
using SatsaviDB.Compiler;

namespace SatsaviDB.Tests;

public class PlanInvariantValidatorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public PlanInvariantValidatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); } catch { }
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); } catch { }
    }

    [Fact]
    public void Validate_RejectsInvalidJoinOrderIndexes()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users(id INT PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE orders(id INT PRIMARY KEY, user_id INT, total INT)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1,'alice'),(2,'bob')");
        DbHelper.Exec(_conn, "INSERT INTO orders VALUES (10,1,5),(11,2,7)");

        var select = (Select)new Parser(@"
            SELECT u.name, o.total
            FROM users u
            JOIN orders o ON o.user_id = u.id").ParseOne();

        var plan = SelectPlanBuilder.Build(select, _conn.Schema);
        var badJoinOrder = new JoinOrderPlan(new[] { 0, 0 }, plan.JoinOrder?.EstimatedCost ?? 1, reordered: true, reason: "test");
        var badPlan = new SelectPlan(plan.Logical, plan.Physical, plan.SingleTableAccessPath, plan.JoinStrategies, badJoinOrder);

        var ex = Assert.Throws<SatsaviException>(() => PlanInvariantValidator.Validate(select, badPlan, _conn.Schema));
        Assert.Contains("duplicate table index", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RejectsJoinStrategyWithoutPredicate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users(id INT PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE orders(id INT PRIMARY KEY, user_id INT, total INT)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1,'alice'),(2,'bob')");
        DbHelper.Exec(_conn, "INSERT INTO orders VALUES (10,1,5),(11,2,7)");

        var select = (Select)new Parser(@"
            SELECT u.name, o.total
            FROM users u
            JOIN orders o ON o.user_id = u.id").ParseOne();

        select.From[1].JoinOn = null;
        var basePlan = SelectPlanBuilder.Build(select, _conn.Schema);
        var badStrategies = basePlan.JoinStrategies.ToArray();
        badStrategies[1] = PhysicalPlanKind.HashJoin;

        var badPlan = new SelectPlan(
            basePlan.Logical,
            basePlan.Physical,
            basePlan.SingleTableAccessPath,
            badStrategies,
            basePlan.JoinOrder);

        var ex = Assert.Throws<SatsaviException>(() => PlanInvariantValidator.Validate(select, badPlan, _conn.Schema));
        Assert.Contains("requires a join condition", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RejectsMissingSingleTableAccessPathForWhereQuery()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users(id INT PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'alice'), (2, 'bob')");

        var select = (Select)new Parser("SELECT name FROM users WHERE id = 1").ParseOne();
        var basePlan = SelectPlanBuilder.Build(select, _conn.Schema);
        var badPlan = new SelectPlan(
            basePlan.Logical,
            basePlan.Physical,
            singleTableAccessPath: null,
            basePlan.JoinStrategies,
            basePlan.JoinOrder);

        var ex = Assert.Throws<SatsaviException>(() => PlanInvariantValidator.Validate(select, badPlan, _conn.Schema));
        Assert.Contains("single-table access path missing", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RejectsPhysicalJoinKindMismatch()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users(id INT PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE orders(id INT PRIMARY KEY, user_id INT, total INT)");
        DbHelper.Exec(_conn, "CREATE TABLE events(id INT PRIMARY KEY, user_id INT, kind TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1,'alice'),(2,'bob')");
        DbHelper.Exec(_conn, "INSERT INTO orders VALUES (10,1,5),(11,2,7)");
        DbHelper.Exec(_conn, "INSERT INTO events VALUES (100,1,'hot'),(101,2,'cold')");

        var select = (Select)new Parser(@"
            SELECT u.name, o.total, e.kind
            FROM users u
            JOIN orders o ON o.user_id = u.id
            JOIN events e ON e.user_id = u.id").ParseOne();

        var basePlan = SelectPlanBuilder.Build(select, _conn.Schema);
        var observedStrategies = basePlan.JoinStrategies.ToArray();
        var expected = new[]
        {
            observedStrategies[0],
            PhysicalPlanKind.IndexedJoin,
            PhysicalPlanKind.HashJoin
        };

        var wrongPhysical = new PhysicalPlanNode(PhysicalPlanKind.Project, "PROJECT")
            .Add(
                new PhysicalPlanNode(PhysicalPlanKind.HashJoin, "JOIN2")
                    .Add(
                        new PhysicalPlanNode(PhysicalPlanKind.NestedLoopJoin, "JOIN1")
                            .Add(new PhysicalPlanNode(PhysicalPlanKind.TableScan, "SCAN users"))
                            .Add(new PhysicalPlanNode(PhysicalPlanKind.TableScan, "SCAN orders"))
                    )
                    .Add(new PhysicalPlanNode(PhysicalPlanKind.TableScan, "SCAN events"))
            );

        var badPlan = new SelectPlan(
            basePlan.Logical,
            wrongPhysical,
            basePlan.SingleTableAccessPath,
            expected,
            basePlan.JoinOrder);

        var ex = Assert.Throws<SatsaviException>(() => PlanInvariantValidator.Validate(select, badPlan, _conn.Schema));
        Assert.Contains("does not match planned strategy", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
