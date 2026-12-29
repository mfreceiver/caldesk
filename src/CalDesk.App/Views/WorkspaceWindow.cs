using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using CalDesk.App.Windowing;
using Path = Avalonia.Controls.Shapes.Path;

namespace CalDesk.App.Views;

/// <summary>The single physical workspace window and its window-level controls.</summary>
internal sealed class WorkspaceWindow : Window
{
    private const string BrandGlyph = "M3 3.5H11A1.5 1.5 0 0 1 12.5 5V11A1.5 1.5 0 0 1 11 12.5H3A1.5 1.5 0 0 1 1.5 11V5A1.5 1.5 0 0 1 3 3.5Z M1.5 6.4H12.5 M4.4 2V4.1 M9.6 2V4.1";
    internal const double CompactWidth = 320;
    private const string ResizeGripGlyph = "M12 4L4 12 M12 8.2L8.2 12";
    private readonly TextBlock _dragArea;
    private readonly Button _minimize;
    private readonly Button _sync;
    private readonly Button _syncNow;
    private readonly Action _addEvent;
    private readonly Action _addTodo;
    private readonly Action _refresh;

    public WorkspaceWindow(WorkspaceView workspace,
        Action syncStatus, Action addEvent, Action addTodo, Action refresh)
    {
        _addEvent = addEvent;
        _addTodo = addTodo;
        _refresh = refresh;
        Title = "CalDesk";
        Width = CompactWidth;
        Height = 520;
        MinWidth = CompactWidth;
        MinHeight = 400;
        CalendarGadgetChrome.Configure(this);
        this.Bind(BackgroundProperty, this.GetResourceObservable("HeaderBrush"));
        this.Bind(ForegroundProperty, this.GetResourceObservable("ForegroundBrush"));

        this.Bind(FontFamilyProperty, this.GetResourceObservable("AppFont"));
        CanMaximize = false;
        InstallChromeStyles();

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
            MinHeight = 36
        };

        var titleHost = new Grid { VerticalAlignment = VerticalAlignment.Stretch };
        titleHost.Children.Add(CreateBrandMark());

