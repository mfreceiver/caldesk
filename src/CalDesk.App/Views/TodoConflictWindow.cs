using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using CalDesk.App.Services;

namespace CalDesk.App.Views;

/// <summary>Shows the versions captured when the conflict was loaded.</summary>
public sealed class TodoConflictWindow : Window
{
    public TodoConflictWindow(TodoConflict conflict)
    {
        Title = "解决待办冲突"; Width = 900; Height = 600;
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "请对照两个版本，选择要保留的版本。" });
        var versions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        static Control Version(string title, string data)
        {
            var summary = TodoConflictSummary.Format(data);
            return new StackPanel
            {
                Spacing = 6,
                Margin = new Thickness(4),
                Children =
                {
                    new TextBlock { Text = title },
                    new TextBox { Text = summary, IsReadOnly = true, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Height = 200 },
                    new TextBlock { Text = "原始内容（可复制）" },
                    new TextBox { Text = data, IsReadOnly = true, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Height = 150 }
                }
            };
        }
        var local = Version("本地版本", conflict.LocalData);
        var remote = conflict.RemoteData == null ? (Control)new TextBlock { Text = "服务器版本：任务已删除。", Margin = new Thickness(4) } : Version("服务器版本", conflict.RemoteData);
        Grid.SetColumn(remote, 1); versions.Children.Add(local); versions.Children.Add(remote); panel.Children.Add(versions);
        var message = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var keep = new Button { Content = "保留本地" };
        var accept = new Button { Content = conflict.RemoteData == null ? "接受删除" : "使用服务器版本" };
        async Task Resolve(bool server)
        {
            keep.IsEnabled = accept.IsEnabled = false;
            try { await conflict.ResolveAsync(server, CancellationToken.None); Close(true); }
            catch (Exception) { message.Text = "冲突可能已变化，或服务器版本缺少可用的 ETag。请刷新后重试。"; keep.IsEnabled = accept.IsEnabled = true; }
        }
        keep.Click += async (_, _) => await Resolve(false);
        accept.Click += async (_, _) => await Resolve(true);
        var cancel = new Button { Content = "取消" }; cancel.Click += (_, _) => Close(false);
        buttons.Children.Add(keep); buttons.Children.Add(accept); buttons.Children.Add(cancel);
        panel.Children.Add(buttons); panel.Children.Add(message); Content = panel;
    }
}
