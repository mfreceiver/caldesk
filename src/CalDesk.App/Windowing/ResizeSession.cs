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
/// Coordinates what happens while the user drags a window's border or corner (design §4). The edges
/// of the drag come from the platform (<c>WM_ENTERSIZEMOVE</c>/<c>WM_EXITSIZEMOVE</c> through
/// <see cref="IGadgetWindow"/>), not from <c>Resized</c>, which also fires for programmatic size
/// changes. During a drag, size updates only restart a debounce (200 ms) instead of writing the
/// settings for every pixel; the end of the drag commits the final size at once. Outside a drag a
/// size change is committed immediately. Sizes are DIP (<c>Bounds</c>), as before.
/// </summary>
internal sealed class ResizeSession : IDisposable
{
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(200);

    private readonly Window _window;
    private readonly IGadgetWindow _gadget;
    private readonly Action<double, double> _onUpdate;
    private readonly Action<double, double> _onCommit;
    private readonly IDebouncedAction _debounce;
    private bool _disposed;

    public ResizeSession(Window window, IGadgetWindow gadget, Action<double, double> onUpdate,
        Action<double, double> onCommit, Func<Action, IDebouncedAction>? debounceFactory = null)
    {
        _window = window;
        _gadget = gadget;
        _onUpdate = onUpdate;
        _onCommit = onCommit;
        _debounce = (debounceFactory ?? (action => new DispatcherDebouncedAction(DefaultDebounce, action)))(OnDebounced);

        _window.Resized += OnResized;
        _gadget.ResizeStarted += OnResizeStarted;
        _gadget.ResizeEnded += OnResizeEnded;
    }

    /// <summary>True while the user is dragging this window: the coordinator defers refreshes to the
    /// end of the drag and runs them once.</summary>
    public bool IsResizing => _gadget.IsResizing;

    public event Action? ResizeStarted;
    public event Action? ResizeEnded;

    /// <summary>Called on every size change.</summary>
    public void ScheduleUpdate()
    {
        if (_disposed || !TryGetSize(out var width, out var height))
            return;

        _onUpdate(width, height);
        if (!IsResizing)
        {
            _debounce.Cancel();
            _onCommit(width, height);
        }
        else
        {
            _debounce.Trigger();
        }
    }

    /// <summary>Writes the current size through, whatever the drag state (hide, exit).</summary>
    public void CommitNow()
    {
        if (!TryGetSize(out var width, out var height))
            return;

        _onUpdate(width, height);
        _onCommit(width, height);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _debounce.Dispose();
        _window.Resized -= OnResized;
        _gadget.ResizeStarted -= OnResizeStarted;
        _gadget.ResizeEnded -= OnResizeEnded;
    }

    private bool TryGetSize(out double width, out double height)
    {
        var bounds = _window.Bounds;
        width = bounds.Width;
        height = bounds.Height;
        return width > 0 && height > 0 && double.IsFinite(width) && double.IsFinite(height);
    }

    private void OnResized(object? sender, EventArgs e) => ScheduleUpdate();

    private void OnResizeStarted() => ResizeStarted?.Invoke();

    private void OnResizeEnded()
    {
        _debounce.Cancel();
        CommitNow();
        ResizeEnded?.Invoke();
    }

    private void OnDebounced()
    {
        // Only while the drag is still on: after its end the commit has already happened.
        if (IsResizing)
            CommitNow();
    }
}