        _dragArea = new TextBlock
        {
            Text = "CalDesk",
            FontWeight = FontWeight.SemiBold,
            LetterSpacing = 0.25,
            MinHeight = 36,
            Background = Brushes.Transparent,
            Padding = new Thickness(30, 9, 6, 9),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _dragArea.Bind(FontSizeProperty, _dragArea.GetResourceObservable("FontBase"));
        AutomationProperties.SetAutomationId(_dragArea, "WorkspaceDragArea");
        AutomationProperties.SetName(_dragArea, "拖动窗口");
        _dragArea.PointerPressed += (_, e) => CalendarGadgetChrome.HandleHeaderPressed(_dragArea, e, IsPositionLocked, BeginMoveDrag);
        titleHost.Children.Add(_dragArea);
        toolbar.Children.Add(titleHost);

        _sync = new Button
        {
            Padding = new Thickness(3, 2, 6, 2),
            MinHeight = 28,
            ContentTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((text, _) =>
                new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis }),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        _sync.Bind(FontSizeProperty, _sync.GetResourceObservable("FontBody"));
        _sync.Bind(ThemeProperty, _sync.GetResourceObservable("GhostButton"));
        _sync.Classes.Add("chrome");
        AutomationProperties.SetAutomationId(_sync, "WorkspaceSyncStatus");
        _sync.Click += (_, _) => syncStatus();
        _syncNow = ChromeButton(WorkspaceIcons.Sync, "WorkspaceSyncNow", "立即同步日程和待办 (F5)", _refresh);
        var statusBar = new DockPanel();
        DockPanel.SetDock(_syncNow, Dock.Left);
        statusBar.Children.Add(_syncNow);
        statusBar.Children.Add(_sync);
        statusBar.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(statusBar, 1);
        toolbar.Children.Add(statusBar);
        SetSyncStatus("未同步");

        var formToggle = workspace.FormToggle;
        StyleChromeButton(formToggle);
        Grid.SetColumn(formToggle, 2);
        toolbar.Children.Add(formToggle);

        _minimize = ChromeButton(WorkspaceIcons.Minimize, "WorkspaceMinimize", "最小化", () =>
        {
            ShowInTaskbar = true;
            WindowState = WindowState.Minimized;
        });
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) ShowInTaskbar = WindowState == WindowState.Minimized;
        };
        Grid.SetColumn(_minimize, 3);
        toolbar.Children.Add(_minimize);
        UpdateChrome(workspace.State.Compact);

        var titleBar = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 0, 5, 0),
            Child = toolbar
        };
        titleBar.Bind(Border.BackgroundProperty, titleBar.GetResourceObservable("HeaderBrush"));
        titleBar.Bind(Border.BorderBrushProperty, titleBar.GetResourceObservable("BorderBrush"));

        var root = new DockPanel();
        DockPanel.SetDock(titleBar, Dock.Top);
        root.Children.Add(titleBar);

        root.Children.Add(workspace);

        var surface = new Grid();
        surface.Children.Add(root);

        var gripLines = new Path
        {
            Data = Geometry.Parse(ResizeGripGlyph),
            Stretch = Stretch.None,
            Width = 14,
            Height = 14,
            StrokeThickness = 1.25,
            StrokeLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 3, 3),
            Opacity = 0.4,
            IsHitTestVisible = false
        };
        gripLines.Bind(Path.StrokeProperty, gripLines.GetResourceObservable("MutedForegroundBrush"));

        var grip = new Border
        {
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.BottomRightCorner),
            Child = gripLines
        };
        AutomationProperties.SetName(grip, "调整窗口大小");
        grip.PointerPressed += (_, e) => CalendarGadgetChrome.HandleResizeGrip(this, grip, e);
        surface.Children.Add(grip);

        Content = surface;
    }

    private void InstallChromeStyles()
    {
        var baseStyle = new Style(x => x.OfType<Button>().Class("chrome"));
        baseStyle.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension("MutedForegroundBrush")));
        Styles.Add(baseStyle);

        var hoverStyle = new Style(x => x.OfType<Button>().Class("chrome").Class(":pointerover"));
        hoverStyle.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension("ForegroundBrush")));
        Styles.Add(hoverStyle);

    }

    private static Control CreateBrandMark()
    {
        var frame = new Path
        {
            Data = Geometry.Parse(BrandGlyph),
            Stretch = Stretch.None,
            Width = 14,
            Height = 14,
            StrokeThickness = 1.3,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        frame.Bind(Path.StrokeProperty, frame.GetResourceObservable("AccentBrush"));

        var todayDot = new Ellipse
        {
            Width = 2.6,
            Height = 2.6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 3.1),
            IsHitTestVisible = false
        };
        todayDot.Bind(Shape.FillProperty, todayDot.GetResourceObservable("AccentBrush"));

        return new Grid
        {
            Width = 14,
            Height = 14,
            Margin = new Thickness(10, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Children = { frame, todayDot }
        };
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled && e.Key == Key.N && e.KeyModifiers == KeyModifiers.Control)
        { _addEvent(); e.Handled = true; }
        else if (!e.Handled && e.Key == Key.T && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        { _addTodo(); e.Handled = true; }
        else if (!e.Handled && e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.None && _syncNow.IsEnabled)
        { _refresh(); e.Handled = true; }
        base.OnKeyDown(e);
    }

    private static void StyleChromeButton(Button button)
    {
        button.Bind(ThemeProperty, button.GetResourceObservable("GhostButton"));
        button.Classes.Add("chrome");
        button.Width = button.Height = 28;
        button.MinWidth = button.MinHeight = 28;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(1, 0);
        button.VerticalAlignment = VerticalAlignment.Center;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
    }

    private static Button ChromeButton(string geometry, string id, string name, Action action)
    {
        var button = new Button();
        StyleChromeButton(button);
        AutomationProperties.SetAutomationId(button, id);
        WorkspaceIcons.Set(button, geometry, name);
        button.Click += (_, _) => action();
        return button;
    }

    public bool IsPositionLocked => false;

    public IReadOnlyList<PixelRect> DragAreas => WindowDrag.ScreenRects(this, _dragArea);

    public void SetSyncStatus(string status, bool syncing = false)
    {
        _syncNow.IsEnabled = !syncing;
        _sync.Content = status;
        ToolTip.SetTip(_sync, status);
        AutomationProperties.SetName(_sync, $"同步状态：{status}");
    }

    public void UpdateChrome(bool compact)
    {
        // Reserve the brand and a draggable region even at the minimum compact width.
        _sync.MaxWidth = compact ? 144 : 420;
        CanMinimize = _minimize.IsVisible = !compact;
    }
}
