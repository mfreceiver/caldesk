using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Data;

namespace CalDesk.App.Converters;

/// <summary>Two-way enum↔bool converter for binding a group of RadioButtons to a single enum
/// property, and for toggling a class from an enum value. ConverterParameter is the enum value each
/// target represents. Deselecting a radio button does not write back.</summary>
public sealed class EnumToBoolConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null && value.Equals(parameter);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? parameter : BindingOperations.DoNothing;
}
