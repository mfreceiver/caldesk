using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CalDesk.App.ViewModels;

namespace CalDesk.App.Views;

/// <summary>The settings window (design §7): account, calendars, desktop window, defaults and
/// display. Its height is limited to the screen by <see cref="Windowing.DialogBounds"/> before it
/// is shown (App.ShowDialogAsync), the content scrolls and the button bar stays visible. Cannot
/// be closed while an operation is running.</summary>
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

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    /// <summary>§3.12 S3: clicking a swatch assigns its hex to the row's colour. Single-select: a
    /// second click on the selected swatch does not clear the colour.</summary>
    private void OnPickColor(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: string hex } swatch)
            return;

        var row = FindAncestorDataContext<SettingsViewModel.CalendarRow>(swatch);
        if (row is not null)
            row.Color = hex;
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
