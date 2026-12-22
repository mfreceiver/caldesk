using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using CalDesk.App.Services;
using CalDesk.App.Views;

namespace CalDesk.App.Tests;

public sealed class TodoConflictWindowTests
{
    private const string Data = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:test\r\nSUMMARY:本地任务\r\nDUE;VALUE=DATE:20261225\r\nDESCRIPTION:备注\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";

    [AvaloniaFact]
    public void ConflictShowsReadableDataAndPreservesRawContent()
    {
        var window = new TodoConflictWindow(new TodoConflict(Data, null, (_, _) => Task.CompletedTask));
        window.Show();
        try
        {
            var text = window.GetVisualDescendants().OfType<TextBox>().Select(x => x.Text).ToArray();
            Assert.Contains(text, x => x != null && x.Contains("标题：本地任务") && x.Contains("截止：2026-12-25"));
            Assert.Contains(Data, text);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "服务器版本：任务已删除。");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void AcceptDeletionCallsServerResolution()
    {
        bool? choice = null;
        var window = new TodoConflictWindow(new TodoConflict(Data, null, (server, _) => { choice = server; return Task.CompletedTask; }));
        window.Show();
        var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), x => x.Content as string == "接受删除");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(choice);
    }

    [AvaloniaFact]
    public void FailedResolutionKeepsDialogOpenAndAllowsRetry()
    {
        var calls = 0;
        var window = new TodoConflictWindow(new TodoConflict(Data, Data, (_, _) => { calls++; throw new InvalidOperationException(); }));
        window.Show();
        try
        {
            var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), x => x.Content as string == "保留本地");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, calls);
            Assert.True(button.IsEnabled);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), x => x.Text != null && x.Text.Contains("请刷新后重试"));
        }
        finally { window.Close(); }
    }
}
