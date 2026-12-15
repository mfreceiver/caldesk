using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using CalDesk.App.Diagnostics;
using CalDesk.Core.Models;
using CalDesk.Core.Recurrence;
using CalDesk.Storage;

namespace CalDesk.App.Services;

/// <summary>Fires desktop notifications for each visible event's own reminder.</summary>
public sealed class ReminderService : IDisposable
{
    // iCalendar lines end in CRLF; `\r?` keeps LF-only payloads working as well.
    private static readonly Regex DisplayAlarmRegex = new(
        @"^BEGIN:VALARM\r?$\n(?:(?!^END:VALARM\r?$).)*?^END:VALARM\r?$",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TriggerRegex = new(
        @"^TRIGGER[^:\r\n]*:([+-]?)(P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?)\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly StorageServices _store;
    private readonly IRecurrenceExpander _expander;
    private readonly Action<Notification> _notify;
    private readonly Action<string> _log;
    private readonly Timer? _timer;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _lifetime;

    // CQ-011: CheckAsync does DB round-trips + recurrence expansion and can exceed the 30s
    // timer period (e.g. under contention with the global ExpandLock), letting the next
    // tick re-enter concurrently — undefined HashSet.Add behaviour and duplicate
    // notifications. _fired is made concurrent and _checking is a cheap re-entry gate.
    private readonly ConcurrentDictionary<(Guid EventId, DateTimeOffset Start), DateTimeOffset> _fired = new();
    private int _checking;

    public ReminderService(StorageServices store, IRecurrenceExpander expander, Action<Notification> notify)
        : this(store, expander, notify, StartupLog.Log, startTimer: true)
    {
    }

    internal ReminderService(StorageServices store, IRecurrenceExpander expander, Action<Notification> notify,
        Action<string> log, bool startTimer)
    {
        _store = store;
        _expander = expander;
        _notify = notify;
        _log = log;
        _lifetime = _stop.Token;
        if (startTimer)
            _timer = new Timer(_ => _ = CheckAsync(), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
    }

    public sealed record Notification(string Title, string Body, Guid EventId);

    internal static string FormatSentLog(string uid, DateTimeOffset occurrenceStartUtc, DateTimeOffset sentUtc) =>
        $"Calendar reminder sent: uid={uid} start={occurrenceStartUtc.ToUniversalTime():O} at={sentUtc.ToUniversalTime():O}";

    private Task CheckAsync() => CheckOnceAsync(DateTimeOffset.UtcNow);

    internal async Task CheckOnceAsync(DateTimeOffset now)
    {
        // CQ-011: one pass at a time — a tick landing while a previous pass is still
        // awaiting storage/expansion is dropped instead of overlapping it.
        if (_lifetime.IsCancellationRequested || Interlocked.Exchange(ref _checking, 1) == 1)
        {
            return;
        }

        try
        {
            foreach (var fired in _fired)
            {
                if (fired.Value <= now)
                    _fired.TryRemove(fired.Key, out _);
            }

            // Search the full range of editor-supported offsets. Expand each event only around
            // the occurrence start that could have triggered during the last two minutes.
            var visible = (await _store.Calendars.GetAllAsync(_lifetime)).Where(c => c.IsSelected).ToDictionary(c => c.Id);
            if (visible.Count == 0)
                return;

            var from = now.AddDays(-7).AddMinutes(-2);
            var events = await _store.Events.GetInRangeAsync(visible.Keys.ToArray(), from, now.AddDays(7).AddMinutes(1), _lifetime);
            foreach (var evt in events)
            {
                _lifetime.ThrowIfCancellationRequested();
                if (evt.SyncStatus == SyncStatus.DeletedLocal || GetReminderMinutes(evt) is not { } minutes)
                    continue;

                if (minutes is < -10080 or > 10080)
                    continue;

                var latestStart = now.AddMinutes(minutes);
                var earliestStart = latestStart.AddMinutes(-2);
                foreach (var occ in _expander.Expand(evt, visible[evt.CalendarId], earliestStart, latestStart.AddTicks(1)))
                {
                    if (occ.StartUtc <= earliestStart || occ.StartUtc > latestStart)
                        continue;

                    if (!_lifetime.IsCancellationRequested && _fired.TryAdd((evt.Id, occ.StartUtc), occ.StartUtc.AddMinutes(-minutes + 2)))
                    {
                        var local = TimeZoneInfo.ConvertTime(occ.StartUtc, TimeZoneInfo.Local);
                        _notify(new Notification(evt.Summary, local.ToString("HH:mm") + " 开始", evt.Id));
                        _log(FormatSentLog(evt.Uid, occ.StartUtc, now));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            StartupLog.Log(ex, "Checking calendar reminders");
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
        }
    }

    /// <summary>Uses the stored alarm, falling back to legacy iCalendar data.</summary>
    public static int? GetReminderMinutes(CalendarEvent evt) => evt.ReminderMinutes ?? ParseTriggerMinutes(evt);

    /// <summary>Best-effort parse of the first VALARM TRIGGER (ISO-8601 duration) → minutes before start.</summary>
    internal static int? ParseTriggerMinutes(CalendarEvent evt)
    {
        var raw = evt.ICalendarData;
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        foreach (Match alarm in DisplayAlarmRegex.Matches(raw))
        {
            if (!alarm.Value.Split('\n').Any(line => line.TrimEnd('\r').Equals("ACTION:DISPLAY", StringComparison.OrdinalIgnoreCase)))
                continue;

            var match = TriggerRegex.Match(alarm.Value);
            if (!match.Success)
                continue;
            var duration = match.Groups[2].Value.ToUpperInvariant();
            if (duration is "P" or "PT")
                continue;

            var minutes = Group(match, 3) * 10080 + Group(match, 4) * 1440
                + Group(match, 5) * 60 + Group(match, 6) + Math.Round(Group(match, 7) / 60);
            if (minutes <= int.MaxValue)
                return (int)minutes * (match.Groups[1].Value == "-" ? 1 : -1);
        }
        return null;
    }

    private static double Group(Match match, int index) =>
        double.TryParse(match.Groups[index].Value, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;

    public void Dispose()
    {
        if (_lifetime.IsCancellationRequested)
            return;
        _timer?.Dispose();
        _stop.Cancel();
        _stop.Dispose();
    }
}
