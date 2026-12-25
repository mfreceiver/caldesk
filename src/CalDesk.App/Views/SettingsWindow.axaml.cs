using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CalDesk.App.ViewModels;

namespace CalDesk.App.Views;

/// <summary>The settings window: account, collections (calendars and todo lists), defaults and
/// display. Its height is limited to the screen by <see cref="Windowing.DialogBounds"/> before it
/// is shown (App.ShowDialogAsync), the content scrolls and the button bar stays visible. Cannot
/// be closed while an operation is running; closing through the button/Escape with unsaved
/// changes asks for confirmation through the view model's confirm callback.</summary>
public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        Closing += (_, e) =>
        {
            if (DataContext is SettingsViewModel { IsBusy: true })
                e.Cancel = true;
        };
    }

    private void OnPasswordChanged(object? sender, TextChangedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm && sender is TextBox box)
            vm.Password = box.Text ?? string.Empty;
    }

    private void OnClose(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm && !vm.ConfirmDiscardChanges())
            return;
        Close();
    }

    /// <summary>§3.12 S3: clicking a swatch assigns its hex to the row's colour. Single-select: a
    /// second click on the selected swatch does not clear the colour. Works for both calendar
    /// rows and todo-list rows while keeping the swatch DataContext bound to the hex string
    /// (existing UI tests and tooltips depend on that).</summary>
    private void OnPickColor(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: string hex } swatch)
            return;

        if (FindAncestorDataContext<SettingsViewModel.CalendarRow>(swatch) is { } calendar)
        {
            calendar.Color = hex;
            return;
        }

        if (FindAncestorDataContext<SettingsViewModel.TodoListRow>(swatch) is { } todo)
            todo.Color = hex;
    }

    private static T? FindAncestorDataContext<T>(Visual visual) where T : class
    {
        foreach (var ancestor in visual.GetVisualAncestors())
        {
            if (ancestor is Control { DataContext: T row })
                return row;
        }

        return null;
    }
}
