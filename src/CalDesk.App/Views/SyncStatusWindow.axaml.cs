using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace CalDesk.App.Views;

/// <summary>Sync status and conflicts (design §7): one window, the <see cref="Services.SyncRunner"/>
/// as its DataContext; each conflict is resolved explicitly with the local or the remote version.</summary>
public partial class SyncStatusWindow : Window
{
    public SyncStatusWindow() => InitializeComponent();

    /// <summary>The bottom 关闭 button. <c>IsCancel</c> alone only binds the Escape key in Avalonia 12
    /// and does nothing on a click (v0.4.1), so the button closes the window itself.</summary>
    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
