using Avalonia.Controls;
using Avalonia.Layout;
using CalDesk.App.Services;

namespace CalDesk.App.Views;

public sealed class TodoSaveRecoveryWindow : Window
{
    public TodoSaveRecoveryWindow(string error, string draft)
    {
        Title = "保存失败"; Width = 520; Height = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var content = new StackPanel { Margin = new Avalonia.Thickness(16), Spacing = 10 };
        content.Children.Add(new TextBlock { Text = error + "\n草稿未保存。请先复制需要保留的内容，再选择重新加载最新版本。", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        content.Children.Add(new TextBox { Text = draft, IsReadOnly = true, AcceptsReturn = true, Height = 220 });
        var reload = new Button { Content = "重新加载最新版本" };
        reload.Click += (_, _) => Close(true);
        content.Children.Add(reload);
        var cancel = new Button { Content = "关闭" };
        cancel.Click += (_, _) => Close(false);
        content.Children.Add(cancel);
        Content = content;
    }

    public static string DraftText(TodoEditor draft) =>
        $"标题：{draft.Title}\n截止日期：{(draft.ChangeDue ? draft.Due?.ToString("yyyy-MM-dd") ?? "无" : draft.OriginalDue ?? "无")}\n\n{draft.Description}";
}
