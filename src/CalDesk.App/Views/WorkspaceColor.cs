using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Views;

internal static class WorkspaceColor
{
    public static IBrush ListMarker(CalendarInfo list)
    {
        // Local VTODO collections receive a new CalendarInfo.Id on each read.
        var key = (uint)list.AccountId.GetHashCode();
        foreach (var c in list.RemoteUrl) key = unchecked(key * 31 + c);
        var palette = CalendarPalette.Presets;
        return WorkspaceColor.Fill(list.Color ?? palette[(int)(key % palette.Count)], list.AccountId);
    }

    public static ImmutableSolidColorBrush Fill(string? value, Guid calendar)
    {
        // CalDAV calendar-color uses trailing alpha. Keep event backgrounds opaque.
        if (value is { Length: 9 } && value[0] == '#' && Color.TryParse(value, out _))
            value = value[..7];
        if (!Color.TryParse(value, out var color))
        {
            var palette = CalendarPalette.Presets;
            color = Color.Parse(palette[(int)((uint)calendar.GetHashCode() % palette.Count)]);
        }
        return new ImmutableSolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
    }

    public static void Paint(Button button, OccurrenceItem item, WorkspaceData data)
    {
        var fill = Fill(item.Color, data.EventCalendars.GetValueOrDefault(item.EventId));
        button.Background = fill;
        button.Foreground = Ink(fill.Color);
        button.BorderBrush = new ImmutableSolidColorBrush(Color.FromArgb(38, 90, 100, 115));
        button.BorderThickness = new Thickness(1);
        button.CornerRadius = new CornerRadius(4);
    }

    public static IBrush Ink(Color c)
    {
        static double Linear(byte channel)
        {
            var x = channel / 255d;
            return x <= .04045 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4);
        }
        var luminance = .2126 * Linear(c.R) + .7152 * Linear(c.G) + .0722 * Linear(c.B);
        return luminance > .179 ? Brushes.Black : Brushes.White;
    }
}
