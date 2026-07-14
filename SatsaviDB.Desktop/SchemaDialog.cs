using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace SatsaviDB.Desktop;

internal static class SchemaDialog
{
    public static async Task<string?> PromptAsync(
        Window owner,
        string title,
        string label,
        string initialValue = "")
    {
        var input = new TextBox
        {
            Text = initialValue,
            MinWidth = 360,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var dialog = CreateWindow(title, label, input, out var accept, out var cancel);
        accept.Content = "Apply";
        accept.Click += (_, _) => dialog.Close(input.Text?.Trim());
        cancel.Click += (_, _) => dialog.Close(null);
        dialog.Opened += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };
        return await dialog.ShowDialog<string?>(owner);
    }

    public static async Task<bool> ConfirmAsync(
        Window owner,
        string title,
        string message,
        string confirmText = "Confirm")
    {
        var detail = new TextBlock
        {
            Text = message,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            MaxWidth = 460
        };
        var dialog = CreateWindow(title, null, detail, out var accept, out var cancel);
        accept.Content = confirmText;
        accept.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        return await dialog.ShowDialog<bool>(owner);
    }

    private static Window CreateWindow(
        string title,
        string? label,
        Control content,
        out Button accept,
        out Button cancel)
    {
        accept = new Button { MinWidth = 88 };
        cancel = new Button { Content = "Cancel", MinWidth = 88 };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancel, accept }
        };

        var stack = new StackPanel { Spacing = 10 };
        if (!string.IsNullOrWhiteSpace(label))
            stack.Children.Add(new TextBlock { Text = label });
        stack.Children.Add(content);
        stack.Children.Add(buttons);

        return new Window
        {
            Title = title,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Padding = new Thickness(18), Child = stack }
        };
    }
}
