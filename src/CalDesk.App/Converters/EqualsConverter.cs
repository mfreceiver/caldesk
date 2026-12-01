using System.Globalization;
using Avalonia.Data.Converters;

namespace CalDesk.App.Converters;

/// <summary>OrdinalIgnoreCase-compares two string values. Returns true when values[0] equals
/// values[1]; unset values are false. Used by §3.12 S3 swatch selection (a swatch hex compared
/// against the bound DataContext.Color).</summary>
public sealed class EqualsConverter : IMultiValueConverter
{
    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Count < 2 || values[0] is not string a || values[1] is not string b)
            return false;
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    public object?[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
