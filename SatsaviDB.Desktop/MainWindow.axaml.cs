using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using SatsaviDB;

namespace SatsaviDB.Desktop;

public partial class MainWindow : Window
{
    private SatsaviConnection? _conn;
    private readonly ObservableCollection<string> _tables = [];

    public MainWindow()
    {
        InitializeComponent();
        TableList.ItemsSource = _tables;
        SqlEditor.KeyDown += Editor_KeyDown;
    }

    private void Editor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 || (e.Key == Key.Return && e.KeyModifiers == KeyModifiers.Control))
        {
            ExecuteQuery();
            e.Handled = true;
        }
    }

    private void ConnectBtn_Click(object? sender, RoutedEventArgs e) =>
        Connect(ConnectionBox.Text?.Trim() ?? ":memory:");

    private async void OpenFileBtn_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open SatsaviDB Database",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("SatsaviDB Database") { Patterns = ["*.db", "*.satsavi", "*.satsavi3"] },
                new FilePickerFileType("All Files")       { Patterns = ["*"] }
            ]
        });

        if (files.Count > 0)
        {
            string path = files[0].TryGetLocalPath() ?? files[0].Path.LocalPath;
            ConnectionBox.Text = path;
            Connect(path);
        }
    }

    private void RefreshBtn_Click(object? sender, RoutedEventArgs e) => RefreshTables();

    private void Connect(string path)
    {
        try
        {
            _conn?.Dispose();
            _conn = new SatsaviConnection(path);
            _conn.Open();
            ConnStatus.Text = $"✓  {(path == ":memory:" ? "in-memory" : System.IO.Path.GetFileName(path))}";
            ConnStatus.Foreground = Avalonia.Media.Brush.Parse("#4EC94E");
            BottomStatus.Text = $"Connected: {path}";
            RefreshTables();
        }
        catch (Exception ex)
        {
            ConnStatus.Text = "✗  Connection failed";
            ConnStatus.Foreground = Avalonia.Media.Brush.Parse("#F44747");
            BottomStatus.Text = $"Error: {ex.Message}";
        }
    }

    private void RefreshTables()
    {
        _tables.Clear();
        if (_conn == null) return;
        try
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM satsavi_master WHERE type='table' ORDER BY name";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
                _tables.Add(rdr.GetValue(0)?.ToString() ?? "");
        }
        catch { }
    }

    private void TableList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (TableList.SelectedItem is string tbl)
        {
            SqlEditor.Text = $"SELECT * FROM \"{tbl}\" LIMIT 200;";
            ExecuteQuery();
        }
    }

    private void RunBtn_Click(object? sender, RoutedEventArgs e) => ExecuteQuery();

    private void ClearBtn_Click(object? sender, RoutedEventArgs e)
    {
        SqlEditor.Text = "";
        ResultsGrid.Columns.Clear();
        ResultsGrid.ItemsSource = null;
        ResultLabel.Text = "Results";
        RowCountLabel.Text = "";
    }

    private void FormatBtn_Click(object? sender, RoutedEventArgs e)
    {
        string sql = SqlEditor.Text ?? "";
        if (string.IsNullOrWhiteSpace(sql)) return;
        SqlEditor.Text = FormatSql(sql);
    }

    private void ExecuteQuery()
    {
        if (_conn == null)
        {
            Connect(ConnectionBox.Text?.Trim() ?? ":memory:");
            if (_conn == null) return;
        }

        string sql = GetActiveSql();
        if (string.IsNullOrWhiteSpace(sql)) return;

        try
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;

            bool isQuery = StartsWithKeyword(sql, "SELECT", "WITH", "PRAGMA", "EXPLAIN");

            if (isQuery)
            {
                using var rdr = cmd.ExecuteReader();
                int colCount = rdr.FieldCount;
                var colNames = new string[colCount];
                for (int i = 0; i < colCount; i++)
                    colNames[i] = rdr.GetName(i) ?? $"col{i}";

                var rows = new List<string[]>();
                while (rdr.Read())
                {
                    var row = new string[colCount];
                    for (int i = 0; i < colCount; i++)
                        row[i] = rdr.IsDBNull(i) ? "NULL" : (rdr.GetValue(i)?.ToString() ?? "NULL");
                    rows.Add(row);
                }

                ResultsGrid.Columns.Clear();
                for (int i = 0; i < colNames.Length; i++)
                {
                    int idx = i;
                    ResultsGrid.Columns.Add(new DataGridTextColumn
                    {
                        Header = colNames[idx],
                        Binding = new Binding($"[{idx}]"),
                        Width = DataGridLength.Auto
                    });
                }

                ResultsGrid.ItemsSource = rows;
                ResultLabel.Text = "Results";
                RowCountLabel.Text = $"{rows.Count} row{(rows.Count == 1 ? "" : "s")}";
                BottomStatus.Text = $"Query returned {rows.Count} row{(rows.Count == 1 ? "" : "s")}";
            }
            else
            {
                int affected = cmd.ExecuteNonQuery();
                ResultsGrid.Columns.Clear();
                ResultsGrid.ItemsSource = null;
                ResultLabel.Text = $"OK — {affected} row{(affected == 1 ? "" : "s")} affected";
                RowCountLabel.Text = "";
                BottomStatus.Text = $"Statement executed: {affected} row(s) affected";
                RefreshTables();
            }
        }
        catch (Exception ex)
        {
            ResultLabel.Text = $"Error";
            RowCountLabel.Text = "";
            BottomStatus.Text = $"✗  {ex.Message}";

            ResultsGrid.Columns.Clear();
            ResultsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = "Error",
                Binding = new Binding("[0]"),
                Width = new DataGridLength(1, DataGridLengthUnitType.Star)
            });
            ResultsGrid.ItemsSource = new List<string[]> { new[] { ex.Message } };
        }
    }

    private string GetActiveSql()
    {
        string selected = SqlEditor.SelectedText?.Trim() ?? "";
        if (selected.Length > 0) return selected;
        return SqlEditor.Text?.Trim() ?? "";
    }

    private static bool StartsWithKeyword(string sql, params string[] keywords)
    {
        string trimmed = sql.TrimStart();
        foreach (var kw in keywords)
            if (trimmed.StartsWith(kw, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string FormatSql(string sql)
    {
        string[] keywords = ["SELECT", "FROM", "WHERE", "AND", "OR", "ORDER BY", "GROUP BY",
                              "HAVING", "LIMIT", "OFFSET", "JOIN", "LEFT JOIN", "INNER JOIN",
                              "INSERT INTO", "VALUES", "UPDATE", "SET", "DELETE FROM",
                              "CREATE TABLE", "DROP TABLE", "WITH", "UNION", "UNION ALL"];
        string result = sql.Trim();
        foreach (var kw in keywords)
        {
            string pattern = $" {kw} ";
            string replacement = $"\n{kw} ";
            result = System.Text.RegularExpressions.Regex.Replace(
                result, pattern, replacement, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
        return result.Trim();
    }
}

