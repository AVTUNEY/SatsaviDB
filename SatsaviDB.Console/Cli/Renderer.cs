using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SatsaviDB;

namespace SatsaviDB.Cli;

public enum OutputMode { Box, Table, Column, Csv, Json, List, Line }

/// <summary>Renders a SatsaviDataReader in the chosen output mode.</summary>
public static class Renderer
{
    public static void Render(
        SatsaviDataReader rdr,
        OutputMode mode,
        string separator,
        string nullValue,
        bool showHeaders,
        int[] colWidths,
        TextWriter w)
    {
        switch (mode)
        {
            case OutputMode.Csv:    RenderCsv(rdr, showHeaders, nullValue, w);                     break;
            case OutputMode.Json:   RenderJson(rdr, nullValue, w);                                 break;
            case OutputMode.List:   RenderList(rdr, separator, showHeaders, nullValue, w);         break;
            case OutputMode.Line:   RenderLine(rdr, nullValue, w);                                 break;
            case OutputMode.Column: RenderColumn(rdr, showHeaders, nullValue, colWidths, w);       break;
            case OutputMode.Table:  RenderAsciiTable(rdr, showHeaders, nullValue, w);              break;
            default:                RenderBox(rdr, showHeaders, nullValue, w);                     break;
        }
    }

    // ── Unicode box ───────────────────────────────────────────────────────────

    private static void RenderBox(SatsaviDataReader rdr, bool showHeaders, string nullValue, TextWriter w)
    {
        int n = rdr.FieldCount;
        if (n == 0) return;
        var headers = ColNames(rdr, n);
        var rows    = BufferRows(rdr, n, nullValue);
        var widths  = ComputeWidths(headers, rows, showHeaders, Array.Empty<int>());

        string top    = "┌" + Bar(widths, '─', '┬') + "┐";
        string div    = "├" + Bar(widths, '─', '┼') + "┤";
        string bottom = "└" + Bar(widths, '─', '┴') + "┘";

        w.WriteLine(top);
        if (showHeaders)
        {
            w.WriteLine("│" + Cells(headers, widths) + "│");
            w.WriteLine(div);
        }
        foreach (var row in rows)
            w.WriteLine("│" + Cells(row, widths) + "│");
        w.WriteLine(bottom);
        w.WriteLine($"({rows.Count} row{(rows.Count == 1 ? "" : "s")})");
    }

    // ── ASCII +--+ table ──────────────────────────────────────────────────────

    private static void RenderAsciiTable(SatsaviDataReader rdr, bool showHeaders, string nullValue, TextWriter w)
    {
        int n = rdr.FieldCount;
        if (n == 0) return;
        var headers = ColNames(rdr, n);
        var rows    = BufferRows(rdr, n, nullValue);
        var widths  = ComputeWidths(headers, rows, showHeaders, Array.Empty<int>());

        string sep = "+" + Bar(widths, '-', '+') + "+";
        w.WriteLine(sep);
        if (showHeaders)
        {
            w.WriteLine("|" + Cells(headers, widths) + "|");
            w.WriteLine(sep);
        }
        foreach (var row in rows)
            w.WriteLine("|" + Cells(row, widths) + "|");
        w.WriteLine(sep);
        w.WriteLine($"({rows.Count} row{(rows.Count == 1 ? "" : "s")})");
    }

    // ── Aligned columns ───────────────────────────────────────────────────────

    private static void RenderColumn(
        SatsaviDataReader rdr, bool showHeaders, string nullValue, int[] hints, TextWriter w)
    {
        int n = rdr.FieldCount;
        if (n == 0) return;
        var headers = ColNames(rdr, n);
        var rows    = BufferRows(rdr, n, nullValue);
        var widths  = ComputeWidths(headers, rows, showHeaders, hints);

        if (showHeaders)
        {
            w.WriteLine(string.Join("  ", headers.Select((h, i) => h.PadRight(widths[i]))));
            w.WriteLine(string.Join("  ", widths.Select(wd => new string('-', wd))));
        }
        foreach (var row in rows)
            w.WriteLine(string.Join("  ", row.Select((v, i) => v.PadRight(widths[i]))));
    }

    // ── Pipe-separated list ───────────────────────────────────────────────────

    private static void RenderList(
        SatsaviDataReader rdr, string sep, bool showHeaders, string nullValue, TextWriter w)
    {
        int n = rdr.FieldCount;
        if (n == 0) return;
        if (showHeaders)
            w.WriteLine(string.Join(sep, Enumerable.Range(0, n).Select(i => rdr.GetName(i))));
        while (rdr.Read())
            w.WriteLine(string.Join(sep, Enumerable.Range(0, n)
                .Select(i => rdr.IsDBNull(i) ? nullValue : (rdr.GetValue(i)?.ToString() ?? nullValue))));
    }

