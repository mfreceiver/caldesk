using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using CalDesk.App.Models;
using CalDesk.App.Windowing;
using Path = Avalonia.Controls.Shapes.Path;

namespace CalDesk.App.Views;

/// <summary>The single physical workspace window and its window-level controls.</summary>
internal sealed class WorkspaceWindow : Window, ICalendarWindow
{
    private const string BrandGlyph = "M3 3.5H11A1.5 1.5 0 0 1 12.5 5V11A1.5 1.5 0 0 1 11 12.5H3A1.5 1.5 0 0 1 1.5 11V5A1.5 1.5 0 0 1 3 3.5Z M1.5 6.4H12.5 M4.4 2V4.1 M9.6 2V4.1";
    private const string ResizeGripGlyph = "M12 4L4 12 M12 8.2L8.2 12";
    private static readonly IBrush CloseHoverBrush = new SolidColorBrush(Color.Parse("#C42B1C"));
    private static readonly IBrush ClosePressedBrush = new SolidColorBrush(Color.Parse("#A52316"));

    private readonly TextBlock _dragArea;
    private readonly Button _lock;
    private readonly Button _mode;
    private readonly Button _maximize;
    private readonly Button _sync;
    private bool _locked;
    private readonly Action _addEvent;
    private readonly Action _addTodo;
    private readonly Action _refresh;

    public WorkspaceWindow(WorkspaceView workspace, Action toggleLock, Action cycleMode, Action settings,
        Action syncStatus, Action maximize, Action hide, Action addEvent, Action addTodo, Action refresh)
    {
        _addEvent = addEvent;
        _addTodo = addTodo;
        _refresh = refresh;
        Title = "CalDesk";
        Width = 340;
        Height = 520;
        MinWidth = 320;
        MinHeight = 400;
        CalendarGadgetChrome.Configure(this);
        this.Bind(BackgroundProperty, this.GetResourceObservable("SurfaceBrush"));
        this.Bind(ForegroundProperty, this.GetResourceObservable("ForegroundBrush"));

        InstallChromeStyles();

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto"),
            MinHeight = 36
        };

        var titleHost = new Grid { VerticalAlignment = VerticalAlignment.Stretch };
        titleHost.Children.Add(CreateBrandMark());

        _dragArea = new TextBlock
        {
            Text = "CalDesk",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            LetterSpacing = 0.25,
            LineHeight = 18,
            MinHeight = 36,
            Background = Brushes.Transparent,
            Padding = new Thickness(30, 9, 6, 9),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(_dragArea, "WorkspaceDragArea");
        AutomationProperties.SetName(_dragArea, "拖动窗口");
        _dragArea.PointerPressed += (_, e) => CalendarGadgetChrome.HandleHeaderPressed(_dragArea, e, IsPositionLocked, BeginMoveDrag);
        titleHost.Children.Add(_dragArea);
        toolbar.Children.Add(titleHost);

        _lock = AddButton(toolbar, 1, WorkspaceIcons.Unlocked, "WorkspaceLock", "锁定位置", toggleLock);
        _mode = AddButton(toolbar, 2, WorkspaceIcons.Normal, "WorkspaceMode", "窗口模式", cycleMode);
        AddButton(toolbar, 3, WorkspaceIcons.Settings, "WorkspaceSettings", "设置", settings);

        var formToggle = workspace.FormToggle;
        StyleChromeButton(formToggle);
        Grid.SetColumn(formToggle, 4);
        toolbar.Children.Add(formToggle);

        var divider = new Border
        {
            Width = 1,
            Height = 14,
            Margin = new Thickness(4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.85
        };
        divider.Bind(Border.BackgroundProperty, divider.GetResourceObservable("BorderBrush"));
        Grid.SetColumn(divider, 5);
        toolbar.Children.Add(divider);

        AddButton(toolbar, 6, WorkspaceIcons.Minimize, "WorkspaceMinimize", "最小化", () =>
        {
            ShowInTaskbar = true;
            WindowState = WindowState.Minimized;
        });
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) ShowInTaskbar = WindowState == WindowState.Minimized;
        };
        _maximize = AddButton(toolbar, 7, WorkspaceIcons.Maximize, "WorkspaceMaximize", "最大化", maximize);
        var close = AddButton(toolbar, 8, WorkspaceIcons.Close, "WorkspaceHide", "隐藏窗口", hide);
        close.Classes.Add("danger");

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

