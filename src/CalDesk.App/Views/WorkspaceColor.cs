using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CalDesk.Core.Models;
using CalDesk.Core.Services;

namespace CalDesk.App.Views;

/// <summary>
/// Calendar/list colours shared by the workspace views. Event fills stay opaque; text on top picks
/// the higher-contrast of black/white (WCAG relative luminance), and soft tints are alpha-blended
/// into the current surface so both Light and Dark themes keep the same readable hue family.
/// Brush instances are cached: agenda rows re-bind on every refresh and immutable brushes are cheap
/// to share.
/// </summary>
internal static class WorkspaceColor
{
    private static readonly ConcurrentDictionary<string, ImmutableSolidColorBrush> FillCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, ImmutableSolidColorBrush> SoftCache = new(StringComparer.Ordinal);
    private static readonly ImmutableSolidColorBrush EventBorder = new(Color.FromArgb(38, 90, 100, 115));

    public static IBrush ListMarker(CalendarInfo list)
    {
        // Local VTODO collections receive a new CalendarInfo.Id on each read.
        var key = (uint)list.AccountId.GetHashCode();
        foreach (var c in list.RemoteUrl) key = unchecked(key * 31 + c);
        var palette = CalendarPalette.Presets;
        return Fill(list.Color ?? palette[(int)(key % (uint)palette.Count)], list.AccountId);
    }

    public static ImmutableSolidColorBrush Fill(string? value, Guid calendar)
    {
        var color = Resolve(value, calendar);
        var cacheKey = $"{color.R:X2}{color.G:X2}{color.B:X2}";
        if (FillCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var brush = new ImmutableSolidColorBrush(color);
        return FillCache.GetOrAdd(cacheKey, brush);
    }

    /// <summary>
    /// A soft opaque tint of the calendar colour blended into <paramref name="surface"/> (for
    /// chips/cards that should not shout). <paramref name="strength"/> is clamped to 0..1.
    /// </summary>
    public static ImmutableSolidColorBrush SoftFill(string? value, Guid calendar, Color surface, double strength = 0.16)
    {
        var fill = Resolve(value, calendar);
        return SoftFill(fill, surface, strength);
    }

    /// <summary>Blends an opaque fill into a surface colour and caches the resulting opaque brush.</summary>
    public static ImmutableSolidColorBrush SoftFill(Color fill, Color surface, double strength = 0.16)
    {
        var t = Math.Clamp(strength, 0, 1);
        var key = $"{fill.R:X2}{fill.G:X2}{fill.B:X2}|{surface.R:X2}{surface.G:X2}{surface.B:X2}|{t:R}";
        if (SoftCache.TryGetValue(key, out var cached))
            return cached;

        static byte Mix(byte from, byte to, double amount)
            => (byte)Math.Round(from + (to - from) * amount, MidpointRounding.AwayFromZero);

        var blend = Color.FromRgb(
            Mix(surface.R, fill.R, t),
            Mix(surface.G, fill.G, t),
            Mix(surface.B, fill.B, t));
        var brush = new ImmutableSolidColorBrush(blend);
        return SoftCache.GetOrAdd(key, brush);
    }

    public static void Paint(Button button, OccurrenceItem item, WorkspaceData data)
    {
        var fill = Fill(item.Color, data.EventCalendars.GetValueOrDefault(item.EventId));
        button.Background = fill;
        button.Foreground = Ink(fill.Color);
        button.BorderBrush = EventBorder;
        button.BorderThickness = new Thickness(1);
        button.CornerRadius = new CornerRadius(4);
    }

    /// <summary>
    /// Picks black or white ink, whichever has the higher WCAG contrast ratio against
    /// <paramref name="c"/>. One of the two is always at least 4.58:1 for sRGB colours, so text on
    /// arbitrary calendar colours stays AA-readable — including in grayscale/色弱 viewing.
    /// </summary>
    public static IBrush Ink(Color c)
        => ContrastRatio(c, Colors.Black) >= ContrastRatio(c, Colors.White) ? Brushes.Black : Brushes.White;

    /// <summary>WCAG 2.x relative luminance (sRGB linearised).</summary>
    public static double RelativeLuminance(Color c)
    {
        static double Linear(byte channel)
        {
            var x = channel / 255d;
            return x <= .04045 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4);
        }

        return .2126 * Linear(c.R) + .7152 * Linear(c.G) + .0722 * Linear(c.B);
    }

    /// <summary>WCAG contrast ratio between two opaque/alpha-ignored sRGB colours (1..21).</summary>
    public static double ContrastRatio(Color a, Color b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + .05) / (Math.Min(la, lb) + .05);
    }

    private static Color Resolve(string? value, Guid calendar)
    {
        // CalDAV calendar-color is #RRGGBBAA (trailing alpha). Keep event backgrounds opaque.
        if (value is not null)
        {
            var trimmed = value.Trim();
            if (trimmed.Length == 9 && trimmed[0] == '#' && Color.TryParse(trimmed, out _))
                trimmed = trimmed[..7];
            if (Color.TryParse(trimmed, out var color))
                return Color.FromRgb(color.R, color.G, color.B);
        }

        var palette = CalendarPalette.Presets;
        var fallback = Color.Parse(palette[(int)((uint)calendar.GetHashCode() % (uint)palette.Count)]);
        return Color.FromRgb(fallback.R, fallback.G, fallback.B);
    }
}
