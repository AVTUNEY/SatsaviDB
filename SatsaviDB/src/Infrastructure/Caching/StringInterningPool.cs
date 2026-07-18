using System;
using System.Collections.Generic;

namespace SatsaviDB.Infrastructure.Caching;

internal sealed class StringInterningPool
{
    private readonly Dictionary<string, string> _strings = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    private static readonly string[] CommonSqlStrings = new[]
    {
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT",
        "ORDER", "BY", "GROUP", "HAVING", "LIMIT", "OFFSET",
        "JOIN", "LEFT", "INNER", "OUTER", "ON", "USING",
        "UNION", "INTERSECT", "EXCEPT",
        "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE",
        "CREATE", "TABLE", "INDEX", "DROP",
        "AS", "DESC", "ASC", "BETWEEN", "IN", "IS", "NULL",
        "DISTINCT", "ALL", "CASE", "WHEN", "THEN", "ELSE", "END",
        "CAST", "TRUE", "FALSE", "DEFAULT", "COLLATE",
        "WITH", "RECURSIVE", "EXISTS", "LIKE", "GLOB", "COLLATE",
        
        "COUNT", "SUM", "AVG", "MIN", "MAX",
        "TOTAL", "GROUP_CONCAT", "RANDOM",
        
        "SUBSTR", "LENGTH", "UPPER", "LOWER", "TRIM", "LTRIM", "RTRIM",
        "REPLACE", "INSTR", "COALESCE", "IFNULL", "NULLIF",
        
        "DATE", "TIME", "DATETIME", "JULIANDAY", "STRFTIME",
        
        "ABS", "ROUND", "FLOOR", "CEIL", "SIGN", "MOD",
        
        "JSON", "JSON_EXTRACT", "JSON_TYPE", "JSON_ARRAY", "JSON_OBJECT",
        "JSON_EACH", "JSON_TREE", "JSON_INSERT", "JSON_REPLACE", "JSON_REMOVE",
        
        "INTEGER", "TEXT", "REAL", "BLOB", "NUMERIC",
        "INT", "VARCHAR", "CHAR", "DATE", "DATETIME",
        
        "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP",
        "AUTOINCREMENT", "PRIMARY", "KEY", "UNIQUE", "CHECK",
        "REFERENCES", "FOREIGN", "CASCADE", "RESTRICT", "NO", "ACTION",
    };

    public StringInterningPool()
    {
        foreach (var str in CommonSqlStrings)
        {
            _strings[str] = str;
            var lower = str.ToLower();
            _strings[lower] = lower;
        }
    }




    public void PreloadSchemaNames(IEnumerable<string>? tableNames, IEnumerable<string>? columnNames, IEnumerable<string>? indexNames)
    {
        lock (_lock)
        {
            if (tableNames != null)
            {
                foreach (var name in tableNames)
                {
                    if (!string.IsNullOrEmpty(name) && _strings.Count < 512)
                    {
                        _strings[name] = name;
                        var nl = name.ToLower(); _strings[nl] = nl;
                    }
                }
            }

            if (columnNames != null)
            {
                foreach (var name in columnNames)
                {
                    if (!string.IsNullOrEmpty(name) && _strings.Count < 512)
                    {
                        _strings[name] = name;
                        var nl = name.ToLower(); _strings[nl] = nl;
                    }
                }
            }

            if (indexNames != null)
            {
                foreach (var name in indexNames)
                {
                    if (!string.IsNullOrEmpty(name) && _strings.Count < 512)
                    {
                        _strings[name] = name;
                        var nl = name.ToLower(); _strings[nl] = nl;
                    }
                }
            }
        }
    }

    public string Intern(string? str)
    {
        if (str == null) return "";
        if (str.Length == 0) return "";

        lock (_lock)
        {
            if (_strings.TryGetValue(str, out var existing))
                return existing;

            if (_strings.Count < 256)
                _strings[str] = str;

            return str;
        }
    }

    public string InternUpper(string? str)
    {
        if (str == null) return "";
        if (str.Length == 0) return "";

        string upper = str.ToUpper();
        return Intern(upper);
    }

    public (int count, long estimatedBytes) GetStats()
    {
        lock (_lock)
        {
            long bytes = 0;
            foreach (var kvp in _strings)
            {
                bytes += kvp.Key.Length * 2;
                bytes += 50;
            }
            return (_strings.Count, bytes);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _strings.Clear();
            foreach (var str in CommonSqlStrings)
            {
                _strings[str] = str;
                var lower = str.ToLower();
                _strings[lower] = lower;
            }
        }
    }
}
