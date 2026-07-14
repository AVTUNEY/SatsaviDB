using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SatsaviDB.Compiler;

namespace SatsaviDB.Desktop;

internal sealed class RelationshipDiagram : UserControl
{
    private const double CardWidth = 230;
    private readonly Canvas _canvas = new() { Width = 3200, Height = 2200, Background = Brushes.Transparent };
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TranslateTransform _translate = new(0, 0);
    private readonly Dictionary<Border, TableNode> _cardNodes = [];
    private readonly List<RelationEdge> _edges = [];
    private TableNode? _dragNode;
    private Point _dragOffset;
    private bool _panning;
    private Point _panStart;
    private Point _translateStart;

    public RelationshipDiagram()
    {
        var transforms = new TransformGroup();
        transforms.Children.Add(_scale);
        transforms.Children.Add(_translate);
        _canvas.RenderTransform = transforms;
        _canvas.RenderTransformOrigin = RelativePoint.TopLeft;

        Content = new Border
        {
            Background = Brush.Parse("#171717"),
            ClipToBounds = true,
            Child = _canvas
        };

        PointerPressed += Diagram_PointerPressed;
        PointerMoved += Diagram_PointerMoved;
        PointerReleased += Diagram_PointerReleased;
        PointerWheelChanged += Diagram_PointerWheelChanged;
    }

    public void SetSchema(DatabaseSchema schema)
    {
        _canvas.Children.Clear();
        _cardNodes.Clear();
        _edges.Clear();

        var tables = schema.Tables
            .Where(t => !string.Equals(t.Name, "satsavi_master", StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        const int columnsPerRow = 4;
        for (int index = 0; index < tables.Length; index++)
        {
            var table = tables[index];
            int row = index / columnsPerRow;
            int column = index % columnsPerRow;
            var node = new TableNode(table, new Point(60 + column * 290, 60 + row * 330));
            node.Card = CreateTableCard(node);
            _cardNodes[node.Card] = node;
        }

        foreach (var node in _cardNodes.Values)
        {
            foreach (var foreignKey in node.Table.ForeignKeys)
            {
                var target = _cardNodes.Values.FirstOrDefault(n =>
                    string.Equals(n.Table.Name, foreignKey.ParentTable, StringComparison.OrdinalIgnoreCase));
                if (target is null) continue;

                int targetColumn = foreignKey.ParentColIdx >= 0
                    ? foreignKey.ParentColIdx
                    : target.Table.Columns.FindIndex(c => string.Equals(
                        c.Name, foreignKey.ParentColName, StringComparison.OrdinalIgnoreCase));
                if (targetColumn < 0) targetColumn = Math.Max(0, target.Table.PkColumnIndex);

                var line = new Line
                {
                    Stroke = Brush.Parse("#4FC1FF"),
                    StrokeThickness = 2,
                    Opacity = 0.82
                };
                var edge = new RelationEdge(node, target, foreignKey.LocalColIndex, targetColumn, line);
                _edges.Add(edge);
                _canvas.Children.Add(line);
            }
        }

        foreach (var node in _cardNodes.Values)
        {
            Canvas.SetLeft(node.Card, node.Position.X);
            Canvas.SetTop(node.Card, node.Position.Y);
            _canvas.Children.Add(node.Card);
        }
        UpdateEdges();
        ResetView();
    }

    public void ResetView()
    {
        _scale.ScaleX = 1;
        _scale.ScaleY = 1;
        _translate.X = 0;
        _translate.Y = 0;
    }

    private Border CreateTableCard(TableNode node)
    {
        var body = new StackPanel();
        body.Children.Add(new Border
        {
            Background = Brush.Parse("#094771"),
            Padding = new Thickness(10, 8),
            Child = new TextBlock
            {
                Text = node.Table.Name,
                FontWeight = FontWeight.Bold,
                FontSize = 14,
                Foreground = Brushes.White
            }
        });

        for (int index = 0; index < node.Table.Columns.Count; index++)
        {
            var column = node.Table.Columns[index];
            string marker = column.PrimaryKey ? "PK" : node.Table.ForeignKeys.Any(f => f.LocalColIndex == index) ? "FK" : "  ";
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("32,*,Auto"), Margin = new Thickness(8, 4) };
            row.Children.Add(new TextBlock
            {
                Text = marker,
                Foreground = marker == "PK" ? Brush.Parse("#FFD700") : Brush.Parse("#4FC1FF"),
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center
            });
            var name = new TextBlock
            {
                Text = column.Name,
                Foreground = Brush.Parse("#DCDCAA"),
                FontFamily = new FontFamily("Menlo,Consolas,monospace"),
                FontSize = 12
            };
            Grid.SetColumn(name, 1);
            row.Children.Add(name);
            var type = new TextBlock
            {
                Text = column.TypeName ?? "ANY",
                Foreground = Brush.Parse("#9CDCFE"),
                FontSize = 11
            };
            Grid.SetColumn(type, 2);
            row.Children.Add(type);
            body.Children.Add(row);
        }

        var card = new Border
        {
            Width = CardWidth,
            Background = Brush.Parse("#252526"),
            BorderBrush = Brush.Parse("#555555"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            BoxShadow = new BoxShadows(new BoxShadow
            {
                Blur = 12,
                OffsetX = 0,
                OffsetY = 3,
                Color = Color.FromArgb(100, 0, 0, 0)
            }),
            Child = body
        };
        card.PointerPressed += Card_PointerPressed;
        return card;
    }

    private void Card_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border card || !_cardNodes.TryGetValue(card, out var node)) return;
        var point = e.GetCurrentPoint(card);
        if (!point.Properties.IsLeftButtonPressed) return;
        _dragNode = node;
        _dragOffset = e.GetPosition(_canvas) - node.Position;
        e.Pointer.Capture(card);
        e.Handled = true;
    }

