using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CalDesk.App.ViewModels;
using CalDesk.App.Windowing;

namespace CalDesk.App.Views;

public partial class MonthWindow : Window, ICalendarWindow
{
    /// <summary>Whitespace between the content and the window's outer edge, the same on every
    /// side once the native frame insets are subtracted (see <see cref="WindowFrameInsets"/>):
    /// the old drawn 1 px border plus the 12 px padding.</summary>
    private static readonly Thickness BasePadding = new(13);

    private Thickness? _lastValidFrameInsets;
    private bool _isPositionLocked;

    /// <summary>The month view model, i.e. the DataContext as the window was opened with it.</summary>
    public MonthViewModel ViewModel =>
        DataContext as MonthViewModel ?? throw new InvalidOperationException($"{nameof(MonthWindow)} needs a {nameof(MonthViewModel)} as its DataContext.");

    /// <summary>When true (settings lock), the window ignores drag gestures (design FR-603); the
    /// drag areas then explain why in their tooltip.</summary>
    public bool IsPositionLocked
    {
        get => _isPositionLocked;
        set
        {
            if (_isPositionLocked == value)
                return;

            _isPositionLocked = value;
            UpdateLockHint();
        }
    }

    /// <summary>What a drag gesture asks for: the native move loop, unless a test substitutes a
    /// recorder (under the headless platform the move loop is a no-op).</summary>
    internal Action<PointerPressedEventArgs> MoveDragRequested { get; set; }

    /// <summary>The title strip and the header band in screen pixels, buttons excluded: what a
    /// press can drag (<see cref="WindowDrag.ScreenRects"/>).</summary>
    public IReadOnlyList<PixelRect> DragAreas => WindowDrag.ScreenRects(this, TitleStrip, HeaderBand);

    /// <summary>Raised when the user clicks the "周" button to switch back to the week window.</summary>
    public event Action? WeekRequested;

    /// <summary>Builds the window from its XAML; the view model arrives through DataContext. Public
    /// and parameterless so the XAML runtime loader and the previewer can reach the view.</summary>
    public MonthWindow()
    {
        InitializeComponent();
        ConfigureGadgetChrome();
        MoveDragRequested = BeginMoveDrag;
        Opened += (_, _) =>
        {
            // The row limits first, so the layout ApplyEvenPadding runs at its end covers them too.
            ComputeBottomLimits();
            ApplyEvenPadding();
        };

        // The native frame exists from the first show on, and changes with the scaling. A DPI
        // change is reported before the platform applies the new frame, so the insets are
        // measured once that has happened.
        ScalingChanged += (_, _) => Dispatcher.UIThread.Post(ApplyEvenPadding, DispatcherPriority.Loaded);

        // Font-size changes reach the window without a settings window: App.ApplyFontSize raises the
        // event once the new dictionary is in place.
        if (Application.Current is App app)
        {
            app.FontSizeChanged += OnFontSizeChanged;
            Closed += (_, _) => app.FontSizeChanged -= OnFontSizeChanged;
        }
    }

    public MonthWindow(MonthViewModel vm) : this()
    {
        DataContext = vm;
        vm.PropertyChanged += OnViewModelChanged;
        Closed += (_, _) => vm.PropertyChanged -= OnViewModelChanged;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MonthViewModel.Month) && ViewModel.Month is not null)
            ComputeBottomLimits();
    }

    private void OnFontSizeChanged(object? sender, EventArgs e) => ComputeBottomLimits();

    private void OnBackToWeek(object? sender, RoutedEventArgs e) => WeekRequested?.Invoke();

    private void ConfigureGadgetChrome() => CalendarGadgetChrome.Configure(this);

    private void ApplyEvenPadding() =>
        CalendarGadgetChrome.ApplyEvenPadding(this, BasePadding, ref _lastValidFrameInsets, RootBorder, TitleStrip);

    private void OnHeaderPressed(object? sender, PointerPressedEventArgs e) =>
        CalendarGadgetChrome.HandleHeaderPressed(sender, e, IsPositionLocked, MoveDragRequested);

    private void UpdateLockHint() =>
        CalendarGadgetChrome.UpdateLockHint(_isPositionLocked, TitleStrip, HeaderBand);

    private void OnResizeGrip(object? sender, PointerPressedEventArgs e) =>
        CalendarGadgetChrome.HandleResizeGrip(this, sender, e);

    /// <summary>
    /// M3 / §3.16: recompute month-grid and detail-panel min/max heights from the active font-size tier.
    /// Public so the limits can be re-run after S/M/L changes (App.ApplyFontSize raises FontSizeChanged).
    /// </summary>
    public void ComputeBottomLimits()
    {
        double body = FontSizeResource("FontBody");
        double monthCell = FontSizeResource("FontMonthCell");
        double small = FontSizeResource("FontSmall");
        double headerFs = FontSizeResource("FontHeader");

        double cellRow = Math.Ceiling(monthCell * 1.35) + 2;
        double cellMin = Math.Ceiling(small * 1.3) + 3 * cellRow + 6;
        int weekCount = ViewModel.Month?.Weeks.Count ?? 6;
        double gridMin = weekCount * cellMin;                  // Row2.MinHeight = weekCount (5 or 6) × cell

        double detailRow = Math.Ceiling(body * 1.35) + 6;
        double detailHdr = Math.Ceiling(body * 1.3) + 10;
        double detailMin = detailHdr + 3 * detailRow;          // 底部 3 行
        double detailMax = detailHdr + 5 * detailRow;          // 双栏底部 5 行封顶（最多 10 项）

        RootGrid.RowDefinitions[2].MinHeight = gridMin;
        RootGrid.RowDefinitions[4].MinHeight = detailMin;
        RootGrid.RowDefinitions[4].MaxHeight = detailMax;

        double chrome = 24 + (Math.Ceiling(headerFs * 1.3) + 20) + (Math.Ceiling(small * 1.3) + 8) + 10
                        + (Math.Ceiling(small * 1.3) + 18);
        MinHeight = chrome + gridMin + detailMin;              // ≈600 @ S
    }

    /// <summary>A font-size key as the window resolves it (the active S/M/L dictionary).</summary>
    private double FontSizeResource(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is double size ? size : 13;

    protected override void OnKeyDown(Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.T && e.KeyModifiers == (Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Shift))
        {
            (Application.Current as App)?.OpenNewTodo();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    private void OnTodos(object? sender, RoutedEventArgs e) => (Application.Current as App)?.OpenTodos();
}
