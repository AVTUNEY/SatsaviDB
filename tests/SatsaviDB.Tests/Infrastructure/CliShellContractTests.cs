using System.Diagnostics;
using System.Text;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CliShellContractTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), $"SatsaviDB_Cli_{Guid.NewGuid():N}");

    public CliShellContractTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_directory);

    [Fact]
    public void CmdOption_RunsDotCommandBeforeSql()
    {
        CliResult result = RunCli(null, "--no-header", ":memory:", "-cmd", ".mode csv", "-e", "SELECT 1, 'a';");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1,a", result.StandardOutput.Trim());
    }

    [Fact]
    public void CommandLineSql_StopsAtFirstErrorAndExitsNonZero()
    {
        CliResult result = RunCli(null, "--list", "--no-header", ":memory:",
            "-e", "SELECT * FROM missing_table;", "-e", "SELECT 42;");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Error", result.StandardError);
        Assert.DoesNotContain("42", result.StandardOutput);
    }

    [Fact]
    public void SuccessfulSql_ExitsZero()
    {
        CliResult result = RunCli(null, "--list", "--no-header", ":memory:", "-e", "SELECT 42;");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("42", result.StandardOutput.Trim());
        Assert.Equal("", result.StandardError);
    }

    [Fact]
    public void StandardInputErrors_ContinueWithoutBailAndExitNonZero()
    {
        CliResult result = RunCli("SELECT * FROM missing_table;\nSELECT 42;\n",
            "--list", "--no-header", ":memory:");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Error", result.StandardError);
        Assert.Equal("42", result.StandardOutput.Trim());
    }

    [Fact]
    public void StandardInputErrors_StopWithBail()
    {
        CliResult result = RunCli("SELECT * FROM missing_table;\nSELECT 42;\n",
            "--bail", "--list", "--no-header", ":memory:");

        Assert.Equal(1, result.ExitCode);
        Assert.DoesNotContain("42", result.StandardOutput);
    }

    [Fact]
    public void UnknownDotCommand_IsAnError()
    {
        CliResult result = RunCli(null, ":memory:", "-e", ".no_such_command");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(".no_such_command", result.StandardError);
    }

    [Fact]
    public void SchemaDotCommands_QuoteUserInput()
    {
        string database = Path.Combine(_directory, "quoting.satsavi");
        CliResult setup = RunCli(null, "--batch", database,
            "-e", "CREATE TABLE \"it's\"(a); CREATE INDEX \"it's_a\" ON \"it's\"(a);");
        Assert.Equal(0, setup.ExitCode);

        CliResult tables = RunCli(null, "--list", "--no-header", database, "-e", ".tables \"it's\"");
        CliResult schema = RunCli(null, "--list", "--no-header", database, "-e", ".schema \"it's\"");
        CliResult indexes = RunCli(null, "--list", "--no-header", database, "-e", ".indexes \"it's\"");
        CliResult injected = RunCli(null, "--list", "--no-header", database, "-e", ".tables \"x' OR '1'='1\"");

        Assert.Equal(0, tables.ExitCode);
        Assert.Equal("it's", tables.StandardOutput.Trim());
        Assert.Equal(0, schema.ExitCode);
        Assert.Contains("CREATE TABLE \"it's\"(a)", schema.StandardOutput);
        Assert.Equal(0, indexes.ExitCode);
        Assert.Equal("it's_a", indexes.StandardOutput.Trim());
        Assert.Equal(0, injected.ExitCode);
        Assert.Equal("", injected.StandardOutput.Trim());
    }

    [Fact]
    public void Import_QuotesTableIdentifier()
    {
        string csv = Path.Combine(_directory, "input.csv");
        File.WriteAllText(csv, "h1,h2\n1,it's\n");

        CliResult result = RunCli(null, "--list", "--no-header", ":memory:",
            "-e", $".import \"{csv}\" 'my \"t'",
            "-e", "SELECT h1, h2 FROM \"my \"\"t\";");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("1|it's", result.StandardOutput);
    }

    [Fact]
    public void Dump_EmitsTablesThenIndexesThenViewsAndReplays()
    {
        string source = Path.Combine(_directory, "source.satsavi");
        string copy = Path.Combine(_directory, "copy.satsavi");
        CliResult setup = RunCli(null, "--batch", source, "-e",
            "CREATE TABLE t(a, b REAL); CREATE VIEW v AS SELECT a FROM t; " +
            "CREATE INDEX t_a ON t(a); CREATE TABLE u(x); " +
            "INSERT INTO t VALUES (1, 2.0), ('it''s', NULL), (x'00ff', 1.5); INSERT INTO u VALUES (7);");
        Assert.Equal(0, setup.ExitCode);

        CliResult dump = RunCli(null, "--batch", source, "-e", ".dump");
        Assert.Equal(0, dump.ExitCode);
        string script = dump.StandardOutput;
        int tableT = script.IndexOf("CREATE TABLE t(", StringComparison.Ordinal);
        int tableU = script.IndexOf("CREATE TABLE u(", StringComparison.Ordinal);
        int index = script.IndexOf("CREATE INDEX t_a", StringComparison.Ordinal);
        int view = script.IndexOf("CREATE VIEW v", StringComparison.Ordinal);
        Assert.True(tableT >= 0 && tableU >= 0 && index >= 0 && view >= 0, script);
        Assert.True(tableT < index && tableU < index, script);
        Assert.True(index < view, script);
        Assert.DoesNotContain(";;", script);

        CliResult replay = RunCli(script, "--batch", copy);
        Assert.True(replay.ExitCode == 0, replay.StandardError);
        CliResult rows = RunCli(null, "--list", "--no-header", copy,
            "-e", "SELECT quote(a), typeof(b), quote(b) FROM t ORDER BY rowid;",
            "-e", "SELECT x FROM u;",
            "-e", "SELECT type, name FROM satsavi_master WHERE type IN ('index', 'view') ORDER BY name;");
        Assert.True(rows.ExitCode == 0, rows.StandardError);
        Assert.Equal(
            "1|real|2.0\n'it''s'|null|NULL\nX'00FF'|real|1.5\n7\nindex|t_a\nview|v",
            rows.StandardOutput.Replace("\r\n", "\n").Trim());
    }

    [Fact]
    public void Dump_OfVirtualTablesReplaysWithoutTheirContentTables()
    {
        string source = Path.Combine(_directory, "virtual-source.satsavi");
        string copy = Path.Combine(_directory, "virtual-copy.satsavi");
        CliResult setup = RunCli(null, "--batch", source, "-e",
            "CREATE VIRTUAL TABLE boxes USING rtree(id, x0, x1); INSERT INTO boxes VALUES (1, -2, 3.5), (7, 4, 5); " +
            "CREATE VIRTUAL TABLE docs USING fts5(body); INSERT INTO docs VALUES ('hello world'); " +
            "CREATE TABLE docs_rowid(a); INSERT INTO docs_rowid VALUES (5);");
        Assert.True(setup.ExitCode == 0, setup.StandardError);

        CliResult dump = RunCli(null, "--batch", source, "-e", ".dump");
        Assert.Equal(0, dump.ExitCode);
        CliResult replay = RunCli(dump.StandardOutput, "--batch", copy);
        Assert.True(replay.ExitCode == 0, replay.StandardError);
        CliResult rows = RunCli(null, "--list", "--no-header", copy,
            "-e", "SELECT id, x0, x1 FROM boxes WHERE x0 >= -10 ORDER BY id;",
            "-e", "SELECT body FROM docs WHERE docs MATCH 'world';",
            "-e", "SELECT a FROM docs_rowid;");
        Assert.True(rows.ExitCode == 0, rows.StandardError);
        Assert.Equal("1|-2|3.5\n7|4|5\nhello world\n5", rows.StandardOutput.Replace("\r\n", "\n").Trim());
    }

    [Fact]
    public void MultiLineTriggerFromStandardInput_IsNotSplitInsideBody()
    {
        string script = string.Join('\n',
            "CREATE TABLE t(a);",
            "CREATE TABLE log(m);",
            "CREATE TRIGGER tr AFTER INSERT ON t",
            "BEGIN",
            "  INSERT INTO log VALUES (1);",
            "  INSERT INTO log VALUES (2);",
            "END;",
            "INSERT INTO t VALUES (5);",
            "SELECT count(*) FROM log;",
            "");

        CliResult result = RunCli(script, "--list", "--no-header", ":memory:");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("2", result.StandardOutput.Trim());
    }

    private static CliResult RunCli(string? standardInput, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.Environment["NO_COLOR"] = "1";
        startInfo.ArgumentList.Add(CliPath());
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using Process? process = Process.Start(startInfo);
        Assert.NotNull(process);
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        if (standardInput != null)
            process.StandardInput.Write(standardInput);
        process.StandardInput.Close();

        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"satsavi {string.Join(' ', arguments)} did not exit within 30 seconds.");
        }
        process.WaitForExit();
        return new CliResult(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    private static string CliPath()
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
        string path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "SatsaviDB.Console", "bin", configuration, "net10.0", "satsavi.dll"));
        Assert.True(File.Exists(path), $"satsavi CLI not found: {path}");
        return path;
    }

    private sealed record CliResult(int ExitCode, string StandardOutput, string StandardError);
}
