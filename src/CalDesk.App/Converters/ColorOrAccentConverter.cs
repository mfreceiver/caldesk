using System.Collections.Concurrent;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace CalDesk.App.Converters;

/// <summary>Returns an immutable brush for a calendar colour hex string, or transparent when the
/// colour is missing or unparsable. Together with the two-layer colour dot (Theme CalendarDot:
/// DynamicResource AccentBrush underneath) uncolored events follow the theme automatically, which
/// replaces the WPF BrushResourceProxy fallback (§3.11 / R2). Brushes are cached per hex string.</summary>
public sealed class ColorOrAccentConverter : IValueConverter
{
    private static readonly ConcurrentDictionary<string, ImmutableSolidColorBrush> Cache = new(StringComparer.Ordinal);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            var key = "hex:" + hex;
            if (Cache.TryGetValue(key, out var cached))
                return cached;

            if (Color.TryParse(hex, out var color))
            {
                var brush = new ImmutableSolidColorBrush(color);
                Cache[key] = brush;
                return brush;
            }
        }

        return Brushes.Transparent;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
