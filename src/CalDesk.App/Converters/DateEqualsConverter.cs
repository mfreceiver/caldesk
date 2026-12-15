using System.Globalization;
using Avalonia.Data.Converters;

namespace CalDesk.App.Converters;

/// <summary>True when the cell date equals the selected date; an unset value on either side is false.
/// Drives the "selected" class of a month day cell.</summary>
public sealed class DateEqualsConverter : IMultiValueConverter
{
    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        return values.Count >= 2
            && values[0] is DateOnly cellDate
            && values[1] is DateOnly selectedDate
            && cellDate == selectedDate;
    }

    public object?[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
