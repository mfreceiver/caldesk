using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CalDesk.App.ViewModels;
using CalDesk.App.Windowing;

namespace CalDesk.App.Views;

/// <summary>The quick-add / edit dialog (design §7): a title-less card that cannot be resized, sized
/// to its content. Enter saves (IsDefault), Esc and × cancel, unless a save is running.</summary>
public partial class QuickAddWindow : Window
{
    public static readonly Avalonia.Data.Converters.FuncValueConverter<CalDesk.Core.Models.CalendarInfo, Avalonia.Media.IBrush> ListColor =
        new(list => list == null ? Avalonia.Media.Brushes.Transparent : WorkspaceColor.ListMarker(list));

    private DateTime _lastStart = DateTime.Today;
    private DateTime _lastEnd = DateTime.Today;

    /// <summary>What a drag gesture asks for: the native move loop, unless a test substitutes a
    /// recorder (under the headless platform the move loop is a no-op).</summary>
    internal Action<PointerPressedEventArgs> MoveDragRequested { get; set; }
    internal Func<bool> ConfirmDiscardTodo { get; set; } = () => false;

    public QuickAddWindow()
    {
        InitializeComponent();
        MoveDragRequested = BeginMoveDrag;

        // Typing the fourth digit of the start time moves on to the end time (design D2). The end
        // box needs no counterpart: its Enter bubbles to the window's default Save button.
        StartTimeBox.Completed += (_, _) =>
        {
            if (EndTimeBox.IsVisible)
                EndTimeBox.Focus();
        };

        // The same thin native border as the calendar windows (shadow and rounding come from DWM);
        // the title is drawn here, so the client area fills the window.
        WindowDecorations = WindowDecorations.BorderOnly;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 0;
        Win32Properties.SetWindowCornerPreference(this, Win32Properties.WindowCornerPreference.Round);

        Opened += OnOpened;
        AddHandler(KeyDownEvent, OnPreviewKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Closing += (_, e) =>
        {
            if (DataContext is QuickAddViewModel vm && (vm.IsBusy ||
                (vm.IsTodo && !vm.TodoSaved && !string.IsNullOrWhiteSpace(vm.Title) && !ConfirmDiscardTodo())))
                e.Cancel = true;
        };

        // A cleared date field gets its last valid date back instead of writing a default one.
        StartPicker.SelectedDateChanged += (_, _) =>
        {
            if (StartPicker.SelectedDate is { } date)
                _lastStart = date;
            else
                StartPicker.SelectedDate = _lastStart;
        };
        EndPicker.SelectedDateChanged += (_, _) =>
        {
            if (EndPicker.SelectedDate is { } date)
                _lastEnd = date;
            else
                EndPicker.SelectedDate = _lastEnd;
        };
        DataContextChanged += (_, _) =>
        {
            if (DataContext is QuickAddViewModel vm)
            {
                _lastStart = vm.StartDate;
                _lastEnd = vm.EndDate;
            }
        };
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || DataContext is not QuickAddViewModel { IsTodo: true } vm || string.IsNullOrWhiteSpace(vm.Title))
            return;
        if (TodoPicker.IsDropDownOpen)
        {
            TodoPicker.IsDropDownOpen = false;
            e.Handled = true;
            return;
        }
        e.Handled = true;
        Close();
    }

    private void OnEventKind(object? sender, RoutedEventArgs e) { if (DataContext is QuickAddViewModel vm) vm.IsTodo = false; }
    private void OnTodoKind(object? sender, RoutedEventArgs e) { if (DataContext is QuickAddViewModel vm) vm.IsTodo = true; }

    private void OnOpened(object? sender, EventArgs e)
    {
        // The title field is where typing starts: focus it and select the text of an edited event.
        TitleBox.Focus();
        TitleBox.SelectAll();
        DwmAppearance.ApplySystemChrome(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
    }

    /// <summary>The title row is the drag area (its transparent background makes the empty space
    /// hit-testable). The × button consumes its own press, so a press that arrives here is on free
    /// title space; it is consumed in turn, so nothing above reacts to a drag on its way.</summary>
    private void OnDrag(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled)
            return;

        if (e.GetCurrentPoint(sender as Visual).Properties.IsLeftButtonPressed)
        {
            MoveDragRequested(e);
            e.Handled = true;
        }
    }

    private void OnClose(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not QuickAddViewModel { IsBusy: true })
            Close();
    }
}
