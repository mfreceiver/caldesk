using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace CalDesk.App.Windowing;

/// <summary>An action that runs once after a quiet period, restarted by every trigger. Production
/// uses a dispatcher timer; the tests drive a manual one, so no real time passes.</summary>
internal interface IDebouncedAction : IDisposable
{
    void Trigger();
    void Cancel();
}

internal sealed class DispatcherDebouncedAction : IDebouncedAction
{
    private readonly DispatcherTimer _timer;
    private readonly Action _action;

    public DispatcherDebouncedAction(TimeSpan delay, Action action)
    {
        _action = action;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = delay };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            _action();
        };
    }

    public void Trigger()
    {
        _timer.Stop();
        _timer.Start();
    }

    public void Cancel() => _timer.Stop();

    public void Dispose() => _timer.Stop();
}

/// <summary>
/// Captures user geometry during the platform's move-or-size loop. A paused resize commits
/// its latest reported client size. Ending the drag or hiding the window flushes any remaining
/// changes, including position, without sampling geometry that the system may have since changed.
/// </summary>
internal sealed class ResizeSession : IDisposable
{
    public readonly record struct UserMove(PixelPoint Position, double Scaling);

    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(200);

    private readonly Window _window;
    private readonly IGadgetWindow _gadget;
    private readonly Action<Size?, UserMove?> _onCommit;
    private readonly Func<PixelRect, double> _dragScaling;
    private readonly IDebouncedAction _debounce;
    private Size? _pendingSize;
    private UserMove? _pendingMove;
    private bool _disposed;

    public ResizeSession(Window window, IGadgetWindow gadget, Action<Size?, UserMove?> onCommit, Func<PixelRect, double> dragScaling,
        Func<Action, IDebouncedAction>? debounceFactory = null)
    {
        _window = window;
        _gadget = gadget;
        _onCommit = onCommit;
        _dragScaling = dragScaling;
        _debounce = (debounceFactory ?? (action => new DispatcherDebouncedAction(DefaultDebounce, action)))(OnDebounced);

        _window.Resized += OnResized;
        _gadget.UserMoved += OnUserMoved;
        _gadget.ResizeEnded += OnResizeEnded;
    }

    /// <summary>True during either kind of drag. The coordinator defers refreshes and clamping.</summary>
    public bool IsResizing => _gadget.IsResizing;

    public event Action? ResizeEnded;

    public void CommitNow()
    {
        _debounce.Cancel();
        var move = _pendingMove;
        _pendingMove = null;
        if (move is { } sample && _window.Position == sample.Position)
            move = sample with { Scaling = WindowMetrics.Snapshot(_window).Scaling };
        Commit(move);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _debounce.Dispose();
        _window.Resized -= OnResized;
        _gadget.UserMoved -= OnUserMoved;
        _gadget.ResizeEnded -= OnResizeEnded;
    }

    private bool IsNormalAndVisible => _window.IsVisible && _window.WindowState == WindowState.Normal;

    private void OnResized(object? sender, WindowResizedEventArgs e)
    {
        if (!IsResizing || e.Reason != WindowResizeReason.User || !_gadget.TakeSizingGesture() || !IsNormalAndVisible)
            return;

        var size = e.ClientSize;
        if (size.Width <= 0 || size.Height <= 0 || !double.IsFinite(size.Width) || !double.IsFinite(size.Height))
            return;

        _pendingSize = size;
        _debounce.Trigger();
    }

    private void OnUserMoved(PixelRect frame)
    {
        if (IsResizing && IsNormalAndVisible)
            _pendingMove = new UserMove(frame.Position, _dragScaling(frame));
    }

    private void OnResizeEnded()
    {
        CommitNow();
        ResizeEnded?.Invoke();
    }

    private void OnDebounced()
    {
        if (IsResizing)
            Commit(move: null);
    }

    private void Commit(UserMove? move)
    {
        var size = _pendingSize;
        _pendingSize = null;
        if (size is not null || move is not null)
            _onCommit(size, move);
    }
}
