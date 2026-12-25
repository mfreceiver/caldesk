using System.Globalization;
using System.Text.RegularExpressions;
using CalDesk.CalDav;
using CalDesk.Core.Models;

namespace CalDesk.App.Services;

/// <summary>Structured snapshot of one captured iCalendar version for conflict comparison UI.</summary>
public sealed record TodoConflictVersionInfo(
    string Title, string? Due, string StatusText, string StepsText, string NotesText,
    string? UpdatedText, string Summary);

/// <summary>Formats a captured iCalendar version for conflict review.</summary>
public static class TodoConflictSummary
{
    public static string Format(string data)
    {
        try
        {
            var item = TodoItem.ParseLocal(new RemoteEventEntry("", null, data), true);
            var steps = TodoChecklist.Parse(item.Description);
            var stepText = steps == null ? "无" : string.Join("\n", steps.Select(s => $"{(s.Completed ? "☑" : "☐")} {s.Text}"));
            return $"标题：{item.Title}\n截止：{item.Due ?? "无日期"}\n状态：{(item.Completed ? "已完成" : item.ReadOnlyReason == "已取消" ? "已取消" : "未完成")}\n步骤：\n{stepText}\n备注：\n{item.Description}";
        }
        catch (Exception) { return "无法解析此版本，请查看原始内容。"; }
    }

    public static TodoConflictVersionInfo Describe(string data)
    {
        var summary = Format(data);
        string title = "（无标题）", status = "未知", steps = "无", notes = "0 行";
        string? due = null;
        try
        {
            var item = TodoItem.ParseLocal(new RemoteEventEntry("", null, data), true);
            title = string.IsNullOrWhiteSpace(item.Title) ? "（无标题）" : item.Title;
            due = item.Due;
            status = item.Completed ? "已完成" : item.ReadOnlyReason == "已取消" ? "已取消" : "未完成";
            var parsed = TodoChecklist.Parse(item.Description);
            if (parsed == null)
                steps = "无（备注文本）";
            else
                steps = parsed.Count == 0 ? "无" : $"{parsed.Count - parsed.Count(s => s.Completed)} 项未完成 / 共 {parsed.Count} 项";
            notes = string.IsNullOrWhiteSpace(item.Description)
                ? "0 行"
                : $"{item.Description.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').Length} 行";
        }
        catch (Exception)
        {
            title = "无法解析此版本";
            status = "解析失败";
            steps = "—";
            notes = "—";
        }
        return new TodoConflictVersionInfo(title, due, status, steps, notes, ReadUpdated(data), summary);
    }

    private static string? ReadUpdated(string data)
    {
        try
        {
            var unfolded = Regex.Replace(data.ReplaceLineEndings("\n"), "\n[ \t]", "");
            foreach (var name in new[] { "LAST-MODIFIED", "DTSTAMP" })
            {
                var match = Regex.Match(unfolded, $@"(?im)^{name}(?:;[^:\n]*)?:([^\n]+)");
                if (!match.Success) continue;
                var value = match.Groups[1].Value.Trim();
                if (TryFormatTimestamp(value, out var formatted)) return formatted;
                return value;
            }
            return null;
        }
        catch (Exception) { return null; }
    }

    private static bool TryFormatTimestamp(string raw, out string formatted)
    {
        foreach (var format in new[] { "yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd'T'HHmmss", "yyyyMMdd" })
        {
            if (DateTime.TryParseExact(raw, format, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                formatted = format == "yyyyMMdd"
                    ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : parsed.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + (format.EndsWith("'Z'", StringComparison.Ordinal) ? " UTC" : "");
                return true;
            }
        }
        formatted = "";
        return false;
    }
}
