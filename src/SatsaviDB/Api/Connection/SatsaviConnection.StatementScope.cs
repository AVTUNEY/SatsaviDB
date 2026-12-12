namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    private static readonly string[] StatementSavepointNames = CreateStatementSavepointNames(32);
    private int _statementSavepointDepth;

    internal string PushStatementSavepoint()
    {
        int depth = _statementSavepointDepth++;
        return depth < StatementSavepointNames.Length
            ? StatementSavepointNames[depth]
            : "\u0001stmt" + depth.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal void PopStatementSavepoint()
    {
        if (_statementSavepointDepth > 0)
            _statementSavepointDepth--;
    }

    internal bool ResolveDeferredForeignKeyViolations()
    {
        if (DeferredFkViolations == 0)
            return true;
        string sql = SatsaviDB.Compiler.DmlCompiler.ForeignKeyViolationQuery(Schema);
        bool violated = false;
        if (sql.Length > 0)
        {
            using var check = Prepare(sql);
            check.Vdbe.NoAutoCommit = true;
            violated = check.Step() == SatsaviDB.Execution.StepResult.Row;
        }
        if (!violated)
            DeferredFkViolations = 0;
        return !violated;
    }

    private static string[] CreateStatementSavepointNames(int count)
    {
        var names = new string[count];
        for (int i = 0; i < count; i++)
            names[i] = "\u0001stmt" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return names;
    }
}
