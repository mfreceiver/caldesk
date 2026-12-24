using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CalDesk.App.Services;
using CalDesk.App.Views;
using CalDesk.CalDav;
using CalDesk.Core.Models;

namespace CalDesk.App.Tests;

public class TodoEditorDraftRegressionTests
{
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void PreviewOfChecklistTextDoesNotChangeModeOrDiscardLaterNotes()
    {
        var draft = Draft("ordinary notes");
        var window = new TodoEditorWindow(draft); window.Show();
        try
        {
            var notes = Field<TextBox>(window, "_notes");
            notes.Text = "- [ ] old";
            Click(window, "逐行转为步骤（预览）");
            Assert.Null(draft.Steps);
            notes.Text = "new notes";
            Click(window, "确认转换");
            Assert.Equal("备注已修改，请重新预览", Field<TextBlock>(window, "_message").Text);
            Click(window, "保存");
            var item = (TodoItem)typeof(TodoItem).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [new RemoteEventEntry("/a", "\"v1\"", draft.BuildIcs())])!;
            Assert.Equal("new notes", item.Description);
        }
        finally { window.Close(); }
    }
    internal static TodoEditor Draft(string description)
    {
        const string raw = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nUID:a\r\nSUMMARY:a\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";
        var item = (TodoItem)typeof(TodoItem).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [new RemoteEventEntry("/a", "\"v1\"", raw)])!;
        return new TodoEditor(new CalendarInfo { DisplayName = "工作清单" }, item) { Title = "整理本周会议记录", Description = description };
    }

    private static T Field<T>(TodoEditorWindow window, string name) => (T)typeof(TodoEditorWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
    private static void Click(TodoEditorWindow window, string label) => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<Button>().Single(x => Equals(x.Content, label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void EditingNotesAfterPreviewDoesNotLoseNewTextOnConfirmation()
    {
        var draft = Draft("first");
        var window = new TodoEditorWindow(draft); window.Show();
        try
        {
            Click(window, "逐行转为步骤（预览）");
            Field<TextBox>(window, "_notes").Text = "first\nsecond";
            Click(window, "确认转换");
            Click(window, "保存");
            Assert.Contains("second", draft.Description);
        }
        finally { window.Close(); }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void UndoWithoutDeletionPreservesEditedNotes()
    {
        var draft = Draft("original");
        var window = new TodoEditorWindow(draft); window.Show();
        try { Field<TextBox>(window, "_notes").Text = "changed"; Click(window, "撤销删除"); Assert.Equal("changed", Field<TextBox>(window, "_notes").Text); Click(window, "保存"); Assert.Equal("changed", draft.Description); Assert.Null(draft.Steps); }
        finally { window.Close(); }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void SaveCommitsPastedSteps()
    {
        var draft = Draft("");
        var window = new TodoEditorWindow(draft); window.Show();
        try { Field<TextBox>(window, "_newSteps").Text = "one\ntwo\nthree"; Click(window, "保存"); var item = (TodoItem)typeof(TodoItem).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [new RemoteEventEntry("/a", "\"v1\"", draft.BuildIcs())])!; var reopened = new TodoEditor(new CalendarInfo(), item); Assert.Equal(new[] { "one", "two", "three" }, reopened.Steps!.Select(x => x.Text)); }
        finally { window.Close(); }
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void AddingStepsPreservesUncommittedRow()
    {
        var draft = Draft("- [ ] first");
        var window = new TodoEditorWindow(draft); window.Show();
        try { var rows = Field<StackPanel>(window, "_rows"); ((TextBox)((StackPanel)rows.Children[0]).Children[1]).Text = "edited"; Field<TextBox>(window, "_newSteps").Text = "next"; Click(window, "添加步骤"); Assert.Equal("edited", draft.Steps![0].Text); }
        finally { window.Close(); }
    }
}
