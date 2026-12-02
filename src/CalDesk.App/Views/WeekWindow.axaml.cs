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

    /// <summary>
    /// Borderless and resizable (design FR-601): only the native thin border, which gives the eight
    /// resize edges and lets DWM draw the shadow; the content fills the window, there is no title
    /// bar, no taskbar button, and the surface is opaque.
    /// </summary>
    private void ConfigureGadgetChrome()
    {
        WindowDecorations = WindowDecorations.BorderOnly;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 0;
        CanResize = true;
        ShowInTaskbar = false;
        TransparencyLevelHint = [WindowTransparencyLevel.None];
    }

    /// <summary>
    /// Writes the whitespace of the surface: the base minus the native frame insets, so the content
    /// lies as far from the window's outer edge on every side. The top whitespace is the title
    /// strip, stretched over the side padding so it spans the whole width.
    /// </summary>
    /// <remarks>
    /// The layout is run to completion at the end (<see cref="Layoutable.UpdateLayout"/> is public
    /// in 12.2): the strip and the band are the drag areas, and whoever reads their bounds right
    /// after this (the coordinator's clamp, queued at Loaded priority by its own Opened and
    /// ScalingChanged handlers, which run after this window's) must find them where the new
    /// padding puts them, not where the old one did. The layout manager schedules its own pass
    /// too, but when that runs is not promised.
    /// </remarks>
    private void ApplyEvenPadding()
    {
        var insets = WindowFrameInsets.Measure(this, ref _lastValidFrameInsets);
        var padding = WindowFrameInsets.PaddingFor(BasePadding, insets);
        RootBorder.Padding = new Thickness(padding.Left, 0, padding.Right, padding.Bottom);
        TitleStrip.Height = padding.Top;
        TitleStrip.Margin = new Thickness(-padding.Left, 0, -padding.Right, 0);
        UpdateLayout();
    }

    /// <summary>
    /// The title strip and the header band are the drag areas. A locked window stays put. Buttons
    /// consume their own presses, so a press that arrives here is on free space, not on a control;
    /// the one exception is the disabled active 周 / 月 segment, whose press nothing consumes and
    /// the hit test reports as free space, so it is recognised by its position. A press is consumed
    /// in turn, so nothing above reacts to a drag that is on its way.
    /// </summary>
    private void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsPositionLocked || e.Handled || WindowDrag.LandedOnAButton(e, sender as Visual))
            return;

        if (e.GetCurrentPoint(sender as Visual).Properties.IsLeftButtonPressed)
        {
            MoveDragRequested(e);
            e.Handled = true;
        }
    }

    private void UpdateLockHint()
    {
        var hint = _isPositionLocked ? WindowDrag.LockedHint : null;
        ToolTip.SetTip(TitleStrip, hint);
        ToolTip.SetTip(HeaderBand, hint);
    }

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

    private void OnResizeGrip(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(sender as Visual).Properties.IsLeftButtonPressed)
        {
            BeginResizeDrag(WindowEdge.SouthEast, e);
        }
    }
}
