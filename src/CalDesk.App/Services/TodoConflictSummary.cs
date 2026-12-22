using CalDesk.CalDav;
using CalDesk.Core.Models;

namespace CalDesk.App.Services;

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
}
