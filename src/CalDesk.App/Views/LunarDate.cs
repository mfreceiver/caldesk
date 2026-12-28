using System.Globalization;

namespace CalDesk.App.Views;

/// <summary>
/// Chinese lunisolar (农历) label shown beside the day number in the expanded calendar. Backed by the
/// base-library <see cref="ChineseLunisolarCalendar"/> tables (lunar years 1901–2100); days outside
/// that range simply carry no label instead of throwing.
/// </summary>
internal static class LunarDate
{
    private static readonly ChineseLunisolarCalendar Lunisolar = new();
    private static readonly DateOnly MinDate = DateOnly.FromDateTime(Lunisolar.MinSupportedDateTime);
    private static readonly DateOnly MaxDate = DateOnly.FromDateTime(Lunisolar.MaxSupportedDateTime);
    private static readonly string[] Digits = ["一", "二", "三", "四", "五", "六", "七", "八", "九", "十"];
    private static readonly string[] MonthNames = ["正月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "冬月", "腊月"];

    public static DateOnly Min => MinDate;
    public static DateOnly Max => MaxDate;

    /// <summary>
    /// The lunar day (初五, 二十, 廿三…). Following common calendar convention the first day of a lunar
    /// month shows the month name instead of 初一 (正月, 冬月, 闰二月…).
    /// </summary>
    public static string? Label(DateOnly date)
    {
        if (date < MinDate || date > MaxDate) return null;
        var day = date.ToDateTime(TimeOnly.MinValue);
        try
        {
            var year = Lunisolar.GetYear(day);
            var month = Lunisolar.GetMonth(day);
            var leapMonth = Lunisolar.GetLeapMonth(year);
            var isLeap = leapMonth > 0 && month == leapMonth;
            // GetMonth counts the leap month as its own index, so every later month shifts by one.
            if (leapMonth > 0 && month >= leapMonth) month--;
            var dayOfMonth = Lunisolar.GetDayOfMonth(day);
            if (dayOfMonth == 1) return (isLeap ? "闰" : "") + MonthNames[month - 1];
            return dayOfMonth switch
            {
                <= 10 => "初" + Digits[dayOfMonth - 1],
                < 20 => "十" + Digits[dayOfMonth - 11],
                20 => "二十",
                < 30 => "廿" + Digits[dayOfMonth - 21],
                _ => "三十"
            };
        }
        catch (ArgumentOutOfRangeException)
        {
            return null; // Outside the runtime's tables: no label rather than a broken grid.
        }
    }
}
