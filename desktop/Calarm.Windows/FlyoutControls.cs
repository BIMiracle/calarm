using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Calarm.Windows;

internal static class FlyoutControls
{
    public static SolidColorBrush Color(int rgb, byte alpha = 255) =>
        new(ColorHelper.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    public static TextBlock Label(string value, double size = 13, bool bold = false, int lines = 1) => new()
    {
        Text = value, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        MaxLines = lines, TextWrapping = lines == 1 ? TextWrapping.NoWrap : TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
    };

    public static Button Tool(string name, string glyph, Action action)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            Width = 30, Height = 30, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
            BorderThickness = new Thickness(0), Background = Color(0, 0), CornerRadius = new CornerRadius(7)
        };
        button.Click += (_, _) => action();
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        return button;
    }

    public static Button Link(string text, Action action)
    {
        var button = new Button { Content = text, FontSize = 12, Padding = new Thickness(9, 3, 9, 4),
            MinHeight = 28, CornerRadius = new CornerRadius(7) };
        button.Click += (_, _) => action();
        return button;
    }

    public static Grid Pair(FrameworkElement leading, FrameworkElement trailing)
    {
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(trailing, 1);
        row.Children.Add(leading);
        row.Children.Add(trailing);
        return row;
    }
}
