using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using AvaloniaEdit.Highlighting;
using SatsaviDB;

namespace SatsaviDB.Desktop;

public partial class MainWindow : Window
{
    private const int ResultRowLimit = 1_000;
    private DatabaseSession? _session;
    private SchemaSnapshot _schema = SchemaSnapshot.Empty;
    private CancellationTokenSource? _queryCts;
    private int _connectGeneration;
    private readonly ObservableCollection<string> _tables = [];
    private readonly ObservableCollection<ColumnEntry> _columns = [];
    private string[] _resultHeaders = [];
    private List<string[]> _resultRows = [];

    public MainWindow()
    {
        InitializeComponent();
        TableList.ItemsSource = _tables;
        ColumnList.ItemsSource = _columns;
        SqlEditor.KeyDown += Editor_KeyDown;
        SqlEditor.SyntaxHighlighting = HighlightingManager.Instance.GetDefinition("TSQL");
    }

    private void Editor_KeyDown(object? sender, KeyEventArgs e)
    {
        bool executeModifier = e.KeyModifiers.HasFlag(KeyModifiers.Control) ||
                               e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (e.Key == Key.F5 || (e.Key == Key.Return && executeModifier))
        {
            _ = ExecuteQueryAsync();
            e.Handled = true;
        }
    }

