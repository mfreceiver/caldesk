using System.Runtime.Versioning;
using Avalonia.Threading;
using CalDesk.App.Diagnostics;
using Microsoft.Win32;

namespace CalDesk.App.Services;

/// <summary>Detects local date changes on the UI dispatcher and retries failed refreshes.</summary>
public sealed class DayChangeWatcher : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Func<DateTime> _now;
    private readonly Func<TimeZoneInfo> _timeZone;
    private TimeZoneInfo _lastTimeZone;
    private readonly Func<DateOnly, DateOnly, Task> _onDayChanged;
    private readonly DispatcherTimer _timer;
    private DateOnly _lastKnownToday;
    private bool _started;
    private bool _checking;

    /// <summary>Creates an inactive watcher with an optional clock for date checks.</summary>
    public DayChangeWatcher(Dispatcher dispatcher, Func<DateOnly, DateOnly, Task> onDayChanged,
        Func<DateTime>? nowProvider = null, Func<TimeZoneInfo>? timeZoneProvider = null)
    {
        _dispatcher = dispatcher;
        _onDayChanged = onDayChanged;
        _now = nowProvider ?? (() => DateTime.Now);
        _timeZone = timeZoneProvider ?? (() => TimeZoneInfo.Local);
        _lastTimeZone = _timeZone();
        _lastKnownToday = DateOnly.FromDateTime(_now());
        // Avalonia's timer is bound to the UI thread by itself; there is no priority or dispatcher to pass.
        _timer = new DispatcherTimer();
        _timer.Tick += OnTick;
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        // SystemEvents exist on Windows only; the timer below covers every platform.
        if (OperatingSystem.IsWindows())
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.TimeChanged += OnTimeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
        }
        CheckNow();
        _timer.Start();
    }

    [SupportedOSPlatform("windows")]
    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            QueueSystemCheck();
    }

    private void OnTimeChanged(object? sender, EventArgs e) => QueueSystemCheck();

    [SupportedOSPlatform("windows")]
    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
            QueueSystemCheck();
    }

    private void QueueSystemCheck()
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (!_started) return;
            TimeZoneInfo.ClearCachedData();
            CheckNow();
        });
    }

    private void OnTick(object? sender, EventArgs e) => CheckNow();

    /// <summary>Checks immediately on the dispatcher, for example when a calendar is shown.</summary>
    public async void CheckNow()
    {
        if (!_started || _checking) return;
        _checking = true;
        try
        {
            TimeZoneInfo.ClearCachedData();
            var now = _now();
            var zone = _timeZone();
            var secondsToMidnight = (now.Date.AddDays(1) - now).TotalSeconds;
            _timer.Interval = TimeSpan.FromSeconds(Math.Clamp(secondsToMidnight + 2, 2, 30));
            var today = DateOnly.FromDateTime(now);
            if (today == _lastKnownToday && zone.Id == _lastTimeZone.Id && zone.HasSameRules(_lastTimeZone)) return;

            await _onDayChanged(_lastKnownToday, today);
            _lastKnownToday = today;
            _lastTimeZone = zone;
        }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Refreshing calendar after local date change");
        }
        finally
        {
            _checking = false;
        }
    }

    public void Dispose()
    {
        if (!_started) return;
        _started = false;
        _timer.Stop();
        if (OperatingSystem.IsWindows())
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.TimeChanged -= OnTimeChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
        }
    }
}
