using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Path = Avalonia.Controls.Shapes.Path;

namespace CalDesk.App.Views;

/// <summary>Unified 16×16 geometric vector icon system (1.4 DIP stroke, round caps and joins).</summary>
internal static class WorkspaceIcons
{
    public const string Unlocked = "M5.5 7V5a2.5 2.5 0 0 1 4.8 -0.95 M4.5 7H11.5A1.5 1.5 0 0 1 13 8.5V12A1.5 1.5 0 0 1 11.5 13.5H4.5A1.5 1.5 0 0 1 3 12V8.5A1.5 1.5 0 0 1 4.5 7Z M8 9.5V11.2";
    public const string Locked = "M5.5 7V5a2.5 2.5 0 0 1 5 0V7 M4.5 7H11.5A1.5 1.5 0 0 1 13 8.5V12A1.5 1.5 0 0 1 11.5 13.5H4.5A1.5 1.5 0 0 1 3 12V8.5A1.5 1.5 0 0 1 4.5 7Z M8 9.5V11.2";
    public const string Normal = "M3.5 3H12.5A1.5 1.5 0 0 1 14 4.5V11.5A1.5 1.5 0 0 1 12.5 13H3.5A1.5 1.5 0 0 1 2 11.5V4.5A1.5 1.5 0 0 1 3.5 3Z M2 6.2H14";
    public const string Desktop = "M3.5 2.75H12.5A1.5 1.5 0 0 1 14 4.25V9.75A1.5 1.5 0 0 1 12.5 11.25H3.5A1.5 1.5 0 0 1 2 9.75V4.25A1.5 1.5 0 0 1 3.5 2.75Z M8 11.25V13.5 M5.5 13.5H10.5";
    public const string Pin = "M9.5 2.5L13.5 6.5 M10.4 3.4L7.4 6.4L4.7 6.7L9.3 11.3L9.6 8.6L12.6 5.6 M7.0 9.0L2.8 13.2";
    public const string Settings = "M6.88 3.80L7.01 2.23L8.99 2.23L9.12 3.80L11.08 4.93L12.50 4.26L13.49 5.97L12.20 6.87L12.20 9.13L13.49 10.03L12.50 11.74L11.08 11.07L9.12 12.20L8.99 13.77L7.01 13.77L6.88 12.20L4.92 11.07L3.50 11.74L2.51 10.03L3.80 9.13L3.80 6.87L2.51 5.97L3.50 4.26L4.92 4.93Z M10.10 8.00A2.1 2.1 0 1 1 5.90 8.00A2.1 2.1 0 1 1 10.10 8.00Z";
    public const string Minimize = "M3.5 8.2L12.5 8.21";
    public const string Maximize = "M4.2 3H11.8A1.2 1.2 0 0 1 13 4.2V11.8A1.2 1.2 0 0 1 11.8 13H4.2A1.2 1.2 0 0 1 3 11.8V4.2A1.2 1.2 0 0 1 4.2 3Z";
    public const string Restore = "M4 5.5H10A1 1 0 0 1 11 6.5V12A1 1 0 0 1 10 13H4A1 1 0 0 1 3 12V6.5A1 1 0 0 1 4 5.5Z M5.5 5.5V4A1 1 0 0 1 6.5 3H12A1 1 0 0 1 13 4V9.5A1 1 0 0 1 12 10.5H11";
    public const string Close = "M3.8 3.8L12.2 12.2 M12.2 3.8L3.8 12.2";
    public const string Expand = "M3.5 7.2V3.5H7.2 M3.5 3.5L6.8 6.8 M12.5 8.8V12.5H8.8 M12.5 12.5L9.2 9.2";
    public const string Collapse = "M3.5 6.8H6.8V3.5 M6.8 6.8L3.2 3.2 M12.5 9.2H9.2V12.5 M9.2 9.2L12.8 12.8";
    public const string Add = "M8 3.2V12.8 M3.2 8H12.8";
    public const string Previous = "M10 3.5L5.5 8L10 12.5";
    public const string Next = "M6 3.5L10.5 8L6 12.5";

    public static void Set(Button button, string geometry, string name)
    {
        var path = new Path
        {
            Data = Geometry.Parse(geometry),
            Stretch = Stretch.None,
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            StrokeThickness = 1.4,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        path.Bind(Path.StrokeProperty, button.GetObservable(Button.ForegroundProperty));
        button.Content = path;
        button.Width = 28;
        button.Height = 28;
        button.Padding = new Thickness(0);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
    }
}