        _sync = new Button
        {
            FontSize = 11.5,
            Padding = new Thickness(7, 2),
            MinHeight = 22,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        _sync.Bind(ThemeProperty, _sync.GetResourceObservable("GhostButton"));
        _sync.Classes.Add("chrome");
        AutomationProperties.SetAutomationId(_sync, "WorkspaceSyncStatus");
        _sync.Click += (_, _) => syncStatus();
        SetSyncStatus("未同步");

        var footer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            MinHeight = 26,
            Padding = new Thickness(5, 1, 20, 1),
            Child = _sync
        };
        footer.Bind(Border.BackgroundProperty, footer.GetResourceObservable("HeaderBrush"));
        footer.Bind(Border.BorderBrushProperty, footer.GetResourceObservable("BorderBrush"));
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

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

        var activeStyle = new Style(x => x.OfType<Button>().Class("chrome").Class("active"));
        activeStyle.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension("AccentTextBrush")));
        Styles.Add(activeStyle);

        var hoverStyle = new Style(x => x.OfType<Button>().Class("chrome").Class(":pointerover"));
        hoverStyle.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension("ForegroundBrush")));
        Styles.Add(hoverStyle);

        var activeHoverStyle = new Style(x => x.OfType<Button>().Class("chrome").Class("active").Class(":pointerover"));
        activeHoverStyle.Setters.Add(new Setter(ForegroundProperty, new DynamicResourceExtension("AccentTextBrush")));
        Styles.Add(activeHoverStyle);

        var dangerHoverStyle = new Style(x => x.OfType<Button>().Class("chrome").Class("danger").Class(":pointerover"));
        dangerHoverStyle.Setters.Add(new Setter(BackgroundProperty, CloseHoverBrush));
        dangerHoverStyle.Setters.Add(new Setter(ForegroundProperty, Brushes.White));
        Styles.Add(dangerHoverStyle);

        var dangerPressedStyle = new Style(x => x.OfType<Button>().Class("chrome").Class("danger").Class(":pressed"));
        dangerPressedStyle.Setters.Add(new Setter(BackgroundProperty, ClosePressedBrush));
        dangerPressedStyle.Setters.Add(new Setter(ForegroundProperty, Brushes.White));
        Styles.Add(dangerPressedStyle);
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
        else if (!e.Handled && e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.None)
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

    private static Button AddButton(Grid grid, int column, string geometry, string id, string name, Action action)
    {
        var button = new Button();
        StyleChromeButton(button);
        AutomationProperties.SetAutomationId(button, id);
        WorkspaceIcons.Set(button, geometry, name);
        button.Click += (_, _) => action();
        Grid.SetColumn(button, column);
        grid.Children.Add(button);
        return button;
    }

    public bool IsPositionLocked
    {
        get => _locked;
        set
        {
            _locked = value;
            _lock.Classes.Set("active", value);
            WorkspaceIcons.Set(_lock, value ? WorkspaceIcons.Locked : WorkspaceIcons.Unlocked, value ? "解锁位置" : "锁定位置");
            ToolTip.SetTip(_dragArea, value ? WindowDrag.LockedHint : null);
        }
    }

    public IReadOnlyList<PixelRect> DragAreas => WindowDrag.ScreenRects(this, _dragArea);

    public void SetSyncStatus(string status)
    {
        _sync.Content = status;
        AutomationProperties.SetName(_sync, $"同步状态：{status}");
    }

    public void UpdateChrome(bool compact, WindowMode mode)
    {
        _maximize.IsVisible = !compact;
        var maximized = WindowState == WindowState.Maximized;
        WorkspaceIcons.Set(_maximize, maximized ? WorkspaceIcons.Restore : WorkspaceIcons.Maximize, maximized ? "还原" : "最大化");
        var (icon, name) = mode switch
        {
            WindowMode.Desktop => (WorkspaceIcons.Desktop, "桌面"),
            WindowMode.Topmost => (WorkspaceIcons.Pin, "置顶"),
            _ => (WorkspaceIcons.Normal, "普通")
        };
        _mode.Classes.Set("active", mode == WindowMode.Topmost);
        WorkspaceIcons.Set(_mode, icon, $"窗口模式：{name}（点击切换）");
    }
}
