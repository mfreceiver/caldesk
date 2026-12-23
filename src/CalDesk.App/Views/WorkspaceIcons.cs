using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Path = Avalonia.Controls.Shapes.Path;

namespace CalDesk.App.Views;

internal static class WorkspaceIcons
{
    public const string Unlocked = "M6 10V7a5 5 0 0 1 10 0 M4 10H18V21H4Z M11 14V17";
    public const string Locked = "M6 10V7a5 5 0 0 1 10 0V10 M4 10H18V21H4Z M11 14V17";
    public const string Normal = "M3 4H21V20H3Z M3 9H21";
    public const string Desktop = "M2 3H22V17H2Z M12 17V21 M7 21H17";
    public const string Pin = "M14 2L22 10 M15 3L8 9H4L15 20V16L21 9 M10 14L3 21";
    public const string Settings = "M10 2H14L15 5L17 6L20 5L22 9L20 11V13L22 15L20 19L17 18L15 19L14 22H10L9 19L7 18L4 19L2 15L4 13V11L2 9L4 5L7 6L9 5Z M16 12A4 4 0 1 1 8 12A4 4 0 1 1 16 12Z";
    public const string Minimize = "M4 12H20V12.1H4Z";
    public const string Maximize = "M4 4H20V20H4Z";
    public const string Restore = "M4 8H16V20H4Z M8 8V4H20V16H16";
    public const string Close = "M5 5L19 19 M19 5L5 19";
    public const string Expand = "M4 11V4H11 M13 20H20V13 M4 4L10 10 M14 14L20 20";
    public const string Collapse = "M4 10H10V4 M14 20V14H20 M4 4L10 10 M14 14L20 20";
    public const string LeftPane = "M2 4H22V20H2Z M9 4V20";
    public const string RightPane = "M2 4H22V20H2Z M15 4V20";
    public const string Add = "M4 12H20 M12 4V20";

    public static void Set(Button button, string geometry, string name)
    {
        var path = new Path
        {
            Data = Geometry.Parse(geometry),
            Stretch = Stretch.Uniform,
            Width = 16,
            Height = geometry == Minimize ? 2 : 16,
            StrokeThickness = 1.5,
            StrokeLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        path.Bind(Path.StrokeProperty, button.GetObservable(Button.ForegroundProperty));
        button.Content = path;
        button.Width = 30;
        button.Padding = new Thickness(5);
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
    }
}
