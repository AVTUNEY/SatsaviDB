using System.Text;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CatalogWriteProtectionTests
{
    private static readonly string[] Script =
    [
        "CREATE TABLE t(a)",
        "CREATE TEMP TABLE tt(a)",
        "UPDATE {0}_master SET sql = sql",
        "UPDATE main.{0}_master SET name = name WHERE 0",
        "DELETE FROM {0}_master WHERE 0",
        "INSERT INTO {0}_master VALUES('table', 'x', 'x', 0, '')",
        "INSERT OR REPLACE INTO {0}_master VALUES('table', 'x', 'x', 0, '')",
        "UPDATE {0}_temp_master SET name = name WHERE 0",
        "DELETE FROM temp.{0}_master WHERE 0",
        "CREATE INDEX i ON {0}_master(name)",
        "CREATE TABLE log(x)",
        "CREATE TRIGGER tr AFTER INSERT ON log BEGIN DELETE FROM {0}_master; END",
        "INSERT INTO log VALUES(1)",
        "SELECT type, name, tbl_name, sql FROM {0}_master ORDER BY name",
        "SELECT name FROM temp.{0}_master ORDER BY name",
        "PRAGMA writable_schema = ON",
        "UPDATE {0}_master SET sql = sql WHERE name = 't'",
        "SELECT changes()",
        "PRAGMA writable_schema = OFF",
        "UPDATE {0}_master SET sql = sql WHERE name = 't'",
        "SELECT count(*) FROM t",
    ];

    [Fact]
    public void CatalogTables_MayNotBeModifiedUnlessWritableSchemaIsOn()
    {
        using var harness = new SqliteDifferentialHarness();
        var expected = new StringBuilder();
        var actual = new StringBuilder();
        foreach (string template in Script)
        {
            string sqliteResult = SqliteScriptDifferential.RunSqlite(harness.Sqlite, string.Format(template, "sqlite"));
            expected.AppendLine(template + " => " + sqliteResult.Replace("sqlite_", "satsavi_"));
            actual.AppendLine(template + " => " + SqliteScriptDifferential.RunSatsavi(harness.Satsavi, string.Format(template, "satsavi")));
        }

        Assert.Equal(expected.ToString(), actual.ToString());
    }

    [Fact]
    public void PreparedCatalogWrite_IsRejectedAfterWritableSchemaIsTurnedOff()
    {
        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE t(a)");
        DbHelper.Exec(connection, "PRAGMA writable_schema = ON");
        DbHelper.Exec(connection, "UPDATE satsavi_master SET sql = sql WHERE name = 't'");
        DbHelper.Exec(connection, "PRAGMA writable_schema = OFF");

        var error = Assert.Throws<SatsaviException>(() =>
            DbHelper.Exec(connection, "UPDATE satsavi_master SET sql = sql WHERE name = 't'"));
        Assert.Equal("table satsavi_master may not be modified", error.Message);
    }
}
