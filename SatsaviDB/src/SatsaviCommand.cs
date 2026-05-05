using System;
using System.Collections.Generic;
using SatsaviDB.Compiler;
using SatsaviDB.Utils;
using SatsaviDB.Vdbe;

namespace SatsaviDB;

public sealed class SatsaviCommand : IDisposable
{
    private SatsaviStatement? _compiled;
    private SatsaviDataReader? _cachedReader;
    private bool _disposed;

    public SatsaviCommand() { }

    public SatsaviCommand(string sql)
    {
        CommandText = sql;
    }

    public SatsaviCommand(string sql, SatsaviConnection connection)
    {
        CommandText = sql;
        Connection = connection;
    }

    public SatsaviCommand(string sql, SatsaviConnection connection, SatsaviTransaction? transaction)
    {
        CommandText = sql;
        Connection = connection;
        Transaction = transaction;
    }

    private string _commandText = string.Empty;
    public string CommandText
    {
        get => _commandText;
        set { if (_commandText != value) { _commandText = value; _compiled?.Dispose(); _compiled = null; } }
    }
    public SatsaviConnection? Connection { get; set; }
    public SatsaviTransaction? Transaction { get; set; }
    public SatsaviParameterCollection Parameters { get; } = new();

    public void Prepare()
    {
        EnsureConnection();
        _compiled?.Dispose();
        _compiled = Connection!.Prepare(CommandText);
    }

    public SatsaviDataReader ExecuteReader()
    {
        EnsureCompiled();
        BindParameters(_compiled!);
        if (_cachedReader == null)
        {
            _cachedReader = new SatsaviDataReader(_compiled!);
        }
        else
        {
            _cachedReader.Rebind(_compiled!);
        }
        return _cachedReader;
    }

    public int ExecuteNonQuery()
    {
        EnsureCompiled();
        BindParameters(_compiled!);
        var result = _compiled!.Step();
        long changes = _compiled.Changes;
        string? errMsg = _compiled.ErrMsg;
        _compiled.Reset();
        if (result == StepResult.Error)
            throw new SatsaviException(errMsg ?? "Error executing statement.");

        if (IsDdlStatement(_commandText) || IsDmlStatement(_commandText))
        {
            GlobalConfig.Instance.QueryPlanCache.Clear();
            GlobalConfig.Instance.ResultSetCache.Clear();
            Connection?.QueryPlanCache.Clear();
        }

        return (int)changes;
    }

    private static bool IsDdlStatement(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return false;
        var trimmed = sql.AsSpan().Trim();
        if (trimmed.Length < 6) return false;
        return trimmed.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("DROP", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ALTER", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ANALYZE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDmlStatement(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return false;
        var trimmed = sql.AsSpan().Trim();
        if (trimmed.Length < 6) return false;
        return trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase);
    }

    public object? ExecuteScalar()
    {
        EnsureCompiled();
        BindParameters(_compiled!);
        object? value = null;
        if (_compiled!.Step() == StepResult.Row)
            value = _compiled.ColumnValue(0);
        _compiled.Reset();
        return value;
    }

    private void BindParameters(SatsaviStatement stmt)
    {
        int positional = 1;
        var list = Parameters.InternalList;
        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            int idx = p.ParameterIndex > 0 ? p.ParameterIndex : positional++;
            if (p.HasTypedValue)
                BindTypedValue(stmt, idx, p);
            else
                BindValue(stmt, idx, p.Value);
        }
    }

    private static void BindTypedValue(SatsaviStatement stmt, int idx, SatsaviParameter p)
    {
        switch (p.TypedKind)
        {
            case SatsaviParameter.TypeKind.Null: stmt.BindNull(idx); break;
            case SatsaviParameter.TypeKind.Int64: stmt.BindInt64(idx, p.TypedI64); break;
            case SatsaviParameter.TypeKind.Double: stmt.BindDouble(idx, p.TypedR8); break;
            case SatsaviParameter.TypeKind.Text: stmt.BindText(idx, p.TypedStr); break;
            case SatsaviParameter.TypeKind.Blob: stmt.BindBlob(idx, p.TypedBlob); break;
            default: BindValue(stmt, idx, p.Value); break;
        }
    }

    private static void BindValue(SatsaviStatement stmt, int idx, object? value)
    {
        switch (value)
        {
            case null: stmt.BindNull(idx); break;
            case DBNull: stmt.BindNull(idx); break;
            case bool b: stmt.BindInt64(idx, b ? 1 : 0); break;
            case byte v: stmt.BindInt64(idx, v); break;
            case short v: stmt.BindInt64(idx, v); break;
            case int v: stmt.BindInt64(idx, v); break;
            case long v: stmt.BindInt64(idx, v); break;
            case float v: stmt.BindDouble(idx, v); break;
            case double v: stmt.BindDouble(idx, v); break;
            case decimal v: stmt.BindDouble(idx, (double)v); break;
            case string v: stmt.BindText(idx, v); break;
            case byte[] v: stmt.BindBlob(idx, v); break;
            case DateTime v: stmt.BindText(idx, v.ToString("o")); break;
            case DateTimeOffset v: stmt.BindText(idx, v.ToString("o")); break;
            case Guid v: stmt.BindText(idx, v.ToString()); break;
            default: stmt.BindText(idx, value.ToString()); break;
        }
    }

    private void EnsureConnection()
    {
        if (Connection == null)
            throw new InvalidOperationException("SatsaviCommand has no Connection.");
        if (!Connection.IsOpen)
            throw new InvalidOperationException("Connection is not open.");
    }

    private void EnsureCompiled()
    {
        EnsureConnection();
        if (_compiled == null)
            Prepare();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _compiled?.Dispose();
        _compiled = null;
        _disposed = false;
        SatsaviCommandPool.Return(this);
    }
}

