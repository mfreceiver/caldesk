using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using CalDesk.App.Models;
using CalDesk.App.Windowing;

namespace CalDesk.App.Views;

/// <summary>The single physical workspace window and its window-level controls.</summary>
internal sealed class WorkspaceWindow : Window, ICalendarWindow
{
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
        var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto,Auto,Auto") };
        _dragArea = new TextBlock
        {
            Text = "CalDesk",
            MinHeight = 34,
            Background = Avalonia.Media.Brushes.Transparent,
            Padding = new Thickness(10, 6),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(_dragArea, "WorkspaceDragArea");
        AutomationProperties.SetName(_dragArea, "拖动窗口");
        _dragArea.PointerPressed += (_, e) => CalendarGadgetChrome.HandleHeaderPressed(_dragArea, e, IsPositionLocked, BeginMoveDrag);
        toolbar.Children.Add(_dragArea);
        _lock = AddButton(toolbar, 1, WorkspaceIcons.Unlocked, "WorkspaceLock", "锁定位置", toggleLock);
        _mode = AddButton(toolbar, 2, WorkspaceIcons.Normal, "WorkspaceMode", "窗口模式", cycleMode);
        AddButton(toolbar, 3, WorkspaceIcons.Settings, "WorkspaceSettings", "设置", settings);
        AddButton(toolbar, 4, WorkspaceIcons.Minimize, "WorkspaceMinimize", "最小化", () =>
        {
            ShowInTaskbar = true;
            WindowState = WindowState.Minimized;
        });
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) ShowInTaskbar = WindowState == WindowState.Minimized;
        };
        _maximize = AddButton(toolbar, 5, WorkspaceIcons.Maximize, "WorkspaceMaximize", "最大化", maximize);
        AddButton(toolbar, 6, WorkspaceIcons.Close, "WorkspaceHide", "隐藏窗口", hide);
        var root = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*") };
        _sync = new Button { Padding = new Thickness(8, 3) };
        _sync.Bind(ThemeProperty, _sync.GetResourceObservable("GhostButton"));
        AutomationProperties.SetAutomationId(_sync, "WorkspaceSyncStatus");
        _sync.Click += (_, _) => syncStatus();
        SetSyncStatus("未同步");
        footer.Children.Add(_sync);
        _sync.HorizontalAlignment = HorizontalAlignment.Left;
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(workspace);
        var surface = new Grid();
        surface.Children.Add(root);
        var grip = new Border
        {
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = Avalonia.Media.Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.BottomRightCorner),
        };
        AutomationProperties.SetName(grip, "调整窗口大小");
        grip.PointerPressed += (_, e) => CalendarGadgetChrome.HandleResizeGrip(this, grip, e);
        surface.Children.Add(grip);
        Content = surface;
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

    private static Button AddButton(Grid grid, int column, string geometry, string id, string name, Action action)
    {
        var button = new Button { Padding = new Thickness(4, 4), VerticalAlignment = VerticalAlignment.Center };
        button.Bind(ThemeProperty, button.GetResourceObservable("GhostButton"));
        button.MinHeight = button.MinWidth = 28;
        button.Margin = new Thickness(2, 0);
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
        set { _locked = value; WorkspaceIcons.Set(_lock, value ? WorkspaceIcons.Locked : WorkspaceIcons.Unlocked, value ? "解锁位置" : "锁定位置"); ToolTip.SetTip(_dragArea, value ? WindowDrag.LockedHint : null); }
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
        WorkspaceIcons.Set(_mode, icon, $"窗口模式：{name}（点击切换）");
    }
}
