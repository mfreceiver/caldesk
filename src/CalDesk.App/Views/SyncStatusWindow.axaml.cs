using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CalDesk.App.Services;

namespace CalDesk.App.Views;

/// <summary>Sync status and conflicts (design §7): one window, the <see cref="SyncRunner"/>
/// as its DataContext; each conflict is resolved explicitly with the local or the remote version.</summary>
public partial class SyncStatusWindow : Window
{
    private SyncRunner? _runner;

    public SyncStatusWindow() => InitializeComponent();

    /// <summary>Adapts to the amount of content while a runner is attached: compact when there
    /// is only the status summary, growing (up to MaxHeight) when conflicts are listed.</summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_runner is not null)
            _runner.PropertyChanged -= OnRunnerPropertyChanged;

        _runner = DataContext as SyncRunner;
        if (_runner is not null)
        {
            _runner.PropertyChanged += OnRunnerPropertyChanged;
            SizeToContent = SizeToContent.Height;
            Height = double.NaN;
        }
        else
        {
            SizeToContent = SizeToContent.Manual;
            Height = 400;
        }

        UpdateEmptyState();
    }

    private void OnRunnerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SyncRunner.Conflicts) or nameof(SyncRunner.Severity))
            UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        EmptyStateCard.IsVisible = _runner is not null
            && _runner.Conflicts.Count == 0
            && _runner.Severity is SyncSeverity.Idle or SyncSeverity.Syncing;
    }

    /// <summary>The bottom 关闭 button. <c>IsCancel</c> alone only binds the Escape key in Avalonia 12
    /// and does nothing on a click (v0.4.1), so the button closes the window itself.</summary>
    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