    private async void ConnectBtn_Click(object? sender, RoutedEventArgs e) =>
        await ConnectAsync(ConnectionBox.Text?.Trim() ?? ":memory:");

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
            await ConnectAsync(path);
        }
    }

    private async void NewFileBtn_Click(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Create SatsaviDB Database",
            SuggestedFileName = "database.satsavi",
            DefaultExtension = "satsavi",
            FileTypeChoices =
            [
                new FilePickerFileType("SatsaviDB Database") { Patterns = ["*.satsavi"] }
            ]
        });

        if (file is null) return;
        string path = file.TryGetLocalPath() ?? file.Path.LocalPath;
        ConnectionBox.Text = path;
        await ConnectAsync(path);
    }

    private async void RefreshBtn_Click(object? sender, RoutedEventArgs e) => await RefreshTablesAsync();

    private async Task ConnectAsync(string path)
    {
        int generation = ++_connectGeneration;
        CancelRunningQuery();
        DatabaseSession? previous = _session;
        _session = null;
        _schema = SchemaSnapshot.Empty;
        _tables.Clear();
        _columns.Clear();
        ConnStatus.Text = "…  Connecting";
        BottomStatus.Text = $"Opening {path}";

        try
        {
            if (previous != null) await previous.DisposeAsync();
            DatabaseSession session = await DatabaseSession.OpenAsync(path);
            if (generation != _connectGeneration)
            {
                await session.DisposeAsync();
                return;
            }

            _session = session;
            string label = path == ":memory:" ? "in-memory" : Path.GetFileName(path);
            Title = $"SatsaviDB Studio — {label}";
            ConnStatus.Text = $"✓  {label}";
            ConnStatus.Foreground = Avalonia.Media.Brush.Parse("#4EC94E");
            BottomStatus.Text = $"Connected: {path}";
            await RefreshTablesAsync();
        }
        catch (Exception ex)
        {
            if (generation != _connectGeneration) return;
            ConnStatus.Text = "✗  Connection failed";
            ConnStatus.Foreground = Avalonia.Media.Brush.Parse("#F44747");
            BottomStatus.Text = $"Error: {ex.Message}";
        }
    }

    private async Task RefreshTablesAsync()
    {
        if (_session is not { } session)
        {
            _schema = SchemaSnapshot.Empty;
            _tables.Clear();
            _columns.Clear();
            return;
        }

        try
        {
            SchemaSnapshot snapshot = await session.RunAsync(SchemaSnapshot.Read, CancellationToken.None);
            if (!ReferenceEquals(session, _session)) return;
            _schema = snapshot;
            _tables.Clear();
            _columns.Clear();
            foreach (var table in snapshot.Tables)
                _tables.Add(table.Name);
        }
        catch (Exception ex)
        {
            BottomStatus.Text = $"Could not refresh schema: {ex.Message}";
        }
    }

    private async void TableList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (TableList.SelectedItem is not string tbl) return;

        _columns.Clear();
        if (_schema.FindTable(tbl) is { } table)
        {
            foreach (var column in table.Columns)
            {
                string flags = column.PrimaryKey ? "  PK" : column.NotNull ? "  NOT NULL" : "";
                _columns.Add(new ColumnEntry(
                    column.Name,
                    $"{column.Name}  {column.TypeName ?? "ANY"}{flags}",
                    column.NotNull));
            }
        }

        SqlEditor.Text = $"SELECT * FROM {QuoteIdentifier(tbl)} LIMIT 200;";
        await ExecuteQueryAsync();
    }

    private async void RunBtn_Click(object? sender, RoutedEventArgs e) => await ExecuteQueryAsync();

    private void CancelBtn_Click(object? sender, RoutedEventArgs e)
    {
        CancelRunningQuery();
        BottomStatus.Text = "Cancelling…";
    }

    private async void DiagramBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (_session == null)
        {
            BottomStatus.Text = "Connect to a database before opening relationships.";
            return;
        }
        await RefreshTablesAsync();
        new RelationshipDiagramWindow(_schema).Show(this);
    }

    private void TableList_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(TableList).Properties.IsRightButtonPressed) return;
        if (e.Source is Control control && control.FindAncestorOfType<ListBoxItem>() is { } item)
            TableList.SelectedItem = item.DataContext;
    }

    private void ColumnList_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(ColumnList).Properties.IsRightButtonPressed) return;
        if (e.Source is Control control && control.FindAncestorOfType<ListBoxItem>() is { } item)
            ColumnList.SelectedItem = item.DataContext;
    }

    private string? SelectedTable => TableList.SelectedItem as string;
    private ColumnEntry? SelectedColumn => ColumnList.SelectedItem as ColumnEntry;

    private async void BrowseTable_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedTable is not { } table) return;
        SqlEditor.Text = $"SELECT * FROM {QuoteIdentifier(table)} LIMIT 200;";
        await ExecuteQueryAsync();
    }

    private void GenerateSelect_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedTable is not { } table) return;
        IReadOnlyList<ColumnSchema> columns = _schema.FindTable(table)?.Columns ?? [];
        string projection = columns.Count == 0
            ? "*"
            : string.Join(",\n    ", columns.Select(c => QuoteIdentifier(c.Name)));
        SqlEditor.Text = $"SELECT\n    {projection}\nFROM {QuoteIdentifier(table)}\nLIMIT 200;";
        SqlEditor.Focus();
    }

    private async void CopyTableName_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedTable is not { } table || Clipboard is null) return;
        await Clipboard.SetTextAsync(table);
        BottomStatus.Text = $"Copied table name: {table}";
    }

    private async void CopyColumnName_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedColumn is not { } column || Clipboard is null) return;
        await Clipboard.SetTextAsync(column.Name);
        BottomStatus.Text = $"Copied column name: {column.Name}";
    }

    private async void RenameTable_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedTable is not { } table) return;
        string? next = await SchemaDialog.PromptAsync(this, "Rename table", "New table name", table);
        if (string.IsNullOrWhiteSpace(next) || string.Equals(table, next, StringComparison.Ordinal)) return;
        await ExecuteSchemaCommandAsync(
            $"ALTER TABLE {QuoteIdentifier(table)} RENAME TO {QuoteIdentifier(next)}",
            $"Renamed {table} to {next}");
    }

    private async void AddColumn_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedTable is not { } table) return;
        string? definition = await SchemaDialog.PromptAsync(
            this,
            $"Add column to {table}",
            "Column definition (name, type, and optional constraints)",
            "new_column TEXT");
        if (string.IsNullOrWhiteSpace(definition)) return;
        await ExecuteSchemaCommandAsync(
            $"ALTER TABLE {QuoteIdentifier(table)} ADD COLUMN {definition}",
            $"Added column to {table}");
    }

    private async void DropTable_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedTable is not { } table) return;
        bool confirmed = await SchemaDialog.ConfirmAsync(
            this,
            "Drop table",
            $"Drop table '{table}' and all of its data? This cannot be undone.",
            "Drop table");
        if (!confirmed) return;
        await ExecuteSchemaCommandAsync($"DROP TABLE {QuoteIdentifier(table)}", $"Dropped table {table}");
    }

    private async void RenameColumn_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedTable is not { } table || SelectedColumn is not { } column) return;
        string? next = await SchemaDialog.PromptAsync(this, "Rename column", "New column name", column.Name);
        if (string.IsNullOrWhiteSpace(next) || string.Equals(column.Name, next, StringComparison.Ordinal)) return;
        await ExecuteSchemaCommandAsync(
            $"ALTER TABLE {QuoteIdentifier(table)} RENAME COLUMN {QuoteIdentifier(column.Name)} TO {QuoteIdentifier(next)}",
            $"Renamed {column.Name} to {next}");
    }

    private async void DropColumn_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedTable is not { } table || SelectedColumn is not { } column) return;
        bool confirmed = await SchemaDialog.ConfirmAsync(
            this,
            "Drop column",
            $"Drop column '{column.Name}' from '{table}'? Existing values will be lost.",
            "Drop column");
        if (!confirmed) return;
        await ExecuteSchemaCommandAsync(
            $"ALTER TABLE {QuoteIdentifier(table)} DROP COLUMN {QuoteIdentifier(column.Name)}",
            $"Dropped column {column.Name}");
    }

    private async void SetNotNull_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedTable is not { } table || SelectedColumn is not { } column) return;
        await ExecuteSchemaCommandAsync(
            $"ALTER TABLE {QuoteIdentifier(table)} ALTER COLUMN {QuoteIdentifier(column.Name)} SET NOT NULL",
            $"Set {column.Name} to NOT NULL");
    }

    private async void DropNotNull_Click(object? sender, RoutedEventArgs e)
    {
        if (SelectedTable is not { } table || SelectedColumn is not { } column) return;
        await ExecuteSchemaCommandAsync(
            $"ALTER TABLE {QuoteIdentifier(table)} ALTER COLUMN {QuoteIdentifier(column.Name)} DROP NOT NULL",
            $"Removed NOT NULL from {column.Name}");
    }

    private async Task ExecuteSchemaCommandAsync(string sql, string successMessage)
    {
        if (_session is not { } session) return;
        try
        {
            await session.RunAsync((connection, _) =>
            {
                using var command = connection.CreateCommand(sql);
                return command.ExecuteNonQuery();
            }, CancellationToken.None);
            await RefreshTablesAsync();
            BottomStatus.Text = successMessage;
        }
        catch (Exception ex)
        {
            BottomStatus.Text = $"Schema change failed: {ex.Message}";
        }
    }

    private void ClearBtn_Click(object? sender, RoutedEventArgs e)
    {
        SqlEditor.Text = "";
        ResultsGrid.Columns.Clear();
        ResultsGrid.ItemsSource = null;
        ResultLabel.Text = "Results";
        RowCountLabel.Text = "";
        _resultHeaders = [];
        _resultRows = [];
        ExportBtn.IsEnabled = false;
    }

    private void FormatBtn_Click(object? sender, RoutedEventArgs e)
    {
        string sql = SqlEditor.Text ?? "";
        if (string.IsNullOrWhiteSpace(sql)) return;
        SqlEditor.Text = FormatSql(sql);
    }

    private void CancelRunningQuery() => _queryCts?.Cancel();

    private void SetRunning(bool running)
    {
        RunBtn.IsEnabled = !running;
        CancelBtn.IsEnabled = running;
    }

    private async Task ExecuteQueryAsync()
    {
        if (_session == null)
        {
            await ConnectAsync(ConnectionBox.Text?.Trim() ?? ":memory:");
            if (_session == null) return;
        }

        string sql = GetActiveSql();
        if (string.IsNullOrWhiteSpace(sql)) return;

        CancelRunningQuery();
        var cts = new CancellationTokenSource();
        _queryCts = cts;
        DatabaseSession session = _session;
        bool isQuery = StartsWithKeyword(sql, "SELECT", "WITH", "PRAGMA", "EXPLAIN", "VALUES");
        SetRunning(true);
        BottomStatus.Text = "Running…";

        try
        {
            QueryOutcome outcome = await session.RunAsync(
                (connection, token) => RunSql(connection, sql, isQuery, token), cts.Token);
            if (!ReferenceEquals(cts, _queryCts)) return;
            ShowOutcome(outcome);
            if (!outcome.IsQuery) await RefreshTablesAsync();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!ReferenceEquals(cts, _queryCts)) return;
            ResultLabel.Text = "Cancelled";
            RowCountLabel.Text = "";
            BottomStatus.Text = "Query cancelled";
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(cts, _queryCts)) return;
            ShowError(ex.Message);
        }
        finally
        {
            if (ReferenceEquals(cts, _queryCts))
            {
                _queryCts = null;
                SetRunning(false);
            }
            cts.Dispose();
        }
    }

    private static QueryOutcome RunSql(SatsaviConnection connection, string sql, bool isQuery, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stopwatch = Stopwatch.StartNew();
        using var cmd = connection.CreateCommand(sql);
        if (!isQuery)
        {
            int affected = cmd.ExecuteNonQuery();
            return new QueryOutcome(false, [], [], false, affected, stopwatch.ElapsedMilliseconds);
        }

        using var rdr = cmd.ExecuteReader();
        int colCount = rdr.FieldCount;
        var colNames = new string[colCount];
        for (int i = 0; i < colCount; i++)
            colNames[i] = rdr.GetName(i) ?? $"col{i}";

        var rows = new List<string[]>();
        while (rows.Count < ResultRowLimit)
        {
            token.ThrowIfCancellationRequested();
            if (!rdr.Read()) break;
            var row = new string[colCount];
            for (int i = 0; i < colCount; i++)
                row[i] = FormatValue(rdr.GetValue(i));
            rows.Add(row);
        }
        bool truncated = rows.Count == ResultRowLimit && rdr.Read();
        return new QueryOutcome(true, colNames, rows, truncated, 0, stopwatch.ElapsedMilliseconds);
    }

    private void ShowOutcome(QueryOutcome outcome)
    {
        ResultsGrid.Columns.Clear();
        if (!outcome.IsQuery)
        {
            ResultsGrid.ItemsSource = null;
            _resultHeaders = [];
            _resultRows = [];
            ExportBtn.IsEnabled = false;
            ResultLabel.Text = $"OK — {outcome.Affected} row{(outcome.Affected == 1 ? "" : "s")} affected";
            RowCountLabel.Text = $"{outcome.ElapsedMilliseconds:N0} ms";
            BottomStatus.Text = $"Statement executed: {outcome.Affected} row(s) affected in {outcome.ElapsedMilliseconds:N0} ms";
            return;
        }

        for (int i = 0; i < outcome.Headers.Length; i++)
        {
            ResultsGrid.Columns.Add(new DataGridTextColumn
            {
                Header = outcome.Headers[i],
                Binding = new Binding($"[{i}]"),
                Width = DataGridLength.Auto
            });
        }

        ResultsGrid.ItemsSource = outcome.Rows;
        _resultHeaders = outcome.Headers;
        _resultRows = outcome.Rows;
        ExportBtn.IsEnabled = outcome.Rows.Count > 0;
        ResultLabel.Text = "Results";
        RowCountLabel.Text = outcome.Truncated
            ? $"First {outcome.Rows.Count:N0} rows · {outcome.ElapsedMilliseconds:N0} ms"
            : $"{outcome.Rows.Count:N0} row{(outcome.Rows.Count == 1 ? "" : "s")} · {outcome.ElapsedMilliseconds:N0} ms";
        BottomStatus.Text = outcome.Truncated
            ? $"Result capped at {ResultRowLimit:N0} rows"
            : $"Query completed in {outcome.ElapsedMilliseconds:N0} ms";
    }

    private void ShowError(string message)
    {
        ResultLabel.Text = "Error";
        RowCountLabel.Text = "";
        BottomStatus.Text = $"✗  {message}";

        ResultsGrid.Columns.Clear();
        _resultHeaders = ["Error"];
        _resultRows = [[message]];
        ExportBtn.IsEnabled = false;
        ResultsGrid.Columns.Add(new DataGridTextColumn
        {
            Header = "Error",
            Binding = new Binding("[0]"),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });
        ResultsGrid.ItemsSource = _resultRows;
    }

    private async void ExportBtn_Click(object? sender, RoutedEventArgs e)
    {
        if (_resultHeaders.Length == 0) return;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Query Results",
            SuggestedFileName = "satsavidb-results.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV file") { Patterns = ["*.csv"] }]
        });
        if (file is null) return;

        try
        {
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteLineAsync(string.Join(',', _resultHeaders.Select(EscapeCsv)));
            foreach (var row in _resultRows)
                await writer.WriteLineAsync(string.Join(',', row.Select(EscapeCsv)));
            BottomStatus.Text = $"Exported {_resultRows.Count:N0} row(s) to {file.Name}";
        }
        catch (Exception ex)
        {
            BottomStatus.Text = $"Export failed: {ex.Message}";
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

    private static string QuoteIdentifier(string value) => SchemaSnapshot.QuoteIdentifier(value);

    private static string FormatValue(object? value) => value switch
    {
        null => "NULL",
        byte[] bytes => $"0x{Convert.ToHexString(bytes)}",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? "NULL",
        _ => value.ToString() ?? "NULL"
    };

    private static string EscapeCsv(string value)
    {
        if (!value.Contains(',') && !value.Contains('"') && !value.Contains('\n') && !value.Contains('\r'))
            return value;
        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    protected override void OnClosed(EventArgs e)
    {
        CancelRunningQuery();
        DatabaseSession? session = _session;
        _session = null;
        session?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        base.OnClosed(e);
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

    private sealed record ColumnEntry(string Name, string Display, bool NotNull);

    private sealed record QueryOutcome(
        bool IsQuery,
        string[] Headers,
        List<string[]> Rows,
        bool Truncated,
        int Affected,
        long ElapsedMilliseconds);
}
