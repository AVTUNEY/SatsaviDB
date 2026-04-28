using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using SatsaviDB;

namespace SatsaviDB.Cli;

/// <summary>
/// Production-ready interactive shell for SatsaviDB.
///
/// Usage:
///   satsavi                           -- open in-memory DB, interactive
///   satsavi FILE                      -- open FILE, interactive
///   satsavi FILE "SQL"                -- open FILE, run SQL, exit
///   satsavi --batch -e "SQL" FILE     -- batch mode
/// </summary>
public sealed class Shell : IDisposable
{
    // ── State ─────────────────────────────────────────────────────────────────

    private SatsaviConnection? _conn;
    private string            _dbPath    = ":memory:";
    private OutputMode        _mode      = OutputMode.Box;
    private bool              _headers   = true;
    private string            _separator = "|";
    private string            _nullValue = "NULL";
    private int[]             _colWidths = Array.Empty<int>();
    private bool              _timer     = false;
    private bool              _echo      = false;
    private bool              _bail      = false;
    private TextWriter        _out       = Console.Out;
    private TextWriter?       _fileOut;          // set by .output / .once
    private bool              _onceOut   = false; // if true, close after next result
    private bool              _color     = true;
    private bool              _interactive = false;

    // ANSI helpers — disabled when stdout is redirected or NO_COLOR is set
    private string Dim(string s)    => _color ? $"\x1b[2m{s}\x1b[0m"   : s;
    private string Bold(string s)   => _color ? $"\x1b[1m{s}\x1b[0m"   : s;
    private string Green(string s)  => _color ? $"\x1b[32m{s}\x1b[0m"  : s;
    private string Yellow(string s) => _color ? $"\x1b[33m{s}\x1b[0m"  : s;
    private string Red(string s)    => _color ? $"\x1b[31m{s}\x1b[0m"  : s;
    private string Cyan(string s)   => _color ? $"\x1b[36m{s}\x1b[0m"  : s;

    // ── Entry point ───────────────────────────────────────────────────────────

    public static int Run(string[] args)
    {
        using var shell = new Shell();
        return shell.Execute(args);
    }

