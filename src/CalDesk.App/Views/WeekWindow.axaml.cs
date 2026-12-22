using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CalDesk.App.ViewModels;
using CalDesk.App.Windowing;
using CalDesk.Core.Models;

namespace CalDesk.App.Views;

public partial class WeekWindow : Window, ICalendarWindow
{
    /// <summary>Whitespace between the content and the window's outer edge, the same on every
    /// side once the native frame insets are subtracted (see <see cref="WindowFrameInsets"/>):
    /// the old drawn 1 px border plus the 14 px padding.</summary>
    private static readonly Thickness BasePadding = new(15);

    private Thickness? _lastValidFrameInsets;
    private bool _isPositionLocked;

    /// <summary>The week view model, i.e. the DataContext as the window was opened with it.</summary>
    public WeekViewModel ViewModel =>
        DataContext as WeekViewModel ?? throw new InvalidOperationException($"{nameof(WeekWindow)} needs a {nameof(WeekViewModel)} as its DataContext.");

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

    /// <summary>Raised when the user clicks the "月" segment to open the month view.</summary>
    public event Action? MonthRequested;

    /// <summary>Builds the window from its XAML; the view model arrives through DataContext. Public
    /// and parameterless so the XAML runtime loader and the previewer can reach the view.</summary>
    public WeekWindow()
    {
        InitializeComponent();
        ConfigureGadgetChrome();
        MoveDragRequested = BeginMoveDrag;

        // The native frame exists from the first show on, and changes with the scaling. A DPI
        // change is reported before the platform applies the new frame, so the insets are
        // measured once that has happened.
        Opened += (_, _) => ApplyEvenPadding();
        ScalingChanged += (_, _) => Dispatcher.UIThread.Post(ApplyEvenPadding, DispatcherPriority.Loaded);
    }

    public WeekWindow(WeekViewModel vm) : this() => DataContext = vm;

    private void ConfigureGadgetChrome() => CalendarGadgetChrome.Configure(this);

    /// <summary>
    /// Writes the whitespace of the surface: the base minus the native frame insets, so the content
    /// lies as far from the window's outer edge on every side. The top whitespace is the title
    /// strip, stretched over the side padding so it spans the whole width.
    /// </summary>
    private void ApplyEvenPadding() =>
        CalendarGadgetChrome.ApplyEvenPadding(this, BasePadding, ref _lastValidFrameInsets, RootBorder, TitleStrip);

    /// <summary>
    /// The title strip and the header band are the drag areas. A locked window stays put.
    /// </summary>
    private void OnHeaderPressed(object? sender, PointerPressedEventArgs e) =>
        CalendarGadgetChrome.HandleHeaderPressed(sender, e, IsPositionLocked, MoveDragRequested);

    private void UpdateLockHint() =>
        CalendarGadgetChrome.UpdateLockHint(_isPositionLocked, TitleStrip, HeaderBand);

    private void OnMonth(object? sender, RoutedEventArgs e) => MonthRequested?.Invoke();

    private void OnDayDoubleAdd(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount >= 2
            && e.GetCurrentPoint(sender as Visual).Properties.IsLeftButtonPressed
            && sender is Control { DataContext: WeekDay day })
        {
            ViewModel.AddNewCommand.Execute(day.Date);
            e.Handled = true;
        }
    }

    /// <summary>Avalonia leaves ContextMenu.PlacementTarget unset when a control opens its menu (it
    /// only targets the popup), so the row names itself. The shared menu then reads the owner's
    /// delete command (Tag) and the event id (DataContext) back from PlacementTarget (§5: popups
    /// are handed the target and the owning command explicitly, they never look for the window).</summary>
    private void OnEventRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control row && row.ContextMenu is ContextMenu menu)
            menu.PlacementTarget = row;
    }

    private void OnResizeGrip(object? sender, PointerPressedEventArgs e) =>
        CalendarGadgetChrome.HandleResizeGrip(this, sender, e);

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
