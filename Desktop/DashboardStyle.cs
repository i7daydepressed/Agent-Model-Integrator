using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Ami.Desktop;

internal static class DashboardStyle {
    public static readonly IBrush Ink = Brush.Parse("#18262B");
    public static readonly IBrush Muted = Brush.Parse("#52636C");
    public static readonly IBrush Accent = Brush.Parse("#006755");
    public static readonly IBrush Warning = Brush.Parse("#98441F");
    public static readonly IBrush Line = Brush.Parse("#DFE5E6");
    public static readonly IBrush Selected = Brush.Parse("#D6EBE5");
    public static readonly IBrush Canvas = Brush.Parse("#F7F9FA");

    public static TextBlock Label(string text, double size = 13, IBrush? color = null, bool strong = false) {
        return new TextBlock {
            Text = text,
            FontSize = size,
            FontWeight = strong ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = color ?? Ink,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    public static SelectableTextBlock Selectable(string text, double size, IBrush color, bool strong = false) {
        return new SelectableTextBlock {
            Text = text,
            FontSize = size,
            FontWeight = strong ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = color,
            TextWrapping = TextWrapping.Wrap,
            SelectionBrush = Selected,
            SelectionForegroundBrush = Ink,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    public static Border Card(Control child) {
        return new Border {
            Child = child,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            BorderBrush = Line,
            Background = Brushes.White,
            Padding = new Thickness(18, 15)
        };
    }

    public static Grid Pair(Control left, Control right) {
        Grid.SetColumn(right, 1);
        return new Grid {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            Children = { left, right }
        };
    }

    public static Button ActionButton(string caption, Action action) {
        var button = new Button {
            Content = caption,
            FontSize = 13,
            CornerRadius = new CornerRadius(7),
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(13, 8)
        };
        button.Click += (_, _) => action();
        return button;
    }
}
