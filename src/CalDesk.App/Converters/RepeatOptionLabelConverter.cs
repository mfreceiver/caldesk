using System.Globalization;
using Avalonia.Data.Converters;
using CalDesk.App.ViewModels;

namespace CalDesk.App.Converters;

/// <summary>Chinese display labels for the repeat presets and custom server rules.</summary>
public sealed class RepeatOptionLabelConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            RecurrencePick.None => "不重复",
            RecurrencePick.Daily => "每天",
            RecurrencePick.Weekly => "每周",
            RecurrencePick.Monthly => "每月",
            RecurrencePick.Custom => "自定义（保留）",
            _ => string.Empty,
        };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
