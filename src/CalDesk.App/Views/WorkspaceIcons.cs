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
    public const string Sync = "M13.5 6A5.8 5.8 0 0 0 2.5 6 M13.5 2.5V6H10 M2.5 10A5.8 5.8 0 0 0 13.5 10 M2.5 13.5V10H6";
    public const string Minimize = "M3.5 8.2L12.5 8.21";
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