    // ── CSV (RFC 4180) ────────────────────────────────────────────────────────

    private static void RenderCsv(SatsaviDataReader rdr, bool showHeaders, string nullValue, TextWriter w)
    {
        int n = rdr.FieldCount;
        if (n == 0) return;
        if (showHeaders)
            w.WriteLine(string.Join(",", Enumerable.Range(0, n).Select(i => CsvQuote(rdr.GetName(i)))));
        while (rdr.Read())
            w.WriteLine(string.Join(",", Enumerable.Range(0, n)
                .Select(i => rdr.IsDBNull(i) ? "" : CsvQuote(rdr.GetValue(i)?.ToString() ?? ""))));
    }

    // ── JSON array of objects ─────────────────────────────────────────────────

    private static void RenderJson(SatsaviDataReader rdr, string nullValue, TextWriter w)
    {
        int n = rdr.FieldCount;
        if (n == 0) { w.WriteLine("[]"); return; }
        var headers = Enumerable.Range(0, n).Select(i => rdr.GetName(i)).ToArray();

        w.Write('[');
        bool first = true;
        while (rdr.Read())
        {
            if (!first) w.Write(',');
            first = false;
            w.Write('{');
            for (int i = 0; i < n; i++)
            {
                if (i > 0) w.Write(',');
                w.Write(JsonStr(headers[i]));
                w.Write(':');
                if (rdr.IsDBNull(i))
                {
                    w.Write("null");
                }
                else
                {
                    var val = rdr.GetValue(i);
                    switch (val)
                    {
                        case long   lv: w.Write(lv); break;
                        case int    iv: w.Write(iv); break;
                        case double dv:
                            w.Write(dv.ToString("G17", System.Globalization.CultureInfo.InvariantCulture));
                            break;
                        case byte[] bv:
                            w.Write(JsonStr(Convert.ToBase64String(bv))); break;
                        default:
                            w.Write(JsonStr(val?.ToString() ?? "")); break;
                    }
                }
            }
            w.Write('}');
        }
        w.WriteLine(']');
    }

    // ── key = value per row ───────────────────────────────────────────────────

    private static void RenderLine(SatsaviDataReader rdr, string nullValue, TextWriter w)
    {
        int n = rdr.FieldCount;
        if (n == 0) return;
        var headers = Enumerable.Range(0, n).Select(i => rdr.GetName(i)).ToArray();
        int pad = headers.Max(h => h.Length);
        bool firstRow = true;
        while (rdr.Read())
        {
            if (!firstRow) w.WriteLine();
            firstRow = false;
            for (int i = 0; i < n; i++)
            {
                string val = rdr.IsDBNull(i) ? nullValue : (rdr.GetValue(i)?.ToString() ?? nullValue);
                w.WriteLine($"{headers[i].PadLeft(pad)} = {val}");
            }
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string[] ColNames(SatsaviDataReader rdr, int n)
        => Enumerable.Range(0, n).Select(i => rdr.GetName(i)).ToArray();

    private static List<string[]> BufferRows(SatsaviDataReader rdr, int n, string nullValue)
    {
        var rows = new List<string[]>();
        while (rdr.Read())
        {
            var row = new string[n];
            for (int i = 0; i < n; i++)
                row[i] = rdr.IsDBNull(i) ? nullValue : (rdr.GetValue(i)?.ToString() ?? nullValue);
            rows.Add(row);
        }
        return rows;
    }

    private static int[] ComputeWidths(string[] headers, List<string[]> rows, bool showHeaders, int[] hints)
    {
        int n = headers.Length;
        var widths = new int[n];
        for (int i = 0; i < n; i++)
        {
            // Use hint if provided and positive, else compute from data
            if (i < hints.Length && hints[i] > 0)
            {
                widths[i] = hints[i];
                continue;
            }
            widths[i] = showHeaders ? headers[i].Length : 0;
            foreach (var row in rows)
                if (i < row.Length) widths[i] = Math.Max(widths[i], row[i].Length);
        }
        return widths;
    }

    private static string Bar(int[] widths, char fill, char joint)
        => string.Join(joint.ToString(), widths.Select(w => new string(fill, w + 2)));

    private static string Cells(string[] values, int[] widths)
        => string.Join("│", values.Select((v, i) => $" {(i < widths.Length ? v.PadRight(widths[i]) : v)} "));

    private static string CsvQuote(string s)
    {
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
            return '"' + s.Replace("\"", "\"\"") + '"';
        return s;
    }

    private static string JsonStr(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (char c in s)
            sb.Append(c switch
            {
                '"'  => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _    => c < 0x20 ? $"\\u{(int)c:x4}" : c.ToString()
            });
        sb.Append('"');
        return sb.ToString();
    }
}
