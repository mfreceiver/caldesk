using System.Globalization;
using Avalonia.Data.Converters;
using CalDesk.App.Services;

namespace CalDesk.App.Converters;

public sealed record TodoDayDisplay(DateOnly Date, IReadOnlyList<TodoCalendarItem> Items, bool EventsEmpty)
{
    public bool HasItems => Items.Count > 0;
    public bool ShowEmpty => EventsEmpty && !HasItems;
    public TodoCalendarItem? First => Items.FirstOrDefault();
    public bool HasRemainder => Items.Count > 1;
    public string Remainder => $"另有 {Items.Count - 1} 项待办 ›";
    public string Count => Items.Count > 9 ? "9+" : Items.Count.ToString(CultureInfo.InvariantCulture);
}

public sealed class TodoDayConverter : IMultiValueConverter
{
    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var date = values.Count > 0 && values[0] is DateOnly d ? d : default;
        var projection = values.Count > 1 ? values[1] as TodoCalendarProjection : null;
        return new TodoDayDisplay(date, projection?.ForDate(date) ?? Array.Empty<TodoCalendarItem>(),
            values.Count > 2 && values[2] is true);
    }
}