    private void Diagram_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled) return;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsMiddleButtonPressed) return;
        _panning = true;
        _panStart = e.GetPosition(this);
        _translateStart = new Point(_translate.X, _translate.Y);
        e.Pointer.Capture(this);
    }

    private void Diagram_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragNode != null)
        {
            Point position = e.GetPosition(_canvas) - _dragOffset;
            _dragNode.Position = new Point(Math.Max(10, position.X), Math.Max(10, position.Y));
            Canvas.SetLeft(_dragNode.Card, _dragNode.Position.X);
            Canvas.SetTop(_dragNode.Card, _dragNode.Position.Y);
            UpdateEdges();
            return;
        }

        if (!_panning) return;
        Point current = e.GetPosition(this);
        _translate.X = _translateStart.X + current.X - _panStart.X;
        _translate.Y = _translateStart.Y + current.Y - _panStart.Y;
    }

    private void Diagram_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragNode = null;
        _panning = false;
        e.Pointer.Capture(null);
    }

    private void Diagram_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        Point pointer = e.GetPosition(this);
        double oldScale = _scale.ScaleX;
        double newScale = Math.Clamp(oldScale * (e.Delta.Y > 0 ? 1.12 : 0.89), 0.35, 2.5);
        double worldX = (pointer.X - _translate.X) / oldScale;
        double worldY = (pointer.Y - _translate.Y) / oldScale;
        _scale.ScaleX = newScale;
        _scale.ScaleY = newScale;
        _translate.X = pointer.X - worldX * newScale;
        _translate.Y = pointer.Y - worldY * newScale;
        e.Handled = true;
    }

    private void UpdateEdges()
    {
        foreach (var edge in _edges)
        {
            double sourceY = edge.Source.Position.Y + 50 + edge.SourceColumn * 25;
            double targetY = edge.Target.Position.Y + 50 + edge.TargetColumn * 25;
            bool sourceOnLeft = edge.Source.Position.X < edge.Target.Position.X;
            edge.Line.StartPoint = new Point(
                edge.Source.Position.X + (sourceOnLeft ? CardWidth : 0), sourceY);
            edge.Line.EndPoint = new Point(
                edge.Target.Position.X + (sourceOnLeft ? 0 : CardWidth), targetY);
        }
    }

    private sealed class TableNode(TableInfo table, Point position)
    {
        public TableInfo Table { get; } = table;
        public Point Position { get; set; } = position;
        public Border Card { get; set; } = null!;
    }

    private sealed record RelationEdge(
        TableNode Source,
        TableNode Target,
        int SourceColumn,
        int TargetColumn,
        Line Line);
}

internal sealed class RelationshipDiagramWindow : Window
{
    private readonly RelationshipDiagram _diagram = new();

    public RelationshipDiagramWindow(DatabaseSchema schema)
    {
        Title = "SatsaviDB Relationships";
        Width = 1250;
        Height = 800;
        MinWidth = 700;
        MinHeight = 500;

        var reset = new Button { Content = "Reset view", Margin = new Thickness(6) };
        reset.Click += (_, _) => _diagram.ResetView();
        var toolbar = new DockPanel { Background = Brush.Parse("#2D2D2D") };
        toolbar.Children.Add(reset);
        DockPanel.SetDock(toolbar, Dock.Top);

        var layout = new DockPanel();
        layout.Children.Add(toolbar);
        layout.Children.Add(_diagram);
        Content = layout;
        _diagram.SetSchema(schema);
    }
}
