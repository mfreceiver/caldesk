using System.Text.RegularExpressions;

namespace CalDesk.App.Services;

/// <summary>Maps CalDAV diagnostics to concise Chinese status text.</summary>
public static partial class SyncErrorText
{
    [GeneratedRegex(@"\bfailed:\s*(\d{3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex HttpFailure();

    [GeneratedRegex(@"Calendar '(?<name>.*?)' is read-only; (?<count>\d+) local change", RegexOptions.IgnoreCase)]
    private static partial Regex ReadOnlyCalendar();

    /// <summary>Returns the short text for an error or warning. The caller keeps the original detail.</summary>
    public static string Humanize(string detail)
    {
        var readOnly = ReadOnlyCalendar().Match(detail);
        if (readOnly.Success)
        {
            return $"日历「{readOnly.Groups["name"].Value}」是只读的，{readOnly.Groups["count"].Value} 项本地改动无法上传";
        }
        if (detail.Contains("is read-only", StringComparison.OrdinalIgnoreCase))
            return "日历是只读的，本地改动无法上传";
        if (detail.StartsWith("用户名或密码错误", StringComparison.Ordinal)
            || detail.StartsWith("地址不存在", StringComparison.Ordinal)
            || detail.StartsWith("证书不受信任", StringComparison.Ordinal)
            || detail.StartsWith("无法连接服务器", StringComparison.Ordinal)
            || detail.StartsWith("请求超时", StringComparison.Ordinal))
            return detail;

        var code = HttpFailure().Match(detail).Groups[1].Value;
        return code switch
        {
            "401" => "账号或密码错误",
            "403" => "没有权限（日历可能为只读）",
            "404" when IsEventRequest(detail) => "事项在服务器上不存在",
            "404" => MissingCalendar,
            "412" => "服务器上的版本已变化，需要处理冲突",
            ['5', _, _] => "服务器出错，稍后自动重试",
            _ when ContainsAny(detail, "certificate", "RemoteCertificate", "证书") => "证书不受信任",
            _ when ContainsAny(detail, "timeout", "timed out", "network", "connection", "socket", "host is known", "连接") =>
                "无法连接服务器",
            _ => "请查看详情"
        };
    }

    public const string MissingCalendar = "日历在服务器上不存在，请在设置中检查";

    private static bool IsEventRequest(string detail) =>
        detail.StartsWith("PUT ", StringComparison.OrdinalIgnoreCase)
        || detail.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase)
        || detail.StartsWith("GET ", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string detail, params string[] terms) =>
        terms.Any(term => detail.Contains(term, StringComparison.OrdinalIgnoreCase));
}
