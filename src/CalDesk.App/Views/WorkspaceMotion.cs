using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace CalDesk.App.Views;

/// <summary>
/// Lightweight, cancellable fade + micro-translate transition for workspace surfaces.
/// It only mutates Opacity and TranslateTransform (no layout), so it stays cheap even when
/// month/week timelines contain many rows. Calls are idempotent and always restore the
/// control's original visual state on cancel, detach or completion.
/// </summary>
internal sealed class MotionPlayer
{
    private readonly Control _target;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _animation;
    private long _startedAt;
    private double _durationMs;
    private double _baseOpacity = 1;
    private ITransform? _baseTransform;
    private TranslateTransform? _translate;
    private double _fromOpacity;
    private double _fromX;
    private double _fromY;
    private bool _ownsTransform;
    private bool _disposed;

    internal bool IsAnimating { get; private set; }
    internal int PlayCount { get; private set; }
    internal int CompletedCount { get; private set; }
    internal int SkippedCount { get; private set; }

    public MotionPlayer(Control target)
    {
        _target = target;
        _target.DetachedFromVisualTree += (_, _) => Cancel(reset: true);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += OnTick;
    }

    /// <summary>Starts (or restarts) a short transition. Returns true when an animation is active.</summary>
    public bool Play(double fromOpacity = 0.92, double offsetX = 0, double offsetY = 5,
        int durationMs = 150, double minWidth = 360, double minHeight = 200)
    {
        if (_disposed) return false;
        // Tiny/headless-unarranged surfaces skip motion entirely: cheaper and avoids
        // visible shimmering inside small compact windows.
        if (!_target.IsAttachedToVisualTree() || _target.Bounds.Width < minWidth || _target.Bounds.Height < minHeight)
        {
            SkippedCount++;
            Cancel(reset: true);
            return false;
        }

        if (IsAnimating) Restore();
        _baseOpacity = _target.Opacity;
        _baseTransform = _target.RenderTransform;
        _ownsTransform = _baseTransform is not TranslateTransform;
        if (_baseTransform is TranslateTransform existing)
            _translate = existing;
        else
        {
            _translate = new TranslateTransform();
            _target.RenderTransform = _translate;
        }

        CancelToken();
        _animation = new CancellationTokenSource();
        _durationMs = Math.Clamp(durationMs, 80, 240);
        _fromOpacity = Math.Clamp(fromOpacity, 0, 1);
        _fromX = offsetX;
        _fromY = offsetY;
        _startedAt = Stopwatch.GetTimestamp();
        IsAnimating = true;
        PlayCount++;
        Apply(0);
        _timer.Start();
        return true;
    }

    public void Cancel() => Cancel(reset: true);

    internal void Cancel(bool reset)
    {
        _timer.Stop();
        CancelToken();
        if (!IsAnimating) return;
        IsAnimating = false;
        if (reset) Restore();
    }

    private void CancelToken()
    {
        _animation?.Cancel();
        _animation?.Dispose();
        _animation = null;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsAnimating) { _timer.Stop(); return; }
        var elapsedMs = Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds;
        var t = _durationMs <= 0 ? 1 : Math.Clamp(elapsedMs / _durationMs, 0, 1);
        if (t >= 1)
        {
            Restore();
            IsAnimating = false;
            _timer.Stop();
            CancelToken();
            CompletedCount++;
            return;
        }
        Apply(t);
    }

    private void Apply(double t)
    {
        // Ease-out cubic: quick response, soft landing, same duration as requested.
        var eased = 1 - Math.Pow(1 - t, 3);
        _target.Opacity = _fromOpacity + (_baseOpacity - _fromOpacity) * eased;
        if (_translate != null)
            _translate.X = _fromX * (1 - eased);
        if (_translate != null)
            _translate.Y = _fromY * (1 - eased);
    }

    private void Restore()
    {
        _target.Opacity = _baseOpacity;
        if (_translate != null)
        {
            _translate.X = 0;
            _translate.Y = 0;
        }
        if (_ownsTransform && ReferenceEquals(_target.RenderTransform, _translate))
            _target.RenderTransform = _baseTransform;
        _ownsTransform = false;
        _translate = null;
        _baseTransform = null;
    }

    internal void DisposePlayer()
    {
        if (_disposed) return;
        _disposed = true;
        Cancel(reset: true);
        _timer.Tick -= OnTick;
    }
}
