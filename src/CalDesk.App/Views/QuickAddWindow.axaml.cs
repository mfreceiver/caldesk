using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CalDesk.App.ViewModels;
using CalDesk.App.Windowing;

namespace CalDesk.App.Views;

/// <summary>The quick-add / edit dialog (design §7): a title-less card that cannot be resized, sized
/// to its content. Enter saves (IsDefault), Ctrl+Enter saves from anywhere, Esc and × cancel,
/// unless a save is running or a task draft would be discarded.</summary>
public partial class QuickAddWindow : Window
{
    public static readonly Avalonia.Data.Converters.FuncValueConverter<CalDesk.Core.Models.CalendarInfo, Avalonia.Media.IBrush> ListColor =
        new(list => list == null ? Avalonia.Media.Brushes.Transparent : WorkspaceColor.ListMarker(list));

    private DateTime _lastStart = DateTime.Today;
    private DateTime _lastEnd = DateTime.Today;
    private QuickAddViewModel? _vm;

    /// <summary>What a drag gesture asks for: the native move loop, unless a test substitutes a
    /// recorder (under the headless platform the move loop is a no-op).</summary>
    internal Action<PointerPressedEventArgs> MoveDragRequested { get; set; }
    internal Func<bool> ConfirmDiscardTodo { get; set; } = () => false;

    public QuickAddWindow()
    {
        InitializeComponent();
        MoveDragRequested = BeginMoveDrag;

        // Light feedback when switching kinds, expanding more fields or surfacing an error.
        FieldsPanel.Transitions = new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(160) },
        };
        ErrorBanner.Transitions = new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(140) },
        };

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
            if (DataContext is not QuickAddViewModel vm)
                return;
            // A successful save/delete/convert closes directly, regardless of the kind at close time.
            if (vm.CloseAfterSave)
                return;
            if (vm.IsSaving || vm.IsBusy)
            {
                e.Cancel = true;
                return;
            }
            if (vm.IsTodo && !vm.TodoSaved
                && (!string.IsNullOrWhiteSpace(vm.Title) || !string.IsNullOrWhiteSpace(vm.Notes))
                && !ConfirmDiscardTodo())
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
            if (_vm != null) _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm = DataContext as QuickAddViewModel;
            if (_vm != null)
            {
                _vm.PropertyChanged += OnViewModelPropertyChanged;
                _lastStart = _vm.StartDate;
                _lastEnd = _vm.EndDate;
            }
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (DataContext is not QuickAddViewModel vm) return;
        switch (e.PropertyName)
        {
            case nameof(QuickAddViewModel.IsTodo):
                Flash(FieldsPanel);
                break;
            case nameof(QuickAddViewModel.HasAdvanced):
                Flash(FieldsPanel);
                break;
            case nameof(QuickAddViewModel.Error) when vm.HasError:
                ErrorBanner.Opacity = 0.25;
                Dispatcher.UIThread.Post(() => ErrorBanner.Opacity = 1, DispatcherPriority.Background);
                Dispatcher.UIThread.Post(() => FocusErrorField(vm), DispatcherPriority.Background);
                break;
        }
    }

    private static void Flash(Control target)
    {
        target.Opacity = 0.45;
        Dispatcher.UIThread.Post(() => target.Opacity = 1, DispatcherPriority.Background);
    }

    private void FocusErrorField(QuickAddViewModel vm)
    {
        if (vm.IsTodo)
        {
            if (string.IsNullOrWhiteSpace(vm.Title))
            {
                TitleBox.Focus();
                TitleBox.SelectAll();
            }
            else if (vm.SelectedTodoList is null && TodoListCombo.IsEffectivelyVisible)
                TodoListCombo.Focus();
            else
                TitleBox.Focus();
            return;
        }

        if (vm.StartTimeInvalid && StartTimeBox.IsEffectivelyVisible) { StartTimeBox.Focus(); return; }
        if (vm.EndTimeInvalid)
        {
            if (EndTimeBox.IsEffectivelyVisible) EndTimeBox.Focus();
            else EndPicker.Focus();
            return;
        }
        if (vm.RangeInvalid) { EndPicker.Focus(); return; }
        if (vm.SelectedCalendar is null && CalendarCombo.IsEffectivelyVisible) { CalendarCombo.Focus(); return; }
        if (string.IsNullOrWhiteSpace(vm.Title)) TitleBox.Focus();
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not QuickAddViewModel vm || vm.IsSaving) return;
        if (e.Key == Key.Enter && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            e.Handled = true;
            if (vm.SaveCommand.CanExecute(null)) vm.SaveCommand.Execute(null);
            else vm.ReportCannotSave();
            return;
        }
        if (e.Key != Key.Escape || !vm.IsTodo
            || (string.IsNullOrWhiteSpace(vm.Title) && string.IsNullOrWhiteSpace(vm.Notes)))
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

    private void OnEventKind(object? sender, RoutedEventArgs e) { if (DataContext is QuickAddViewModel { IsSaving: false } vm) vm.IsTodo = false; }
    private void OnTodoKind(object? sender, RoutedEventArgs e) { if (DataContext is QuickAddViewModel { IsSaving: false } vm) vm.IsTodo = true; }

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
        if (DataContext is QuickAddViewModel vm && (vm.IsBusy || vm.IsSaving))
            return;
        Close();
    }
}
