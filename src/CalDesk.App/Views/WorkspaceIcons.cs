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
    public const double IconSize = 16;
    public const double StrokeThickness = 1.4;
    public const double ButtonSize = 28;

    // ── existing workspace / window chrome icons (names and geometry kept for compatibility) ──
    public const string Sync = "M13.5 6A5.8 5.8 0 0 0 2.5 6 M13.5 2.5V6H10 M2.5 10A5.8 5.8 0 0 0 13.5 10 M2.5 13.5V10H6";
    public const string Minimize = "M3.5 8.2L12.5 8.21";
    public const string Expand = "M3.5 7.2V3.5H7.2 M3.5 3.5L6.8 6.8 M12.5 8.8V12.5H8.8 M12.5 12.5L9.2 9.2";
    public const string Collapse = "M3.5 6.8H6.8V3.5 M6.8 6.8L3.2 3.2 M12.5 9.2H9.2V12.5 M9.2 9.2L12.8 12.8";
    public const string Add = "M8 3.2V12.8 M3.2 8H12.8";
    public const string Previous = "M10 3.5L5.5 8L10 12.5";
    public const string Next = "M6 3.5L10.5 8L6 12.5";

    // ── workspace navigation / actions (same 16×16 grid, same 1.4 stroke) ──
    public const string Calendar = "M3 4.8C3 4.03 3.63 3.4 4.4 3.4H11.6C12.37 3.4 13 4.03 13 4.8V12.2C13 12.97 12.37 13.6 11.6 13.6H4.4C3.63 13.6 3 12.97 3 12.2V4.8Z M3 6.8H13 M5.5 2.3V4.4 M10.5 2.3V4.4";
    public const string Todo = "M2.8 3.6H6.2V7H2.8Z M7.8 5.3H13.2 M2.8 9.6H6.2V13H2.8Z M7.8 11.3H13.2 M3.8 5.1L4.4 5.7L5.5 4.5";
    public const string List = "M5.8 4H13 M5.8 8H13 M5.8 12H13 M2.8 4H3.4 M2.8 8H3.4 M2.8 12H3.4";
    public const string Search = "M7.2 3.2A4 4 0 1 0 7.2 11.2A4 4 0 1 0 7.2 3.2 M10.2 10.2L13.2 13.2";
    public const string Filter = "M2.8 4H13.2 M4.8 8H11.2 M6.6 12H9.4";
    public const string Collections = "M2.8 4.6C2.8 3.94 3.34 3.4 4 3.4H6.4L7.8 4.8H12C12.66 4.8 13.2 5.34 13.2 6V11.6C13.2 12.26 12.66 12.8 12 12.8H4C3.34 12.8 2.8 12.26 2.8 11.6V4.6Z";
    public const string Refresh = "M12.8 8A4.8 4.8 0 1 1 11.2 4.5 M11.2 2.4V4.8H8.8";
    public const string Edit = "M10.8 2.8L13.2 5.2L5.6 12.8L2.8 13.2L3.2 10.4L10.8 2.8Z M9.4 4.2L11.8 6.6";
    public const string Delete = "M3.2 4.8H12.8 M6.2 4.8V3.2H9.8V4.8 M4.4 4.8L5 12.4C5.06 13.04 5.6 13.5 6.24 13.5H9.76C10.4 13.5 10.94 13.04 11 12.4L11.6 4.8 M6.7 7.2V11 M9.3 7.2V11";
    public const string Move = "M2.8 8H13.2 M10.2 5L13.2 8L10.2 11 M6.2 5L3.2 8L6.2 11";
    public const string Convert = "M3 5.8H10.6L8.2 3.4 M13 10.2H5.4L7.8 12.6";
    public const string Check = "M3.2 8.4L6.4 11.6L12.8 4.8";
    public const string ChevronDown = "M4 6.2L8 10.2L12 6.2";
    public const string ChevronUp = "M4 9.8L8 5.8L12 9.8";
    public const string ChevronRight = "M6.2 4L10.2 8L6.2 12";

    public static void Set(Button button, string geometry, string name,
        double strokeThickness = StrokeThickness, double buttonSize = ButtonSize)
    {
        var path = new Path
        {
            Data = Geometry.Parse(geometry),
            Stretch = Stretch.None,
            Width = IconSize,
            Height = IconSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            StrokeThickness = strokeThickness,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        path.Bind(Path.StrokeProperty, button.GetObservable(Button.ForegroundProperty));
        button.Content = path;
        button.Width = buttonSize;
        button.Height = buttonSize;
        button.Padding = new Thickness(0);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
    }
}