    private int Execute(string[] args)
    {
        // Detect color support
        _color = !Console.IsOutputRedirected
               && Environment.GetEnvironmentVariable("NO_COLOR") == null
               && Environment.GetEnvironmentVariable("TERM") != "dumb";

        // Parse command-line
        var initCmds = new List<string>();
        var execSqls = new List<string>();
        var files    = new List<string>();
        bool batch   = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-e":
                case "--exec":
                    if (++i < args.Length) execSqls.Add(args[i]);
                    break;
                case "--init":
                    if (++i < args.Length) initCmds.Add(args[i]);
                    break;
                case "-cmd":
                    if (++i < args.Length) initCmds.Add(args[i]);
                    break;
                case "--batch":
                case "-b":
                    batch = true;
                    break;
                case "--bail":
                    _bail = true;
                    break;
                case "--echo":
                    _echo = true;
                    break;
                case "--timer":
                    _timer = true;
                    break;
                case "--no-header":
                    _headers = false;
                    break;
                case "--header":
                    _headers = true;
                    break;
                case "--box":     _mode = OutputMode.Box;    break;
                case "--table":   _mode = OutputMode.Table;  break;
                case "--csv":     _mode = OutputMode.Csv;    break;
                case "--json":    _mode = OutputMode.Json;   break;
                case "--list":    _mode = OutputMode.List;   break;
                case "--column":  _mode = OutputMode.Column; break;
                case "--line":    _mode = OutputMode.Line;   break;
                case "--separator":
                    if (++i < args.Length) _separator = args[i];
                    break;
                case "--nullvalue":
                case "--null":
                    if (++i < args.Length) _nullValue = args[i];
                    break;
                case "--version":
                    Console.WriteLine("satsavi 1.0.0 (SatsaviDB pure-C# engine)");
                    return 0;
                case "--help":
                case "-h":
                    PrintHelp();
                    return 0;
                default:
                    if (!args[i].StartsWith('-'))
                        files.Add(args[i]);
                    break;
            }
        }

        // First positional = database file
        if (files.Count > 0)
        {
            _dbPath = files[0];
            // Remaining positionals = inline SQL
            for (int i = 1; i < files.Count; i++)
                execSqls.Add(files[i]);
        }

        // Open database
        try { OpenDatabase(_dbPath); }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Red($"Error: {ex.Message}"));
            return 1;
        }

        // Run --init files
        foreach (var path in initCmds)
            if (!RunFile(path)) return 1;

        // Run -e / positional SQL statements
        foreach (var sql in execSqls)
            if (!RunStatement(sql)) return 1;

        // If we got explicit SQL or batch mode, don't enter interactive loop
        if (execSqls.Count > 0 || batch || Console.IsInputRedirected)
        {
            if (Console.IsInputRedirected)
            {
                _interactive = false;
                return RunStream(Console.In) ? 0 : 1;
            }
            return 0;
        }

        // Interactive REPL
        _interactive = true;
        return Repl();
    }

    // ── Database open/close ───────────────────────────────────────────────────

    private void OpenDatabase(string path)
    {
        _conn?.Dispose();
        _conn   = new SatsaviConnection(path == ":memory:" ? path : path);
        _dbPath = path;
        _conn.Open();
    }

    // ── Interactive REPL ──────────────────────────────────────────────────────

    private int Repl()
    {
        var dbLabel = _dbPath == ":memory:" ? "(memory)" : Path.GetFileName(_dbPath);
        Console.WriteLine(Bold($"satsavi 1.0.0") + Dim($"  •  {dbLabel}  •  .help for help  •  .quit to exit"));
        Console.WriteLine();

        var sb      = new StringBuilder();
        bool inSql  = false;

        while (true)
        {
            string prompt = inSql ? Dim("   ...> ") : Cyan("satsavi> ");
            Console.Write(prompt);

            string? line;
            try { line = Console.ReadLine(); }
            catch (Exception) { line = null; }

            if (line == null) { Console.WriteLine(); break; }

            string trimmed = line.Trim();

            // Blank line while in continuation → execute whatever is buffered
            if (trimmed == "")
            {
                if (inSql && sb.Length > 0)
                {
                    inSql = false;
                    RunStatement(sb.ToString().Trim());
                    sb.Clear();
                }
                continue;
            }

            // Dot commands are always single-line
            if (!inSql && trimmed.StartsWith('.'))
            {
                if (!HandleDotCommand(trimmed)) return 0;
                continue;
            }

            sb.AppendLine(line);

            // Execute when buffer ends with ';' (semicolon is optional — blank line also works)
            string accumulated = sb.ToString().Trim();
            if (accumulated.EndsWith(';'))
            {
                inSql = false;
                RunStatement(accumulated);
                sb.Clear();
            }
            else
            {
                inSql = true;
            }
        }
        return 0;
    }

    private static bool IsCompleteStatement(string sql)
    {
        // A statement is complete if the last non-whitespace char is ';'
        // or it's a dot-command. Simple but sufficient for REPL.
        var s = sql.TrimEnd();
        return s.EndsWith(';');
    }

    // ── Statement execution ───────────────────────────────────────────────────

    private bool RunStatement(string sql)
    {
        if (_conn == null) return false;
        sql = sql.Trim();
        if (sql == "") return true;

        if (_echo) _out.WriteLine(Dim(sql));

        var sw = _timer ? Stopwatch.StartNew() : null;
        try
        {
            // Split on ';' to handle multi-statement input
            foreach (var stmt in SplitStatements(sql))
            {
                var s = stmt.Trim();
                if (s == "") continue;
                ExecuteOne(s);
            }
            return true;
        }
        catch (Exception ex)
        {
            _out.WriteLine(Red($"Error: {ex.Message}"));
            return !_bail;
        }
        finally
        {
            if (sw != null)
            {
                sw.Stop();
                _out.WriteLine(Dim($"Time: {sw.Elapsed.TotalMilliseconds:F3} ms"));
            }
        }
    }

    private void ExecuteOne(string sql)
    {
        if (_conn == null) return;

        using var cmd = _conn.CreateCommand(sql);
        var wr = CurrentWriter();

        using var rdr = cmd.ExecuteReader();
        if (rdr.FieldCount > 0)
        {
            Renderer.Render(rdr, _mode, _separator, _nullValue, _headers, _colWidths, wr);
        }
        else
        {
            long changes = _conn.Changes;
            if (_interactive && changes > 0)
                _out.WriteLine(Green($"OK  ({changes} row{(changes == 1 ? "" : "s")} affected)"));
        }

        MaybeCloseOnce();
    }

    // ── .once / .output writer management ────────────────────────────────────

    private TextWriter CurrentWriter()
    {
        if (_fileOut != null) return _fileOut;
        return _out;
    }

    private void MaybeCloseOnce()
    {
        if (_onceOut && _fileOut != null)
        {
            _fileOut.Flush();
            _fileOut.Dispose();
            _fileOut  = null;
            _onceOut  = false;
        }
    }

    // ── File execution ────────────────────────────────────────────────────────

    private bool RunFile(string path)
    {
        try
        {
            using var sr = new StreamReader(path, Encoding.UTF8);
            return RunStream(sr);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Red($"Error reading '{path}': {ex.Message}"));
            return false;
        }
    }

    private bool RunStream(TextReader reader)
    {
        var sb = new StringBuilder();
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string t = line.Trim();
            if (t.StartsWith("--")) continue;           // SQL comment
            if (t.StartsWith('.'))
            {
                if (sb.Length > 0)
                {
                    if (!RunStatement(sb.ToString())) return false;
                    sb.Clear();
                }
                if (!HandleDotCommand(t)) return false;
                continue;
            }
            sb.AppendLine(line);
            if (t.EndsWith(';'))
            {
                if (!RunStatement(sb.ToString())) return false;
                sb.Clear();
            }
        }
        if (sb.Length > 0 && sb.ToString().Trim() != "")
            if (!RunStatement(sb.ToString())) return false;
        return true;
    }

    // ── Dot commands ──────────────────────────────────────────────────────────

    /// <returns>false = exit shell</returns>
    private bool HandleDotCommand(string line)
    {
        var parts = SplitArgs(line);
        if (parts.Length == 0) return true;
        string cmd = parts[0].ToLowerInvariant();

        switch (cmd)
        {
            case ".quit":
            case ".exit":
            case ".q":
                return false;

            case ".open":
                if (parts.Length < 2) { _out.WriteLine("Usage: .open FILE"); break; }
                try { OpenDatabase(parts[1]); _out.WriteLine(Green($"Opened {parts[1]}")); }
                catch (Exception ex) { _out.WriteLine(Red($"Error: {ex.Message}")); }
                break;

            case ".databases":
                _out.WriteLine($"main: {_dbPath}");
                break;

            case ".tables":
            {
                var filter = parts.Length > 1 ? parts[1] : "%";
                RunStatement($"SELECT name FROM satsavi_master WHERE type='table' AND name LIKE '{filter}' ORDER BY name;");
                break;
            }

            case ".schema":
            {
                if (parts.Length > 1)
                    RunStatement($"SELECT sql FROM satsavi_master WHERE name='{parts[1]}' AND sql IS NOT NULL;");
                else
                    RunStatement("SELECT sql FROM satsavi_master WHERE sql IS NOT NULL ORDER BY type DESC, name;");
                break;
            }

            case ".indexes":
            {
                if (parts.Length > 1)
                    RunStatement($"SELECT name FROM satsavi_master WHERE type='index' AND tbl_name='{parts[1]}' ORDER BY name;");
                else
                    RunStatement("SELECT name FROM satsavi_master WHERE type='index' ORDER BY name;");
                break;
            }

            case ".mode":
                if (parts.Length < 2) { _out.WriteLine($"Current mode: {_mode}"); break; }
                _mode = parts[1].ToLowerInvariant() switch
                {
                    "box"    => OutputMode.Box,
                    "table"  => OutputMode.Table,
                    "ascii"  => OutputMode.Table,
                    "column" => OutputMode.Column,
                    "csv"    => OutputMode.Csv,
                    "json"   => OutputMode.Json,
                    "list"   => OutputMode.List,
                    "line"   => OutputMode.Line,
                    _        => _mode
                };
                break;

            case ".headers":
            case ".header":
                if (parts.Length >= 2)
                    _headers = parts[1].ToLowerInvariant() is "on" or "1" or "true";
                else
                    _headers = !_headers;
                _out.WriteLine($"Headers: {(_headers ? "on" : "off")}");
                break;

            case ".separator":
                if (parts.Length < 2) { _out.WriteLine($"Separator: {_separator}"); break; }
                _separator = parts[1];
                break;

            case ".nullvalue":
            case ".null":
                if (parts.Length < 2) { _out.WriteLine($"Null value: {_nullValue}"); break; }
                _nullValue = parts[1];
                break;

            case ".width":
                _colWidths = parts.Skip(1)
                    .Select(p => int.TryParse(p, out int v) ? v : 0)
                    .ToArray();
                break;

            case ".timer":
                _timer = parts.Length >= 2
                    ? parts[1].ToLowerInvariant() is "on" or "1" or "true"
                    : !_timer;
                _out.WriteLine($"Timer: {(_timer ? "on" : "off")}");
                break;

            case ".echo":
                _echo = parts.Length >= 2
                    ? parts[1].ToLowerInvariant() is "on" or "1" or "true"
                    : !_echo;
                break;

            case ".bail":
                _bail = parts.Length >= 2
                    ? parts[1].ToLowerInvariant() is "on" or "1" or "true"
                    : !_bail;
                break;

            case ".output":
                MaybeCloseFileOut();
                if (parts.Length < 2 || parts[1] == "stdout")
                {
                    _out = Console.Out;
                }
                else
                {
                    try
                    {
                        _fileOut = new StreamWriter(parts[1], append: false, Encoding.UTF8);
                        _onceOut = false;
                    }
                    catch (Exception ex) { _out.WriteLine(Red($"Error: {ex.Message}")); }
                }
                break;

            case ".once":
                MaybeCloseFileOut();
                if (parts.Length < 2) { _out.WriteLine("Usage: .once FILE"); break; }
                try
                {
                    _fileOut = new StreamWriter(parts[1], append: false, Encoding.UTF8);
                    _onceOut = true;
                }
                catch (Exception ex) { _out.WriteLine(Red($"Error: {ex.Message}")); }
                break;

            case ".read":
                if (parts.Length < 2) { _out.WriteLine("Usage: .read FILE"); break; }
                RunFile(parts[1]);
                break;

            case ".import":
                if (parts.Length < 3) { _out.WriteLine("Usage: .import FILE TABLE"); break; }
                ImportCsv(parts[1], parts[2]);
                break;

            case ".dump":
                DumpDatabase(parts.Length > 1 ? parts[1] : null);
                break;

            case ".print":
                _out.WriteLine(string.Join(" ", parts.Skip(1)));
                break;

            case ".show":
                _out.WriteLine($"     mode: {_mode}");
                _out.WriteLine($"  headers: {(_headers ? "on" : "off")}");
                _out.WriteLine($"separator: {_separator}");
                _out.WriteLine($"nullvalue: {_nullValue}");
                _out.WriteLine($"    timer: {(_timer ? "on" : "off")}");
                _out.WriteLine($"     echo: {(_echo ? "on" : "off")}");
                _out.WriteLine($"     bail: {(_bail ? "on" : "off")}");
                _out.WriteLine($"       db: {_dbPath}");
                break;

            case ".version":
                _out.WriteLine("satsavi 1.0.0 — SatsaviDB pure-C# engine");
                break;

            case ".help":
            case ".h":
                PrintDotHelp();
                break;

            default:
                _out.WriteLine(Yellow($"Unknown command: {cmd}  (try .help)"));
                break;
        }
        return true;
    }

    // ── .dump ─────────────────────────────────────────────────────────────────

    private void DumpDatabase(string? tableName)
    {
        if (_conn == null) return;
        var wr = CurrentWriter();
        wr.WriteLine("BEGIN TRANSACTION;");

        string tableFilter = tableName != null
            ? $"AND name = '{tableName.Replace("'", "''")}'"
            : "";

        // DDL
        using (var cmd = _conn.CreateCommand(
            $"SELECT sql FROM satsavi_master WHERE sql IS NOT NULL AND type IN ('table','index','view','trigger') {tableFilter} ORDER BY type DESC, name;"))
        using (var rdr = cmd.ExecuteReader())
        {
            while (rdr.Read())
            {
                wr.Write(rdr.GetString(0));
                wr.WriteLine(";");
            }
        }

        // Data
        string tableQuery = tableName != null
            ? $"SELECT name FROM satsavi_master WHERE type='table' AND name='{tableName.Replace("'", "''")}'"
            : "SELECT name FROM satsavi_master WHERE type='table' ORDER BY name";

        var tables = new List<string>();
        using (var cmd = _conn.CreateCommand(tableQuery))
        using (var rdr = cmd.ExecuteReader())
            while (rdr.Read()) tables.Add(rdr.GetString(0));

        foreach (var tbl in tables)
        {
            using var cmd  = _conn.CreateCommand($"SELECT * FROM \"{tbl}\";");
            using var rdr  = cmd.ExecuteReader();
            int       n    = rdr.FieldCount;
            string    tEsc = tbl.Replace("\"", "\"\"");
            while (rdr.Read())
            {
                var vals = new string[n];
                for (int i = 0; i < n; i++)
                {
                    if (rdr.IsDBNull(i)) { vals[i] = "NULL"; continue; }
                    var v = rdr.GetValue(i);
                    vals[i] = v switch
                    {
                        long   lv => lv.ToString(),
                        int    iv => iv.ToString(),
                        double dv => dv.ToString("G17", System.Globalization.CultureInfo.InvariantCulture),
                        byte[] bv => $"X'{Convert.ToHexString(bv)}'",
                        _         => $"'{(v?.ToString() ?? "").Replace("'", "''")}'"
                    };
                }
                wr.WriteLine($"INSERT INTO \"{tEsc}\" VALUES({string.Join(",", vals)});");
            }
        }

        wr.WriteLine("COMMIT;");
        MaybeCloseOnce();
    }

    // ── .import ───────────────────────────────────────────────────────────────

    private void ImportCsv(string path, string tableName)
    {
        if (_conn == null) return;
        try
        {
            using var sr  = new StreamReader(path, Encoding.UTF8);
            string? header = sr.ReadLine();
            if (header == null) { _out.WriteLine("Empty file."); return; }

            var cols = ParseCsvLine(header);
            int n    = cols.Count;

            // Create table if not exists
            var colDefs = string.Join(", ", cols.Select(c => $"\"{c.Replace("\"", "\"\"")}\" TEXT"));
            RunStatement($"CREATE TABLE IF NOT EXISTS \"{tableName}\" ({colDefs});");

            long count = 0;
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                var vals = ParseCsvLine(line);
                while (vals.Count < n) vals.Add("");
                var escaped = vals.Take(n).Select(v => $"'{v.Replace("'", "''")}'");
                RunStatement($"INSERT INTO \"{tableName}\" VALUES ({string.Join(",", escaped)});");
                count++;
            }
            _out.WriteLine(Green($"Imported {count} rows into {tableName}."));
        }
        catch (Exception ex)
        {
            _out.WriteLine(Red($"Import error: {ex.Message}"));
        }
    }

    // ── Utilities ─────────────────────────────────────────────────────────────

    private static IEnumerable<string> SplitStatements(string sql)
    {
        // Very lightweight splitter — splits on ';' that are not inside strings
        var  sb     = new StringBuilder();
        bool inStr  = false;
        char strCh  = '\0';
        bool inLine = false;   // -- comment

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];

            if (inLine)
            {
                if (c == '\n') inLine = false;
                sb.Append(c);
                continue;
            }

            if (!inStr && c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                inLine = true;
                sb.Append(c);
                continue;
            }

            if (!inStr && (c == '\'' || c == '"'))
            {
                inStr = true; strCh = c;
                sb.Append(c);
                continue;
            }

            if (inStr)
            {
                sb.Append(c);
                if (c == strCh)
                {
                    if (i + 1 < sql.Length && sql[i + 1] == strCh)
                    { sb.Append(sql[++i]); }   // escaped quote
                    else inStr = false;
                }
                continue;
            }

            if (c == ';')
            {
                sb.Append(c);
                var s = sb.ToString().Trim();
                sb.Clear();
                if (s != "") yield return s;
            }
            else sb.Append(c);
        }

        var last = sb.ToString().Trim();
        if (last != "") yield return last;
    }

    private static string[] SplitArgs(string line)
    {
        var parts  = new List<string>();
        var cur    = new StringBuilder();
        bool inQ   = false;
        char qch   = '\0';

        foreach (char c in line)
        {
            if (inQ)
            {
                if (c == qch) inQ = false;
                else cur.Append(c);
            }
            else if (c == '"' || c == '\'')
            {
                inQ = true; qch = c;
            }
            else if (c == ' ' || c == '\t')
            {
                if (cur.Length > 0) { parts.Add(cur.ToString()); cur.Clear(); }
            }
            else cur.Append(c);
        }
        if (cur.Length > 0) parts.Add(cur.ToString());
        return parts.ToArray();
    }

    private static List<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var cur    = new StringBuilder();
        bool inQ   = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQ)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                    else inQ = false;
                }
                else cur.Append(c);
            }
            else if (c == '"') inQ = true;
            else if (c == ',') { fields.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(c);
        }
        fields.Add(cur.ToString() ?? "");
        return fields;
    }

    private void MaybeCloseFileOut()
    {
        if (_fileOut != null) { _fileOut.Flush(); _fileOut.Dispose(); _fileOut = null; }
        _onceOut = false;
    }

    // ── Help text ─────────────────────────────────────────────────────────────

    private static void PrintHelp()
    {
        Console.WriteLine("""
satsavi — pure-C# embedded database engine

USAGE
  satsavi [OPTIONS] [FILE] [SQL...]

OPTIONS
  FILE                  Database file to open (default: :memory:)
  SQL                   SQL to execute, then exit
  -e, --exec SQL        Execute SQL statement
  --init FILE           Read and execute FILE before anything else
  -cmd DOT_CMD          Run a dot command at startup
  --batch, -b           Non-interactive (no prompt)
  --bail                Stop on first error
  --echo                Print each SQL before executing
  --timer               Show execution time
  --header / --no-header
  --box                 Unicode box output (default)
  --table               ASCII +--+ table output
  --csv                 CSV output
  --json                JSON array output
  --list                Pipe-separated list
  --column              Aligned columns
  --line                key=value per row
  --separator SEP       Separator for list mode
  --nullvalue VAL       String for NULL (default: NULL)
  --version             Print version
  --help                Print this help
""");
    }

    private void PrintDotHelp()
    {
        _out.WriteLine("""
Dot commands (start with '.', one per line):

  .open FILE            Open a database file
  .tables [LIKE]        List tables
  .schema [TABLE]       Show DDL
  .indexes [TABLE]      List indexes
  .dump [TABLE]         Dump database as SQL
  .import FILE TABLE    Import CSV into TABLE
  .read FILE            Execute SQL file
  .output [FILE]        Redirect output to FILE (stdout to reset)
  .once FILE            Redirect next result to FILE
  .mode MODE            box|table|column|csv|json|list|line
  .headers on|off       Toggle column headers
  .separator SEP        Set list/csv separator
  .nullvalue STR        String for NULL values
  .width N N …          Set column widths
  .timer on|off         Toggle execution timer
  .echo on|off          Echo SQL before execution
  .bail on|off          Stop on error
  .print TEXT           Print text
  .show                 Show current settings
  .databases            List open databases
  .version              Print version
  .help                 Show this help
  .quit / .exit         Exit
""");
    }

    // ── IDisposable ───────────────────────────────────────────────────────────

    public void Dispose()
    {
        MaybeCloseFileOut();
        _conn?.Dispose();
    }
}
