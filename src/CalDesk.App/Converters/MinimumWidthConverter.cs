using System.Globalization;
using Avalonia.Data.Converters;

namespace CalDesk.App.Converters;

/// <summary>Returns true when a measured width (DIP) meets the layout breakpoint given as the
/// parameter, e.g. ConverterParameter=500 for the month window's two-column detail.</summary>
public sealed class MinimumWidthConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double width
        && parameter is string minimum
        && double.TryParse(minimum, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold)
        && width >= threshold;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
