using System;
using System.Collections.Generic;

namespace SatsaviDB.Utils.Caching;

public sealed class StringInterningPool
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
        "COUNT", "SUM", "AVG", "MIN", "MAX"
    };

    public StringInterningPool()
    {
        foreach (var str in CommonSqlStrings)
        {
            _strings[str] = str;
            _strings[str.ToLower()] = str.ToLower();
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
                bytes += kvp.Key.Length * 2; // UTF-16 encoding
                bytes += 50; // Overhead per string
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
                _strings[str.ToLower()] = str.ToLower();
            }
        }
    }
}
